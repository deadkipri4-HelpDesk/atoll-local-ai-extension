using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace DynamicIsland.Services;

public sealed record LocalAiMessage(string Role, string Content);

public sealed record LocalAiScreenContext(
    string? ImageBase64,
    string ImageMimeType,
    string OcrText,
    string WindowTitle,
    string Label);

public sealed record LocalAiChatResult(string Content, string Model, bool UsedOcrFallback);

public static class LocalAiClient
{
    private static readonly HttpClient DefaultHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromMinutes(5),
    };
    private static readonly AsyncLocal<HttpClient?> TestHttp = new();
    private static HttpClient Http => TestHttp.Value ?? DefaultHttp;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static IDisposable UseTestHandler(HttpMessageHandler handler)
    {
        var previous = TestHttp.Value;
        var client = new HttpClient(handler, disposeHandler: true);
        TestHttp.Value = client;
        return new TestClientScope(previous, client);
    }

    private sealed class TestClientScope(HttpClient? previous, HttpClient current) : IDisposable
    {
        public void Dispose()
        {
            TestHttp.Value = previous;
            current.Dispose();
        }
    }

    public static async Task<IReadOnlyList<string>> ListModelsAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        var baseUrl = NormalizeEndpoint(endpoint);
        using var response = await SendAsync(
            () => Http.GetAsync(baseUrl + "/models", cancellationToken),
            cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(ExplainApiError(response.StatusCode, body));

        using var document = JsonDocument.Parse(body);
        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return [];

        return data.EnumerateArray()
            .Select(item => item.TryGetProperty("id", out var id) ? id.GetString() : null)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string PickDefaultChatModel(IReadOnlyList<string> models)
    {
        if (models.Count == 0) return "";
        return models.FirstOrDefault(id => !IsNonChatModel(id)) ?? models[0];
    }

    public static string PickDefaultWhisperModel(IReadOnlyList<string> models)
    {
        return models.FirstOrDefault(id =>
            id.Contains("whisper", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("stt", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("transcrib", StringComparison.OrdinalIgnoreCase)) ?? "";
    }

    private static bool IsNonChatModel(string modelId) =>
        modelId.Contains("embed", StringComparison.OrdinalIgnoreCase) ||
        modelId.Contains("whisper", StringComparison.OrdinalIgnoreCase) ||
        modelId.Contains("rerank", StringComparison.OrdinalIgnoreCase) ||
        modelId.Contains("tts", StringComparison.OrdinalIgnoreCase);

    public static async Task<string> ChatAsync(
        string endpoint,
        string model,
        IReadOnlyList<LocalAiMessage> messages,
        CancellationToken cancellationToken = default)
    {
        var result = await ChatWithScreenAsync(endpoint, model, messages, screenContext: null, cancellationToken);
        return result.Content;
    }

    public static async Task<LocalAiChatResult> ChatWithScreenAsync(
        string endpoint,
        string model,
        IReadOnlyList<LocalAiMessage> messages,
        LocalAiScreenContext? screenContext,
        CancellationToken cancellationToken = default)
    {
        return await ChatWithScreenStreamAsync(endpoint, model, messages, screenContext, onDelta: null, cancellationToken);
    }

    public static async Task<LocalAiChatResult> ChatWithScreenStreamAsync(
        string endpoint,
        string model,
        IReadOnlyList<LocalAiMessage> messages,
        LocalAiScreenContext? screenContext,
        Action<string>? onDelta,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = NormalizeEndpoint(endpoint);
        var resolvedModel = model.Trim();
        if (string.IsNullOrWhiteSpace(resolvedModel))
        {
            var models = await ListModelsAsync(baseUrl, cancellationToken);
            resolvedModel = PickDefaultChatModel(models);
        }
        if (string.IsNullOrWhiteSpace(resolvedModel))
            throw new InvalidOperationException("В LM Studio не найдена загруженная модель чата.");

        if (screenContext != null && !string.IsNullOrWhiteSpace(screenContext.ImageBase64))
        {
            try
            {
                var visionPayload = BuildPayloadMessages(messages, screenContext, includeImage: true);
                var answer = onDelta != null
                    ? await PostChatCompletionStreamAsync(baseUrl, resolvedModel, visionPayload, onDelta, cancellationToken)
                    : await PostChatCompletionAsync(baseUrl, resolvedModel, visionPayload, cancellationToken);
                return new LocalAiChatResult(answer, resolvedModel, UsedOcrFallback: false);
            }
            catch (LocalAiApiException ex) when (IsVisionUnsupportedError(ex.StatusCode, ex.Detail, ex.RawBody))
            {
                var ocrPayload = BuildPayloadMessages(messages, screenContext, includeImage: false);
                var answer = onDelta != null
                    ? await PostChatCompletionStreamAsync(baseUrl, resolvedModel, ocrPayload, onDelta, cancellationToken)
                    : await PostChatCompletionAsync(baseUrl, resolvedModel, ocrPayload, cancellationToken);
                return new LocalAiChatResult(answer, resolvedModel, UsedOcrFallback: true);
            }
        }

        var textPayload = BuildPayloadMessages(messages, screenContext, includeImage: false);
        var textAnswer = onDelta != null
            ? await PostChatCompletionStreamAsync(baseUrl, resolvedModel, textPayload, onDelta, cancellationToken)
            : await PostChatCompletionAsync(baseUrl, resolvedModel, textPayload, cancellationToken);
        return new LocalAiChatResult(textAnswer, resolvedModel, UsedOcrFallback: screenContext != null);
    }

    public static Task<string> TranscribeAsync(
        string endpoint,
        string model,
        string audioPath,
        CancellationToken cancellationToken = default) =>
        TranscribeAsync(endpoint, model, audioPath, language: null, cancellationToken);

    public static async Task<string> TranscribeAsync(
        string endpoint,
        string model,
        string audioPath,
        string? language,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = NormalizeEndpoint(endpoint, appendV1WhenRoot: true);
        var isWhisperCppInference = baseUrl.EndsWith("/inference", StringComparison.OrdinalIgnoreCase);
        if (!isWhisperCppInference && string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException("Укажите ID Whisper-модели или используйте адрес whisper.cpp (/inference).");
        if (!File.Exists(audioPath))
            throw new FileNotFoundException("Аудиофайл для расшифровки не найден.", audioPath);

        var targetUrl = isWhisperCppInference ? baseUrl : baseUrl + "/audio/transcriptions";
        using var form = new MultipartFormDataContent();
        await using var file = File.OpenRead(audioPath);
        using var audio = new StreamContent(file);
        audio.Headers.ContentType = new MediaTypeHeaderValue(GuessAudioMimeType(audioPath));
        form.Add(audio, "file", Path.GetFileName(audioPath));
        if (!string.IsNullOrWhiteSpace(model))
            form.Add(new StringContent(model.Trim()), "model");
        if (!string.IsNullOrWhiteSpace(language))
            form.Add(new StringContent(language.Trim()), "language");
        form.Add(new StringContent("json"), "response_format");

        using var response = await SendAsync(
            () => Http.PostAsync(targetUrl, form, cancellationToken),
            cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(ExplainApiError(response.StatusCode, body, isTranscription: true));

        var transcript = ExtractTranscriptText(body);
        return string.IsNullOrWhiteSpace(transcript)
            ? throw new InvalidOperationException("Модель транскрибации вернула пустой текст.")
            : transcript.Trim();
    }

    internal static string NormalizeEndpoint(string endpoint, bool appendV1WhenRoot = true)
    {
        if (string.IsNullOrWhiteSpace(endpoint) ||
            !Uri.TryCreate(endpoint.Trim().TrimEnd('/'), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttp ||
            !uri.IsLoopback ||
            string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new InvalidOperationException("Укажите локальный адрес LM Studio, например http://127.0.0.1:1234/v1.");
        }

        var normalized = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        if (appendV1WhenRoot && (string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/"))
            normalized += "/v1";
        return normalized;
    }

    private static List<object> BuildPayloadMessages(
        IReadOnlyList<LocalAiMessage> messages,
        LocalAiScreenContext? screenContext,
        bool includeImage)
    {
        var lastUserIndex = -1;
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role == "user")
            {
                lastUserIndex = i;
                break;
            }
        }

        var payload = new List<object>(messages.Count);
        for (int i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            if (i == lastUserIndex && screenContext != null)
            {
                if (includeImage && !string.IsNullOrWhiteSpace(screenContext.ImageBase64))
                {
                    var textWithContext = BuildScreenPromptText(m.Content, screenContext, includeFullOcr: false);
                    payload.Add(new
                    {
                        role = m.Role,
                        content = new object[]
                        {
                            new { type = "text", text = textWithContext },
                            new
                            {
                                type = "image_url",
                                image_url = new { url = $"data:{screenContext.ImageMimeType};base64,{screenContext.ImageBase64}" },
                            },
                        },
                    });
                }
                else
                {
                    var textWithOcr = BuildScreenPromptText(m.Content, screenContext, includeFullOcr: true);
                    payload.Add(new { role = m.Role, content = textWithOcr });
                }
            }
            else
            {
                payload.Add(new { role = m.Role, content = m.Content });
            }
        }
        return payload;
    }

    internal static string BuildScreenPromptText(string userPrompt, LocalAiScreenContext ctx, bool includeFullOcr)
    {
        var parts = new List<string> { userPrompt.Trim() };
        var meta = new List<string>();
        if (!string.IsNullOrWhiteSpace(ctx.WindowTitle))
            meta.Add("Активное окно: " + ctx.WindowTitle.Trim());
        if (!string.IsNullOrWhiteSpace(ctx.Label))
            meta.Add("Снимок: " + ctx.Label.Trim());
        if (meta.Count > 0)
            parts.Add("[" + string.Join(" · ", meta) + "]");

        if (!string.IsNullOrWhiteSpace(ctx.OcrText))
        {
            var ocr = ctx.OcrText.Trim();
            int limit = includeFullOcr ? 6000 : 1800;
            if (ocr.Length > limit) ocr = ocr[..limit] + "…";
            parts.Add((includeFullOcr
                ? "Распознанный текст с экрана (Windows OCR):"
                : "Дополнительный текст с экрана (OCR):") + "\n" + ocr);
        }
        else if (includeFullOcr)
        {
            parts.Add("(На изображении не удалось распознать текст через OCR, а выбранная модель не поддерживает картинки.)");
        }

        return string.Join("\n\n", parts);
    }

    private static async Task<string> PostChatCompletionAsync(
        string baseUrl,
        string model,
        List<object> messages,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            () => Http.PostAsJsonAsync(baseUrl + "/chat/completions", new
            {
                model,
                messages,
                stream = false,
            }, JsonOptions, cancellationToken),
            cancellationToken);

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var detail = ExtractErrorDetail(body);
            throw new LocalAiApiException(response.StatusCode, detail, body, ExplainApiError(response.StatusCode, body));
        }

        using var document = JsonDocument.Parse(body);
        var messageEl = document.RootElement.GetProperty("choices")[0].GetProperty("message");
        var answer = ExtractMessageContent(messageEl);
        return string.IsNullOrWhiteSpace(answer)
            ? throw new InvalidOperationException("LM Studio вернула пустой ответ.")
            : answer.Trim();
    }

    private static async Task<string> PostChatCompletionStreamAsync(
        string baseUrl,
        string model,
        List<object> messages,
        Action<string> onDelta,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions")
        {
            Content = JsonContent.Create(new { model, messages, stream = true }, options: JsonOptions),
        };
        using var response = await SendAsync(
            () => Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken),
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            var errBody = await response.Content.ReadAsStringAsync(cancellationToken);
            var detail = ExtractErrorDetail(errBody);
            throw new LocalAiApiException(response.StatusCode, detail, errBody, ExplainApiError(response.StatusCode, errBody));
        }

        var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
        if (!contentType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!body.TrimStart().StartsWith("data:", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(body);
                var ans = ExtractMessageContent(doc.RootElement.GetProperty("choices")[0].GetProperty("message"));
                if (string.IsNullOrWhiteSpace(ans))
                    throw new InvalidOperationException("LM Studio вернула пустой ответ.");
                onDelta(ans);
                return ans.Trim();
            }
            return ParseSseBuffer(body, onDelta);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var sb = new System.Text.StringBuilder();
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line == null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data.Length == 0 || data == "[DONE]") continue;
            var delta = ExtractStreamDelta(data);
            if (!string.IsNullOrEmpty(delta))
            {
                sb.Append(delta);
                onDelta(delta);
            }
        }

        var full = sb.ToString().Trim();
        return string.IsNullOrWhiteSpace(full)
            ? throw new InvalidOperationException("LM Studio вернула пустой ответ.")
            : full;
    }

    private static string ParseSseBuffer(string sseBody, Action<string> onDelta)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var rawLine in sseBody.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data.Length == 0 || data == "[DONE]") continue;
            var delta = ExtractStreamDelta(data);
            if (!string.IsNullOrEmpty(delta))
            {
                sb.Append(delta);
                onDelta(delta);
            }
        }
        var full = sb.ToString().Trim();
        return string.IsNullOrWhiteSpace(full)
            ? throw new InvalidOperationException("LM Studio вернула пустой ответ.")
            : full;
    }

    private static string? ExtractStreamDelta(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                return null;
            var choice = choices[0];
            if (choice.TryGetProperty("delta", out var delta) &&
                delta.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String)
                return content.GetString();
            if (choice.TryGetProperty("message", out var msg))
                return ExtractMessageContent(msg);
        }
        catch (JsonException) { }
        return null;
    }

    private static string? ExtractMessageContent(JsonElement messageEl)
    {
        if (!messageEl.TryGetProperty("content", out var content)) return null;
        if (content.ValueKind == JsonValueKind.String) return content.GetString();
        if (content.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.String)
                    parts.Add(part.GetString() ?? "");
                else if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                    parts.Add(t.GetString() ?? "");
            }
            return string.Join("", parts);
        }
        return null;
    }

    private static string? ExtractTranscriptText(string body)
    {
        var trimmed = body.Trim();
        if (trimmed.Length == 0) return null;
        if (trimmed[0] == '{')
        {
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                if (document.RootElement.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                    return text.GetString();
            }
            catch (JsonException) { }
        }
        return trimmed;
    }

    internal static bool IsVisionUnsupportedError(HttpStatusCode status, string? detail, string rawBody)
    {
        if (status is not (HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.NotImplemented or HttpStatusCode.InternalServerError))
            return false;

        var combined = ((detail ?? "") + " " + rawBody).ToLowerInvariant();
        return combined.Contains("image") ||
               combined.Contains("vision") ||
               combined.Contains("multimodal") ||
               combined.Contains("mmproj") ||
               combined.Contains("content must be a string") ||
               combined.Contains("unsupported content");
    }

    private static string GuessAudioMimeType(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".mp3" => "audio/mpeg",
            ".m4a" or ".mp4" => "audio/mp4",
            ".ogg" => "audio/ogg",
            ".flac" => "audio/flac",
            ".webm" => "audio/webm",
            _ => "audio/wav",
        };

    private static async Task<HttpResponseMessage> SendAsync(Func<Task<HttpResponseMessage>> call, CancellationToken cancellationToken)
    {
        try
        {
            return await call();
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                "Нет связи с локальным сервером LM Studio. Запустите LM Studio и включите Local Server (обычно порт 1234).", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                "Локальная модель не успела ответить вовремя. Попробуйте более лёгкую модель или повторите запрос.", ex);
        }
    }

    private static string? ExtractErrorDetail(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String) return error.GetString();
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message))
                    return message.GetString();
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static string ExplainApiError(HttpStatusCode status, string body, bool isTranscription = false)
    {
        var detail = ExtractErrorDetail(body);
        if (status == HttpStatusCode.NotFound)
            return isTranscription
                ? "Сервер не поддерживает /audio/transcriptions. Для расшифровки укажите локальный Whisper-сервер (например faster-whisper или whisper.cpp)."
                : "LM Studio не нашла API или модель. Проверьте адрес и включите Local Server.";
        if (status == HttpStatusCode.ServiceUnavailable)
            return "LM Studio не запущена или модель не загружена.";
        return $"LM Studio: {(int)status} {status}{(string.IsNullOrWhiteSpace(detail) ? "" : " — " + detail)}";
    }

    private sealed class LocalAiApiException(HttpStatusCode statusCode, string? detail, string rawBody, string message)
        : InvalidOperationException(message)
    {
        public HttpStatusCode StatusCode { get; } = statusCode;
        public string? Detail { get; } = detail;
        public string RawBody { get; } = rawBody;
    }
}
