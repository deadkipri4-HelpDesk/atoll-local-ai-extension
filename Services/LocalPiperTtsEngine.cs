using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DynamicIsland.Services;

public sealed record LocalTtsVoiceOption(string Id, string Label, string? OnnxUrl, string? JsonUrl);

/// <summary>
/// 100% offline local neural TTS powered by Piper (VITS ONNX on CPU, 0 VRAM).
/// Downloads piper_windows_amd64.zip (~21 MB) and the chosen Russian neural voice (~60 MB)
/// once into %LOCALAPPDATA%\DynamicIsland\tts\ and synthesizes natural Russian speech to WAV.
/// </summary>
public sealed class LocalPiperTtsEngine
{
    public const string DefaultVoiceId = "piper:ru_RU-irina-medium";
    public const string WindowsVoiceId = "windows";

    private const string PiperZipUrl =
        "https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip";

    public static readonly LocalTtsVoiceOption[] Voices =
    [
        new(
            "piper:ru_RU-irina-medium",
            "Ирина (нейросеть, жен.)",
            "https://huggingface.co/rhasspy/piper-voices/resolve/main/ru/ru_RU/irina/medium/ru_RU-irina-medium.onnx",
            "https://huggingface.co/rhasspy/piper-voices/resolve/main/ru/ru_RU/irina/medium/ru_RU-irina-medium.onnx.json"),
        new(
            "piper:ru_RU-denis-medium",
            "Денис (нейросеть, мягкий муж.)",
            "https://huggingface.co/rhasspy/piper-voices/resolve/main/ru/ru_RU/denis/medium/ru_RU-denis-medium.onnx",
            "https://huggingface.co/rhasspy/piper-voices/resolve/main/ru/ru_RU/denis/medium/ru_RU-denis-medium.onnx.json"),
        new(
            "piper:ru_RU-dmitri-medium",
            "Дмитрий (нейросеть, муж.)",
            "https://huggingface.co/rhasspy/piper-voices/resolve/main/ru/ru_RU/dmitri/medium/ru_RU-dmitri-medium.onnx",
            "https://huggingface.co/rhasspy/piper-voices/resolve/main/ru/ru_RU/dmitri/medium/ru_RU-dmitri-medium.onnx.json"),
        new(
            "piper:ru_RU-ruslan-medium",
            "Руслан (нейросеть, глубокий муж.)",
            "https://huggingface.co/rhasspy/piper-voices/resolve/main/ru/ru_RU/ruslan/medium/ru_RU-ruslan-medium.onnx",
            "https://huggingface.co/rhasspy/piper-voices/resolve/main/ru/ru_RU/ruslan/medium/ru_RU-ruslan-medium.onnx.json"),
        new(WindowsVoiceId, "Windows (системный)", null, null),
    ];

    private readonly SemaphoreSlim _installLock = new(1, 1);

    public static string TtsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DynamicIsland",
        "tts");

    public static string PiperExePath => Path.Combine(TtsDirectory, "piper", "piper.exe");

    public static LocalTtsVoiceOption ResolveVoice(string? id) =>
        Voices.FirstOrDefault(v => string.Equals(v.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Voices[0];

    public static string ModelPathFor(string voiceId)
    {
        var key = voiceId.StartsWith("piper:", StringComparison.OrdinalIgnoreCase)
            ? voiceId["piper:".Length..]
            : voiceId;
        return Path.Combine(TtsDirectory, "voices", key + ".onnx");
    }

    public static bool IsVoiceInstalled(string voiceId)
    {
        if (voiceId == WindowsVoiceId) return true;
        var model = ModelPathFor(voiceId);
        return File.Exists(PiperExePath) &&
               File.Exists(model) && new FileInfo(model).Length > 10L * 1024 * 1024 &&
               File.Exists(model + ".json");
    }

    public async Task EnsureVoiceInstalledAsync(
        string voiceId,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default)
    {
        var voice = ResolveVoice(voiceId);
        if (voice.OnnxUrl == null || voice.JsonUrl == null) return;
        if (IsVoiceInstalled(voice.Id)) return;

        await _installLock.WaitAsync(cancellationToken);
        try
        {
            if (IsVoiceInstalled(voice.Id)) return;

            Directory.CreateDirectory(TtsDirectory);
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Atoll-LocalAI");

            if (!File.Exists(PiperExePath))
            {
                status?.Report("Скачиваю локальный голосовой движок Piper (~21 МБ)…");
                var zipPath = Path.Combine(TtsDirectory, "piper.zip.part");
                await DownloadFileAsync(http, PiperZipUrl, zipPath, p =>
                    status?.Report($"Скачиваю движок Piper… {(int)Math.Round(p * 100)}%"), cancellationToken);

                status?.Report("Распаковываю Piper…");
                var extractTemp = Path.Combine(TtsDirectory, "piper_extract_" + Guid.NewGuid().ToString("N"));
                try
                {
                    ZipFile.ExtractToDirectory(zipPath, extractTemp, overwriteFiles: true);
                    var nestedPiper = Path.Combine(extractTemp, "piper");
                    var sourceDir = Directory.Exists(nestedPiper) ? nestedPiper : extractTemp;
                    var destDir = Path.Combine(TtsDirectory, "piper");
                    if (Directory.Exists(destDir)) Directory.Delete(destDir, recursive: true);
                    Directory.Move(sourceDir, destDir);
                }
                finally
                {
                    try { File.Delete(zipPath); } catch { }
                    try { if (Directory.Exists(extractTemp)) Directory.Delete(extractTemp, recursive: true); } catch { }
                }
                Log.Write("local piper: installed piper.exe");
            }

            var modelPath = ModelPathFor(voice.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(modelPath)!);

            if (!File.Exists(modelPath + ".json"))
                await DownloadFileAsync(http, voice.JsonUrl, modelPath + ".json", null, cancellationToken);
            SanitizeVoiceConfigFile(modelPath + ".json");

            if (!File.Exists(modelPath) || new FileInfo(modelPath).Length <= 10L * 1024 * 1024)
            {
                status?.Report($"Скачиваю нейросетевой голос {voice.Label} (~60 МБ)…");
                await DownloadFileAsync(http, voice.OnnxUrl, modelPath, p =>
                    status?.Report($"Скачиваю голос {voice.Label}… {(int)Math.Round(p * 100)}%"), cancellationToken);
                Log.Write("local piper: downloaded " + Path.GetFileName(modelPath));
            }
        }
        finally
        {
            _installLock.Release();
        }
    }

    public async Task<byte[]> SynthesizeToWavAsync(
        string text,
        string voiceId,
        IProgress<string>? status = null,
        CancellationToken cancellationToken = default)
    {
        var voice = ResolveVoice(voiceId);
        if (voice.OnnxUrl == null)
            throw new InvalidOperationException("Выбран системный голос Windows.");

        await EnsureVoiceInstalledAsync(voice.Id, status, cancellationToken);
        var modelPath = ModelPathFor(voice.Id);
        SanitizeVoiceConfigFile(modelPath + ".json");
        var outWav = Path.Combine(Path.GetTempPath(), $"Atoll-tts-{Guid.NewGuid():N}.wav");
        var piperDir = Path.GetDirectoryName(PiperExePath)!;
        var espeakDir = Path.Combine(piperDir, "espeak-ng-data");

        var psi = new ProcessStartInfo(PiperExePath)
        {
            WorkingDirectory = piperDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        psi.ArgumentList.Add("--model");
        psi.ArgumentList.Add(modelPath);
        psi.ArgumentList.Add("--config");
        psi.ArgumentList.Add(modelPath + ".json");
        if (Directory.Exists(espeakDir))
        {
            psi.ArgumentList.Add("--espeak_data");
            psi.ArgumentList.Add(espeakDir);
        }
        psi.ArgumentList.Add("--json-input");
        psi.ArgumentList.Add("--output_file");
        psi.ArgumentList.Add(outWav);
        psi.ArgumentList.Add("--length_scale");
        psi.ArgumentList.Add("1.04");
        psi.ArgumentList.Add("--noise_scale");
        psi.ArgumentList.Add("0.60");
        psi.ArgumentList.Add("--noise_w");
        psi.ArgumentList.Add("0.75");
        psi.ArgumentList.Add("--sentence_silence");
        psi.ArgumentList.Add("0.24");

        try
        {
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить piper.exe.");
            using var reg = cancellationToken.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            // System.Text.Json default encoder escapes non-ASCII to \uXXXX so Windows console codepages cannot mangle Cyrillic.
            var jsonLine = JsonSerializer.Serialize(new { text });
            await proc.StandardInput.WriteLineAsync(jsonLine);
            await proc.StandardInput.FlushAsync(cancellationToken);
            proc.StandardInput.Close();

            var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            await proc.WaitForExitAsync(cancellationToken);
            var stderr = await stderrTask;

            if (proc.ExitCode != 0 || !File.Exists(outWav) || new FileInfo(outWav).Length <= 44)
                throw new InvalidOperationException($"Piper завершился с кодом {proc.ExitCode}: {stderr.Trim()}");

            return await File.ReadAllBytesAsync(outWav, cancellationToken);
        }
        finally
        {
            try { if (File.Exists(outWav)) File.Delete(outWav); } catch { }
        }
    }

    /// <summary>
    /// piper.exe (2023.11.14-2) on Windows crashes if phoneme_id_map contains multi-codepoint keys
    /// such as English diphthongs ("aɪ", "aʊ", "ɔɪ") present in some Russian voice configs.
    /// Removing those unused multi-rune keys fixes synthesis cleanly.
    /// </summary>
    internal static bool SanitizeVoiceConfigFile(string jsonPath)
    {
        if (!File.Exists(jsonPath)) return false;
        try
        {
            var raw = File.ReadAllText(jsonPath, Encoding.UTF8);
            var root = JsonNode.Parse(raw);
            if (root?["phoneme_id_map"] is not JsonObject map) return false;
            var multiRuneKeys = map
                .Select(kv => kv.Key)
                .Where(k => k.EnumerateRunes().Count() != 1)
                .ToList();
            if (multiRuneKeys.Count == 0) return false;
            foreach (var key in multiRuneKeys) map.Remove(key);
            File.WriteAllText(
                jsonPath,
                root.ToJsonString(new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }),
                new UTF8Encoding(false));
            Log.Write($"local piper: sanitized {multiRuneKeys.Count} multi-codepoint phoneme keys in {Path.GetFileName(jsonPath)}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("local piper sanitize: " + ex.GetType().Name + ": " + ex.Message);
            return false;
        }
    }

    private static async Task DownloadFileAsync(
        HttpClient http,
        string url,
        string destPath,
        Action<double>? onProgress,
        CancellationToken cancellationToken)
    {
        var partPath = destPath + ".part";
        try
        {
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? 0;

            await using (var src = await resp.Content.ReadAsStreamAsync(cancellationToken))
            await using (var dst = File.Create(partPath))
            {
                var buf = new byte[81920];
                long done = 0;
                int n;
                while ((n = await src.ReadAsync(buf, cancellationToken)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), cancellationToken);
                    done += n;
                    if (total > 0) onProgress?.Invoke(Math.Clamp((double)done / total, 0, 0.99));
                }
            }
            File.Move(partPath, destPath, overwrite: true);
            onProgress?.Invoke(1.0);
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            throw;
        }
    }
}
