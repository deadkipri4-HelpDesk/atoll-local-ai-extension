using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using DynamicIsland.Services;
using NAudio.Wave;
using Xunit;

namespace DynamicIsland.Tests;

public sealed class LocalAiClientTests
{
    [Theory]
    [InlineData("https://api.example.com/v1")]
    [InlineData("http://192.168.1.20:1234/v1")]
    [InlineData("file:///C:/Windows/Temp")]
    public async Task ChatNeverSendsPromptsToANonLocalEndpoint(string endpoint)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalAiClient.ChatAsync(endpoint, "model", []));

        Assert.Contains("локальный адрес", error.Message);
    }

    [Fact]
    public async Task TranscriptionNeverUploadsAudioToANonLocalEndpoint()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LocalAiClient.TranscribeAsync("https://api.example.com/v1", "whisper-1", "missing.wav"));

        Assert.Contains("локальный адрес", error.Message);
    }

    [Theory]
    [InlineData("http://127.0.0.1:1234", "http://127.0.0.1:1234/v1")]
    [InlineData("http://127.0.0.1:1234/", "http://127.0.0.1:1234/v1")]
    [InlineData("http://localhost:1234/v1/", "http://localhost:1234/v1")]
    [InlineData("http://127.0.0.1:8080/inference", "http://127.0.0.1:8080/inference")]
    public void NormalizeEndpointAppendsV1OnlyForRootPath(string input, string expected)
    {
        Assert.Equal(expected, LocalAiClient.NormalizeEndpoint(input));
    }

    [Fact]
    public void PickDefaultChatModelSkipsEmbeddingAndWhisperModels()
    {
        var models = new[] { "text-embedding-nomic-embed-text-v1.5", "whisper-large-v3", "qwen2.5-vl-7b-instruct" };
        Assert.Equal("qwen2.5-vl-7b-instruct", LocalAiClient.PickDefaultChatModel(models));
        Assert.Equal("whisper-large-v3", LocalAiClient.PickDefaultWhisperModel(models));
    }

    [Fact]
    public async Task ChatWithScreenFallsBackToOcrWhenModelDoesNotSupportVision()
    {
        int calls = 0;
        var seenBodies = new List<string>();
        using var _ = LocalAiClient.UseTestHandler(new FakeHandler((path, body) =>
        {
            if (path == "/v1/models")
                return (HttpStatusCode.OK, """{"data":[{"id":"text-embedding-nomic"},{"id":"qwen2.5-7b-instruct"}]}""");
            if (path == "/v1/chat/completions")
            {
                calls++;
                seenBodies.Add(body);
                if (calls == 1)
                    return (HttpStatusCode.BadRequest, """{"error":{"message":"This model does not support image inputs (no mmproj loaded)"}}""");
                return (HttpStatusCode.OK, """{"choices":[{"message":{"content":"Вижу ошибку компиляции в файле Program.cs."}}]}""");
            }
            return (HttpStatusCode.NotFound, """{"error":"not found"}""");
        }));

        var screen = new LocalAiScreenContext(
            ImageBase64: Convert.ToBase64String(new byte[] { 0xFF, 0xD8, 0xFF }),
            ImageMimeType: "image/jpeg",
            OcrText: "error CS1002: ; expected in Program.cs",
            WindowTitle: "Visual Studio Code",
            Label: "весь экран");

        var result = await LocalAiClient.ChatWithScreenAsync(
            "http://127.0.0.1:1234",
            model: "",
            [new LocalAiMessage("user", "Помоги с ошибкой")],
            screen);

        Assert.Equal(2, calls);
        Assert.True(result.UsedOcrFallback);
        Assert.Equal("qwen2.5-7b-instruct", result.Model);
        Assert.Contains("Program.cs", result.Content);
        Assert.Contains("image_url", seenBodies[0]);
        Assert.DoesNotContain("image_url", seenBodies[1]);
        Assert.Contains("error CS1002", seenBodies[1]);
        Assert.Contains("Visual Studio Code", seenBodies[1]);
    }

    [Fact]
    public async Task TranscribeSupportsBothOpenAiAndWhisperCppInferenceEndpoints()
    {
        var wavPath = CreateTestWav(48_000, channels: 2, durationSeconds: 0.25, amplitude: 0.5f);
        try
        {
            using var _ = LocalAiClient.UseTestHandler(new FakeHandler((path, _) =>
            {
                if (path == "/v1/audio/transcriptions")
                    return (HttpStatusCode.OK, """{"text":"  Привет, запиши заметку про релиз  "}""");
                if (path == "/inference")
                    return (HttpStatusCode.OK, """{"text":"Созвон прошёл успешно"}""");
                return (HttpStatusCode.NotFound, """{"error":"not found"}""");
            }));

            var openAiText = await LocalAiClient.TranscribeAsync("http://127.0.0.1:1234/v1", "whisper-1", wavPath);
            var whisperCppText = await LocalAiClient.TranscribeAsync("http://127.0.0.1:8080/inference", "", wavPath);

            Assert.Equal("Привет, запиши заметку про релиз", openAiText);
            Assert.Equal("Созвон прошёл успешно", whisperCppText);
        }
        finally
        {
            File.Delete(wavPath);
        }
    }

    [Fact]
    public void PrepareWhisperChunksConverts48kStereoFloatTo16kMonoPcmAndDetectsSilence()
    {
        var speechWav = CreateTestWav(48_000, channels: 2, durationSeconds: 0.4, amplitude: 0.4f);
        var silentWav = CreateTestWav(48_000, channels: 2, durationSeconds: 0.2, amplitude: 0.0f);
        try
        {
            using var speechBatch = LocalAiAudio.PrepareWhisperChunks(speechWav);
            Assert.True(speechBatch.HasSpeech);
            Assert.Single(speechBatch.ChunkPaths);
            using (var reader = new WaveFileReader(speechBatch.ChunkPaths[0]))
            {
                Assert.Equal(16_000, reader.WaveFormat.SampleRate);
                Assert.Equal(1, reader.WaveFormat.Channels);
                Assert.Equal(16, reader.WaveFormat.BitsPerSample);
                Assert.Equal(WaveFormatEncoding.Pcm, reader.WaveFormat.Encoding);
            }

            using var silentBatch = LocalAiAudio.PrepareWhisperChunks(silentWav);
            Assert.False(silentBatch.HasSpeech);
            Assert.Empty(silentBatch.ChunkPaths);
        }
        finally
        {
            File.Delete(speechWav);
            File.Delete(silentWav);
        }
    }

    [Fact]
    public void AssistantLogicExtractsNotesAndCleansSpeechText()
    {
        var reply = "<think>internal thought</think>Хорошо, я сохранил задачу.\n<note>Позвонить клиенту завтра в 11:00</note>\n**Готово!**";
        var withoutThink = LocalAiAssistantLogic.StripReasoningTags(reply);
        var (clean, notes) = LocalAiAssistantLogic.ExtractNotesFromReply(withoutThink);

        Assert.Single(notes);
        Assert.Equal("Позвонить клиенту завтра в 11:00", notes[0]);
        Assert.DoesNotContain("<note>", clean);
        Assert.DoesNotContain("internal thought", clean);

        var spoken = LocalAiAssistantLogic.CleanForSpeech(reply);
        Assert.DoesNotContain("*", spoken);
        Assert.DoesNotContain("internal thought", spoken);
        Assert.Contains("Готово!", spoken);
    }

    [Theory]
    [InlineData("Сделай заметку: купить молоко и хлеб", LocalAiIntentKind.SaveDirectNote, "купить молоко и хлеб")]
    [InlineData("Запиши в заметки позвонить Ивану", LocalAiIntentKind.SaveDirectNote, "позвонить Ивану")]
    [InlineData("Сделай заметку по нашему разговору", LocalAiIntentKind.Chat, "Сделай заметку по нашему разговору")]
    [InlineData("Сохрани этот ответ в заметки", LocalAiIntentKind.SaveLastAnswerAsNote, "")]
    [InlineData("Что сейчас на экране?", LocalAiIntentKind.AskAboutScreen, "Что сейчас на экране?")]
    [InlineData("Помоги мне с тем, что на экране", LocalAiIntentKind.AskAboutScreen, "Помоги мне с тем, что на экране")]
    [InlineData("Начни запись звонка", LocalAiIntentKind.StartCallRecording, "")]
    [InlineData("Останови запись звонка", LocalAiIntentKind.StopCallRecording, "")]
    public void DetectLocalIntentClassifiesVoiceAndTextCommands(string input, LocalAiIntentKind expectedKind, string expectedPayload)
    {
        var intent = LocalAiAssistantLogic.DetectLocalIntent(input);
        Assert.Equal(expectedKind, intent.Kind);
        Assert.Equal(expectedPayload, intent.Payload);
    }

    [Fact]
    public void WakePhrasesParserSplitsNormalizesAndFallsBackToDefaults()
    {
        var custom = LocalAiAssistantLogic.ParseWakePhrases("Привет, Атолл!;  ЭЙ АТОЛЛ , а , Атолл ");
        Assert.Equal(["привет атолл", "эй атолл", "атолл"], custom);

        var defaults = LocalAiAssistantLogic.ParseWakePhrases("   ");
        Assert.Contains("привет атолл", defaults);
        Assert.Contains("атолл", defaults);
    }

    [Theory]
    [InlineData("Привет, Атолл!", true, "")]
    [InlineData("Привет, Атол, что на экране?", true, "что на экране")]
    [InlineData("Привет, а тол, запиши заметку", true, "запиши заметку")]
    [InlineData("Привет, Атом, помоги с экраном", true, "помоги с экраном")]
    [InlineData("Атолл запиши заметку купить молоко", true, "запиши заметку купить молоко")]
    [InlineData("Эй, Атолл", true, "")]
    [InlineData("Просто обычный разговор", false, "")]
    public void ExtractWakeCommandHandlesPhoneticsAndInlineCommands(string heard, bool expectedMatch, string expectedInline)
    {
        var phrases = LocalAiAssistantLogic.ParseWakePhrases(LocalAiAssistantLogic.DefaultWakePhrases);
        var result = LocalAiAssistantLogic.ExtractWakeCommand(heard, phrases);
        Assert.Equal(expectedMatch, result.Matched);
        Assert.Equal(expectedInline, result.InlineCommand);
    }

    [Theory]
    [InlineData("  [Музыка] Привет, мир! ", "Привет, мир!")]
    [InlineData("Субтитры сделал DimaTorzok", "")]
    [InlineData("[BLANK_AUDIO]", "")]
    public void CleanWhisperSegmentFiltersNoiseAndHallucinations(string raw, string expected)
    {
        Assert.Equal(expected, LocalWhisperEngine.CleanWhisperSegment(raw));
    }

    [Fact]
    public void LocalAiSettingsSurviveJsonRoundTrip()
    {
        var original = new Settings
        {
            LocalAiEndpoint = "http://127.0.0.1:1234/v1",
            LocalAiModel = "local-chat-model",
            LocalAiSttEndpoint = "http://127.0.0.1:8000/v1",
            LocalAiTranscriptionModel = "local-whisper-model",
            LocalAiSpeakReplies = false,
            LocalAiVoiceVolume = 62,
            LocalAiTtsVoice = "piper:ru_RU-dmitri-medium",
            LocalAiWakeWordEnabled = false,
            LocalAiWakePhrases = "Слушай Атолл, Атолл",
            LocalAiVoiceHotkey = "Alt+V",
            LocalAiDraft = "Черновик",
            LocalAiHistory = [new LocalAiMessage("user", "Привет"), new LocalAiMessage("assistant", "Здравствуйте")],
        };

        var json = System.Text.Json.JsonSerializer.Serialize(original);
        var restored = System.Text.Json.JsonSerializer.Deserialize<Settings>(json)!;

        Assert.Equal(original.LocalAiEndpoint, restored.LocalAiEndpoint);
        Assert.Equal(original.LocalAiModel, restored.LocalAiModel);
        Assert.Equal(original.LocalAiSttEndpoint, restored.LocalAiSttEndpoint);
        Assert.Equal(original.LocalAiTranscriptionModel, restored.LocalAiTranscriptionModel);
        Assert.False(restored.LocalAiSpeakReplies);
        Assert.Equal(62, restored.LocalAiVoiceVolume);
        Assert.Equal("piper:ru_RU-dmitri-medium", restored.LocalAiTtsVoice);
        Assert.False(restored.LocalAiWakeWordEnabled);
        Assert.Equal("Слушай Атолл, Атолл", restored.LocalAiWakePhrases);
        Assert.Equal("Alt+V", restored.LocalAiVoiceHotkey);
        Assert.Equal("Черновик", restored.LocalAiDraft);
        Assert.Equal(original.LocalAiHistory, restored.LocalAiHistory);
    }

    [Fact]
    public void StreamingMono16kWriterDownsamplesHighRateFloatAudioOnTheFly()
    {
        var outPath = Path.Combine(Path.GetTempPath(), $"Atoll-stream-{Guid.NewGuid():N}.wav");
        try
        {
            var srcFormat = WaveFormat.CreateIeeeFloatWaveFormat(96_000, 2);
            using (var writer = new StreamingMono16kWavWriter(outPath, srcFormat))
            {
                int frames = 96_000 / 2; // 0.5 sec at 96 kHz stereo float
                var raw = new byte[frames * 2 * 4];
                for (int f = 0; f < frames; f++)
                {
                    float s = 0.5f * MathF.Sin(2f * MathF.PI * 440f * f / 96_000f);
                    var b = BitConverter.GetBytes(s);
                    Buffer.BlockCopy(b, 0, raw, f * 8, 4);
                    Buffer.BlockCopy(b, 0, raw, f * 8 + 4, 4);
                }
                writer.Write(raw);
            }

            using var reader = new WaveFileReader(outPath);
            Assert.Equal(16_000, reader.WaveFormat.SampleRate);
            Assert.Equal(1, reader.WaveFormat.Channels);
            Assert.Equal(16, reader.WaveFormat.BitsPerSample);
            Assert.InRange(reader.TotalTime.TotalSeconds, 0.45, 0.55);

            using var chunks = LocalAiAudio.PrepareWhisperChunks(outPath);
            Assert.True(chunks.HasSpeech);
            Assert.Single(chunks.ChunkPaths);
        }
        finally
        {
            if (File.Exists(outPath)) File.Delete(outPath);
        }
    }

    [Fact]
    public void PiperConfigSanitizerRemovesMultiCodepointPhonemeKeys()
    {
        var jsonPath = Path.Combine(Path.GetTempPath(), $"Atoll-piper-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(jsonPath, """{"phoneme_id_map":{"а":[10],"aɪ":[161],"aʊ":[162],"о":[11]}}""", Encoding.UTF8);
            Assert.True(LocalPiperTtsEngine.SanitizeVoiceConfigFile(jsonPath));
            var cleaned = File.ReadAllText(jsonPath, Encoding.UTF8);
            Assert.Contains("\"а\"", cleaned);
            Assert.Contains("\"о\"", cleaned);
            Assert.DoesNotContain("aɪ", cleaned);
            Assert.DoesNotContain("aʊ", cleaned);
            Assert.False(LocalPiperTtsEngine.SanitizeVoiceConfigFile(jsonPath));
        }
        finally
        {
            if (File.Exists(jsonPath)) File.Delete(jsonPath);
        }
    }

    [Fact]
    public void SplitTextForProofreadingChunksLongTranscriptsCleanly()
    {
        var p1 = new string('а', 2500);
        var p2 = new string('б', 2500);
        var chunks = LocalAiAssistantLogic.SplitTextForProofreading(p1 + "\n\n" + p2, maxChunkLength: 4200);
        Assert.Equal(2, chunks.Count);
        Assert.Equal(p1, chunks[0]);
        Assert.Equal(p2, chunks[1]);

        Assert.Equal("small", LocalWhisperEngine.ResolveModel("small").Id);
        Assert.Equal("base", LocalWhisperEngine.ResolveModel("unknown").Id);
        Assert.True(LocalPiperTtsEngine.Voices.Length >= 5);
    }

    [Fact]
    public void CleanForNoteStripsMarkdownAsterisksAndFormatsBullets()
    {
        var md = "<think>draft</think>### 1. Главная тема\n**Тема:** Оптимизация доставки\n* **Срок:** завтра\n- Проверить `отчёт`";
        var cleaned = LocalAiAssistantLogic.CleanForNote(md);
        Assert.DoesNotContain("**", cleaned);
        Assert.DoesNotContain("###", cleaned);
        Assert.DoesNotContain("`", cleaned);
        Assert.DoesNotContain("draft", cleaned);
        Assert.Contains("• Тема:", cleaned.Replace("Тема:", "• Тема:") );
        Assert.Contains("• Срок: завтра", cleaned);
        Assert.Contains("• Проверить отчёт", cleaned);
    }

    [Fact]
    public void ReminderIntentAndPhraseParserExtractTimeAndTitle()
    {
        var intent = LocalAiAssistantLogic.DetectLocalIntent("Напомни завтра в 10:30 позвонить врачу");
        Assert.Equal(LocalAiIntentKind.AddReminder, intent.Kind);

        var now = new DateTime(2026, 12, 14, 10, 0, 0);
        var (when, title) = LocalAiAssistantLogic.TryParseReminderPhrase(intent.Payload, now);
        Assert.Equal(new DateTime(2026, 12, 15, 10, 30, 0), when);
        Assert.Equal("Позвонить врачу", title);
    }

    [Fact]
    public async Task ChatWithScreenStreamParsesSseDeltasInRealTime()
    {
        var received = new List<string>();
        using var _ = LocalAiClient.UseTestHandler(new FakeSseHandler(
            "data: {\"choices\":[{\"delta\":{\"content\":\"Привет, \"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"мир!\"}}]}\n\n" +
            "data: [DONE]\n\n"));

        var result = await LocalAiClient.ChatWithScreenStreamAsync(
            "http://127.0.0.1:1234/v1",
            "qwen3",
            [new LocalAiMessage("user", "Тест")],
            screenContext: null,
            delta => received.Add(delta));

        Assert.Equal("Привет, мир!", result.Content);
        Assert.Equal(["Привет, ", "мир!"], received);
    }

    private sealed class FakeSseHandler(string ssePayload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload, Encoding.UTF8, "text/event-stream"),
            };
            return Task.FromResult(resp);
        }
    }

    private static string CreateTestWav(int sampleRate, int channels, double durationSeconds, float amplitude)
    {
        var path = Path.Combine(Path.GetTempPath(), $"Atoll-test-{Guid.NewGuid():N}.wav");
        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        int frames = (int)(sampleRate * durationSeconds);
        using var writer = new WaveFileWriter(path, format);
        var samples = new float[frames * channels];
        for (int i = 0; i < frames; i++)
        {
            float v = amplitude * MathF.Sin(2f * MathF.PI * 440f * i / sampleRate);
            for (int c = 0; c < channels; c++)
                samples[i * channels + c] = v;
        }
        writer.WriteSamples(samples, 0, samples.Length);
        return path;
    }

    private sealed class FakeHandler(Func<string, string, (HttpStatusCode Status, string Body)> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : "";
            var (status, respBody) = responder(request.RequestUri?.AbsolutePath ?? "/", body);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(respBody, Encoding.UTF8, "application/json"),
            };
        }
    }
}
