using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using NAudio.Wave;
using Whisper.net;
using Whisper.net.Ggml;

namespace DynamicIsland.Services;

public sealed record LocalWhisperModelOption(string Id, string Label, string FileName, string DownloadUrl, long ApproxBytes);

/// <summary>
/// Built-in 100% offline CPU speech-to-text engine powered by Whisper.net (whisper.cpp).
/// Uses 0 VRAM so LM Studio keeps all GPU memory for the single local chat/vision model,
/// and removes any dependency on Windows Online Speech privacy or external Whisper servers.
/// </summary>
public sealed class LocalWhisperEngine : IDisposable
{
    public static readonly LocalWhisperModelOption[] Models =
    [
        new("base", "Whisper Base (~142 МБ, быстрая)", "ggml-base.bin",
            "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.bin", 147_951_465L),
        new("small", "Whisper Small (~466 МБ, точнее на русском)", "ggml-small.bin",
            "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small.bin", 487_601_967L),
    ];

    public const string DefaultModelFileName = "ggml-base.bin";

    private static readonly Regex NoiseMarkerRegex = new(
        @"\[[^\]]*\]|\([^\)]*\)|♪|♫",
        RegexOptions.Compiled);

    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private readonly SemaphoreSlim _inferLock = new(1, 1);
    private readonly Timer _idleUnloadTimer;
    private WhisperFactory? _factory;
    private WhisperProcessor? _processor;
    private string? _loadedModelPath;
    private string _selectedModelId = "base";
    private long _lastUsedTickUtc;
    private bool _disposed;

    public LocalWhisperEngine()
    {
        // Automatically unload native C++ Whisper weights after 2.5 minutes of idle to free 250-800 MB RAM.
        _idleUnloadTimer = new Timer(_ => TryUnloadIfIdle(), null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
    }

    public static string ModelsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DynamicIsland",
        "models");

    public static LocalWhisperModelOption ResolveModel(string? id) =>
        Models.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Models[0];

    public static string ModelPathFor(string? modelId) =>
        Path.Combine(ModelsDirectory, ResolveModel(modelId).FileName);

    public string SelectedModelId => _selectedModelId;
    public string ActiveModelPath => ModelPathFor(_selectedModelId);

    public static bool IsModelDownloadedFor(string? modelId)
    {
        var path = ModelPathFor(modelId);
        return File.Exists(path) && new FileInfo(path).Length > 20L * 1024 * 1024;
    }

    public static bool IsModelDownloaded => IsModelDownloadedFor("base");
    public bool IsSelectedModelDownloaded => IsModelDownloadedFor(_selectedModelId);

    public void SetModel(string? modelId)
    {
        _selectedModelId = ResolveModel(modelId).Id;
    }

    public async Task EnsureModelDownloadedAsync(
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        string? modelIdOverride = null)
    {
        var opt = ResolveModel(modelIdOverride ?? _selectedModelId);
        var targetPath = Path.Combine(ModelsDirectory, opt.FileName);
        if (File.Exists(targetPath) && new FileInfo(targetPath).Length > 20L * 1024 * 1024)
        {
            progress?.Report(1.0);
            return;
        }

        await _loadLock.WaitAsync(cancellationToken);
        try
        {
            if (File.Exists(targetPath) && new FileInfo(targetPath).Length > 20L * 1024 * 1024)
            {
                progress?.Report(1.0);
                return;
            }

            Directory.CreateDirectory(ModelsDirectory);
            var partPath = targetPath + ".part";
            if (File.Exists(partPath)) File.Delete(partPath);

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Atoll-LocalAI");
            using var response = await http.GetAsync(opt.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? opt.ApproxBytes;
            await using (var remote = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var local = File.Create(partPath))
            {
                var buffer = new byte[81920];
                long downloaded = 0;
                int read;
                while ((read = await remote.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await local.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    downloaded += read;
                    if (totalBytes > 0)
                        progress?.Report(Math.Clamp((double)downloaded / totalBytes, 0, 0.99));
                }
            }

            File.Move(partPath, targetPath, overwrite: true);
            progress?.Report(1.0);
            Log.Write($"local whisper: downloaded {opt.FileName}");
        }
        catch
        {
            var partPath = targetPath + ".part";
            if (File.Exists(partPath))
                try { File.Delete(partPath); } catch { }
            throw;
        }
        finally
        {
            _loadLock.Release();
        }
    }

    public async Task<string> TranscribeSamplesAsync(
        float[] mono16kSamples,
        IProgress<double>? downloadProgress = null,
        CancellationToken cancellationToken = default,
        string? modelIdOverride = null)
    {
        if (mono16kSamples.Length < 1600) return ""; // < 0.1s
        var modelId = ResolveModel(modelIdOverride ?? _selectedModelId).Id;
        await EnsureModelDownloadedAsync(downloadProgress, cancellationToken, modelId);
        var processor = await GetProcessorAsync(modelId, cancellationToken);

        await _inferLock.WaitAsync(cancellationToken);
        try
        {
            if (_disposed) return "";
            Interlocked.Exchange(ref _lastUsedTickUtc, Environment.TickCount64);
            var segments = new List<string>();
            await foreach (var segment in processor.ProcessAsync(mono16kSamples, cancellationToken))
            {
                if (segment.NoSpeechProbability > 0.60f) continue;
                var text = CleanWhisperSegment(segment.Text);
                if (!string.IsNullOrWhiteSpace(text))
                    segments.Add(text);
            }
            Interlocked.Exchange(ref _lastUsedTickUtc, Environment.TickCount64);
            return string.Join(" ", segments).Trim();
        }
        finally
        {
            _inferLock.Release();
        }
    }

    public async Task<string> TranscribeWav16kMonoAsync(
        string wavPath,
        IProgress<double>? downloadProgress = null,
        CancellationToken cancellationToken = default,
        string? modelIdOverride = null)
    {
        var samples = await Task.Run(() => ReadWavAsMono16kFloats(wavPath), cancellationToken);
        return await TranscribeSamplesAsync(samples, downloadProgress, cancellationToken, modelIdOverride);
    }

    /// <summary>Immediately releases native C++ Whisper weights to reclaim RAM.</summary>
    public async Task UnloadModelAsync()
    {
        await _inferLock.WaitAsync();
        try
        {
            await _loadLock.WaitAsync();
            try
            {
                if (_processor == null && _factory == null) return;
                try { _processor?.Dispose(); } catch { }
                try { _factory?.Dispose(); } catch { }
                _processor = null;
                _factory = null;
                _loadedModelPath = null;
                Log.Write("local whisper: unloaded model to free RAM");
            }
            finally
            {
                _loadLock.Release();
            }
        }
        finally
        {
            _inferLock.Release();
        }
    }

    private void TryUnloadIfIdle()
    {
        if (_disposed || _processor == null) return;
        var last = Interlocked.Read(ref _lastUsedTickUtc);
        if (last == 0) return;
        if (Environment.TickCount64 - last < 150_000) return; // 2.5 min idle threshold
        if (!_inferLock.Wait(0)) return;
        try
        {
            if (!_loadLock.Wait(0)) return;
            try
            {
                if (_processor == null || Environment.TickCount64 - Interlocked.Read(ref _lastUsedTickUtc) < 150_000) return;
                try { _processor.Dispose(); } catch { }
                try { _factory?.Dispose(); } catch { }
                _processor = null;
                _factory = null;
                _loadedModelPath = null;
                Log.Write("local whisper: auto-unloaded after idle to free RAM");
            }
            finally { _loadLock.Release(); }
        }
        finally { _inferLock.Release(); }
    }

    internal static float[] ReadWavAsMono16kFloats(string wavPath)
    {
        using var reader = new WaveFileReader(wavPath);
        var provider = reader.ToSampleProvider();
        int channels = Math.Max(1, reader.WaveFormat.Channels);
        int srcRate = Math.Max(1, reader.WaveFormat.SampleRate);
        var mono = new List<float>();
        var buf = new float[srcRate * channels];
        int read;
        while ((read = provider.Read(buf)) > 0)
        {
            int frames = read / channels;
            for (int f = 0; f < frames; f++)
            {
                float sum = 0;
                int at = f * channels;
                for (int c = 0; c < channels; c++) sum += buf[at + c];
                mono.Add(sum / channels);
            }
        }
        return LocalAiAudio.ResampleLinear(mono, srcRate, LocalAiAudio.WhisperSampleRate);
    }

    internal static string CleanWhisperSegment(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var cleaned = NoiseMarkerRegex.Replace(text, " ");
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
        // Filter common Whisper silence hallucinations
        var lower = cleaned.ToLowerInvariant().Trim('.', '!', '?', ',', '…', ' ');
        if (lower is "" or "субтитры сделал dimatorzok" or "редактор субтитров а.синецкая корректор а.егорова"
            or "продолжение следует" or "спасибо за просмотр" or "спасибо за внимание"
            or "thank you" or "thanks for watching" or "you")
            return "";
        return cleaned;
    }

    private async Task<WhisperProcessor> GetProcessorAsync(string modelId, CancellationToken cancellationToken)
    {
        var modelPath = ModelPathFor(modelId);
        if (_processor != null && _loadedModelPath == modelPath)
            return _processor;

        await _loadLock.WaitAsync(cancellationToken);
        try
        {
            if (_processor != null && _loadedModelPath == modelPath)
                return _processor;

            _processor?.Dispose();
            _factory?.Dispose();

            var factory = WhisperFactory.FromPath(modelPath);
            int threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
            var processor = factory.CreateBuilder()
                .WithLanguage("ru")
                .WithThreads(threads)
                .WithNoContext()
                .Build();

            _factory = factory;
            _processor = processor;
            _loadedModelPath = modelPath;
            return processor;
        }
        finally
        {
            _loadLock.Release();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        try { _idleUnloadTimer.Dispose(); } catch { }
        try { _processor?.Dispose(); } catch { }
        try { _factory?.Dispose(); } catch { }
        _processor = null;
        _factory = null;
    }
}

/// <summary>
/// Captures a single spoken utterance from the microphone (16 kHz mono) with automatic
/// Voice Activity Detection (VAD) end-of-speech stop, or manual stop via CancellationToken.
/// </summary>
public static class LocalVadVoiceRecorder
{
    public const float MinSpeechThreshold = 0.0065f;

    public static async Task<float[]> CaptureUtteranceAsync(
        CancellationToken stopEarlyToken,
        TimeSpan? maxDuration = null,
        TimeSpan? initialSilenceTimeout = null,
        TimeSpan? endSilenceTimeout = null)
    {
        var maxDur = maxDuration ?? TimeSpan.FromSeconds(22);
        var initSilence = initialSilenceTimeout ?? TimeSpan.FromSeconds(6);
        var endSilence = endSilenceTimeout ?? TimeSpan.FromMilliseconds(1300);

        var sync = new object();
        var samples = new List<float>(16_000 * 6);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        bool speechStarted = false;
        float noiseFloor = 0.003f;
        DateTime startedAt = DateTime.UtcNow;
        DateTime lastSpeechAt = DateTime.UtcNow;

        using var mic = new WaveIn
        {
            WaveFormat = new WaveFormat(LocalAiAudio.WhisperSampleRate, 16, 1),
            BufferMilliseconds = 80,
            NumberOfBuffers = 4,
        };

        mic.DataAvailable += (_, e) =>
        {
            if (e.BytesRecorded <= 0) return;
            int count = e.BytesRecorded / 2;
            double sumSq = 0;
            var chunk = new float[count];
            for (int i = 0; i < count; i++)
            {
                short s = (short)(e.Buffer[i * 2] | (e.Buffer[i * 2 + 1] << 8));
                float f = s / 32768f;
                chunk[i] = f;
                sumSq += f * f;
            }
            float rms = (float)Math.Sqrt(sumSq / Math.Max(1, count));
            var now = DateTime.UtcNow;

            bool shouldStop = false;
            lock (sync)
            {
                samples.AddRange(chunk);
                float threshold = Math.Clamp(noiseFloor * 2.5f, MinSpeechThreshold, 0.030f);
                if (rms >= threshold)
                {
                    speechStarted = true;
                    lastSpeechAt = now;
                }
                else
                {
                    noiseFloor = noiseFloor * 0.90f + rms * 0.10f;
                    if (speechStarted && now - lastSpeechAt >= endSilence)
                        shouldStop = true;
                    else if (!speechStarted && now - startedAt >= initSilence)
                        shouldStop = true;
                }

                if (now - startedAt >= maxDur)
                    shouldStop = true;
            }

            if (shouldStop)
                done.TrySetResult();
        };

        mic.RecordingStopped += (_, _) => done.TrySetResult();

        using var reg = stopEarlyToken.Register(() => done.TrySetResult());
        mic.StartRecording();
        try
        {
            await done.Task;
        }
        finally
        {
            try { mic.StopRecording(); } catch { }
        }

        lock (sync)
        {
            return speechStarted ? samples.ToArray() : [];
        }
    }
}

/// <summary>
/// Continuous 100% offline Russian/English wake-word listener using lightweight mic VAD (~0.1% CPU while quiet)
/// + built-in Whisper.net CPU inference (0 VRAM) only on short speech bursts.
/// Supports both bare wake phrases ("Привет, Атолл") and single-breath commands ("Привет, Атолл, что на экране?").
/// </summary>
public sealed class LocalWhisperWakeWordListener(LocalWhisperEngine engine) : IDisposable
{
    private const float MinSpeechStartThreshold = 0.011f;
    private const float MaxSpeechStartThreshold = 0.035f;
    private const int PreRollSamples = 16_000 * 7 / 10;     // 0.7 s pre-roll
    private const int PadSilenceSamples = 16_000 * 2 / 10;  // 0.2 s pad for Whisper stability
    private const int MinBurstSamples = 16_000 * 45 / 100;  // 0.45 s
    private const int MaxBurstSamples = 16_000 * 5;         // 5.0 s

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _bufLock = new();
    private readonly Queue<float> _preRoll = new(PreRollSamples + 2048);
    private readonly List<float> _activeBurst = [];
    private WaveIn? _mic;
    private CancellationTokenSource? _cts;
    private IReadOnlyList<string> _phrases = [];
    private float _noiseFloor = 0.003f;
    private int _consecutiveLoudFrames;
    private bool _inSpeech;
    private DateTime _lastSpeechAt;
    private DateTime _lastTriggerUtc = DateTime.MinValue;
    private int _recognizing;
    private int _debugBurstLogs;
    private bool _running;
    private bool _disposed;

    public bool IsRunning => _running;
    public event Action<string, string>? WakeWordDetected;
    public event Action<string>? StatusChanged;

    public async Task StartAsync(string? configuredPhrases)
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed) return;
            StopLocked();

            _phrases = LocalAiAssistantLogic.ParseWakePhrases(configuredPhrases);
            if (!engine.IsSelectedModelDownloaded)
            {
                StatusChanged?.Invoke("Для фразы активации скачайте встроенный Whisper (нажмите «Голос» или Ctrl+Alt+V).");
                return;
            }

            var cts = new CancellationTokenSource();
            var mic = new WaveIn
            {
                WaveFormat = new WaveFormat(LocalAiAudio.WhisperSampleRate, 16, 1),
                BufferMilliseconds = 100,
                NumberOfBuffers = 4,
            };

            lock (_bufLock)
            {
                _preRoll.Clear();
                _activeBurst.Clear();
                _inSpeech = false;
            }

            mic.DataAvailable += OnMicData;
            mic.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null)
                    Log.Write("whisper wake mic: " + e.Exception.GetType().Name + ": " + e.Exception.Message);
            };

            mic.StartRecording();
            _cts = cts;
            _mic = mic;
            _running = true;
            _noiseFloor = 0.003f;
            Log.Write("whisper wake: started (" + string.Join(", ", _phrases) + ")");
            StatusChanged?.Invoke("");
        }
        catch (Exception ex)
        {
            Log.Write("whisper wake start: " + ex.GetType().Name + ": " + ex.Message);
            StatusChanged?.Invoke("Не удалось запустить микрофон для фразы активации: " + ex.Message);
            StopLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            StopLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void StopLocked()
    {
        _running = false;
        try { _cts?.Cancel(); } catch { }
        var mic = _mic;
        _mic = null;
        if (mic != null)
        {
            mic.DataAvailable -= OnMicData;
            try { mic.StopRecording(); } catch { }
            try { mic.Dispose(); } catch { }
        }
        try { _cts?.Dispose(); } catch { }
        _cts = null;
    }

    private void OnMicData(object? sender, WaveInEventArgs e)
    {
        if (!_running || e.BytesRecorded <= 0) return;
        int count = e.BytesRecorded / 2;
        double sumSq = 0;
        var chunk = new float[count];
        for (int i = 0; i < count; i++)
        {
            short s = (short)(e.Buffer[i * 2] | (e.Buffer[i * 2 + 1] << 8));
            float f = s / 32768f;
            chunk[i] = f;
            sumSq += f * f;
        }
        float rms = (float)Math.Sqrt(sumSq / Math.Max(1, count));
        var now = DateTime.UtcNow;

        float[]? readyBurst = null;
        lock (_bufLock)
        {
            float startThreshold = Math.Clamp(_noiseFloor * 2.5f, MinSpeechStartThreshold, MaxSpeechStartThreshold);
            if (!_inSpeech)
            {
                foreach (var s in chunk)
                {
                    _preRoll.Enqueue(s);
                    if (_preRoll.Count > PreRollSamples) _preRoll.Dequeue();
                }

                if (rms >= startThreshold)
                {
                    _consecutiveLoudFrames++;
                    if (_consecutiveLoudFrames >= 2)
                    {
                        _inSpeech = true;
                        _lastSpeechAt = now;
                        _activeBurst.Clear();
                        _activeBurst.AddRange(_preRoll);
                        _preRoll.Clear();
                        _consecutiveLoudFrames = 0;
                    }
                }
                else
                {
                    _consecutiveLoudFrames = 0;
                    _noiseFloor = _noiseFloor * 0.94f + rms * 0.06f;
                }
            }
            else
            {
                _activeBurst.AddRange(chunk);
                if (rms >= startThreshold * 0.65f)
                    _lastSpeechAt = now;

                bool silenceEnded = (now - _lastSpeechAt).TotalMilliseconds >= 650;
                bool maxReached = _activeBurst.Count >= MaxBurstSamples;
                if (silenceEnded || maxReached)
                {
                    if (_activeBurst.Count >= MinBurstSamples)
                    {
                        readyBurst = new float[PadSilenceSamples + _activeBurst.Count + PadSilenceSamples];
                        _activeBurst.CopyTo(readyBurst, PadSilenceSamples);
                    }
                    _activeBurst.Clear();
                    _inSpeech = false;
                }
            }
        }

        if (readyBurst != null && Interlocked.CompareExchange(ref _recognizing, 1, 0) == 0)
        {
            var token = _cts?.Token ?? CancellationToken.None;
            _ = ProcessBurstAsync(readyBurst, token);
        }
    }

    private async Task ProcessBurstAsync(float[] samples, CancellationToken ct)
    {
        try
        {
            if (!_running || ct.IsCancellationRequested) return;
            // Always use fast lightweight "base" for wake-word bursts if available (saves ~600 MB RAM vs "small")
            var wakeModel = LocalWhisperEngine.IsModelDownloadedFor("base") ? "base" : engine.SelectedModelId;
            var heard = await engine.TranscribeSamplesAsync(samples, cancellationToken: ct, modelIdOverride: wakeModel);
            if (!_running || ct.IsCancellationRequested || string.IsNullOrWhiteSpace(heard)) return;

            if (_debugBurstLogs < 15)
            {
                _debugBurstLogs++;
                Log.Write($"whisper wake heard (#{_debugBurstLogs}): \"{heard}\"");
            }

            var match = LocalAiAssistantLogic.ExtractWakeCommand(heard, _phrases);
            if (!match.Matched) return;

            var now = DateTime.UtcNow;
            if (now - _lastTriggerUtc < TimeSpan.FromSeconds(3)) return;
            _lastTriggerUtc = now;

            Log.Write($"whisper wake matched: \"{heard}\" -> inline=\"{match.InlineCommand}\"");
            WakeWordDetected?.Invoke(match.MatchedPhrase, match.InlineCommand);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Write("whisper wake infer: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _recognizing, 0);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        StopLocked();
    }
}
