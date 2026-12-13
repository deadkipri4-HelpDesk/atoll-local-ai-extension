using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using NAudio.Wave;
using WinSpeechRec = global::Windows.Media.SpeechRecognition;
using WinSpeechSynth = global::Windows.Media.SpeechSynthesis;

namespace DynamicIsland.Services;

public sealed record WhisperChunkBatch(IReadOnlyList<string> ChunkPaths, bool HasSpeech, TimeSpan Duration) : IDisposable
{
    public void Dispose()
    {
        foreach (var path in ChunkPaths)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) { Log.Write("local AI chunk cleanup: " + ex.GetType().Name); }
        }
    }
}

/// <summary>
/// Pure-managed audio preparation for local Whisper transcription (16 kHz 16-bit mono PCM WAV,
/// RMS silence detection, and automatic chunking for long calls), plus offline Windows TTS and
/// Windows Speech Recognition fallback.
/// </summary>
public static class LocalAiAudio
{
    public const int WhisperSampleRate = 16_000;
    private const float SilencePeakThreshold = 0.008f;

    /// <summary>
    /// Converts any PCM/IEEE-float WAV (such as 48 kHz 32-bit stereo WASAPI loopback) into one or more
    /// 16 kHz 16-bit mono PCM WAV chunks ready for Whisper.
    /// When the source is already 16 kHz 16-bit mono PCM, streams directly with minimal RAM.
    /// </summary>
    public static WhisperChunkBatch PrepareWhisperChunks(string sourceWavPath, int maxChunkSeconds = 600)
    {
        using var reader = new WaveFileReader(sourceWavPath);
        var sourceFormat = reader.WaveFormat;
        if (sourceFormat.Encoding == WaveFormatEncoding.Pcm &&
            sourceFormat.SampleRate == WhisperSampleRate &&
            sourceFormat.Channels == 1 &&
            sourceFormat.BitsPerSample == 16)
        {
            return SplitPcm16kMonoStreaming(reader, maxChunkSeconds);
        }

        var provider = reader.ToSampleProvider();

        int channels = Math.Max(1, sourceFormat.Channels);
        int srcRate = Math.Max(1, sourceFormat.SampleRate);
        int samplesPerChunk = Math.Max(WhisperSampleRate, maxChunkSeconds * WhisperSampleRate);

        var monoBuffer = new List<float>();
        var readBuf = new float[srcRate * channels];
        float peak = 0f;
        int read;
        while ((read = provider.Read(readBuf)) > 0)
        {
            int frames = read / channels;
            for (int f = 0; f < frames; f++)
            {
                float sum = 0f;
                int offset = f * channels;
                for (int c = 0; c < channels; c++)
                    sum += readBuf[offset + c];
                float sample = sum / channels;
                float abs = Math.Abs(sample);
                if (abs > peak) peak = abs;
                monoBuffer.Add(sample);
            }
        }

        if (monoBuffer.Count == 0)
            return new WhisperChunkBatch([], HasSpeech: false, Duration: TimeSpan.Zero);

        var duration = TimeSpan.FromSeconds((double)monoBuffer.Count / srcRate);
        bool hasSpeech = peak >= SilencePeakThreshold;
        if (!hasSpeech)
            return new WhisperChunkBatch([], HasSpeech: false, Duration: duration);

        float[] resampled = ResampleLinear(monoBuffer, srcRate, WhisperSampleRate);
        var paths = new List<string>();
        var targetFormat = new WaveFormat(WhisperSampleRate, 16, 1);

        try
        {
            for (int offset = 0; offset < resampled.Length; offset += samplesPerChunk)
            {
                int count = Math.Min(samplesPerChunk, resampled.Length - offset);
                var chunkPath = Path.Combine(Path.GetTempPath(), $"Atoll-whisper-{Guid.NewGuid():N}.wav");
                using (var writer = new WaveFileWriter(chunkPath, targetFormat))
                {
                    var pcm = new byte[count * 2];
                    for (int i = 0; i < count; i++)
                    {
                        float clamped = Math.Clamp(resampled[offset + i], -1f, 1f);
                        short val = (short)Math.Round(clamped * short.MaxValue);
                        pcm[i * 2] = (byte)(val & 0xFF);
                        pcm[i * 2 + 1] = (byte)((val >> 8) & 0xFF);
                    }
                    writer.Write(pcm, 0, pcm.Length);
                }
                paths.Add(chunkPath);
            }
        }
        catch
        {
            foreach (var p in paths)
                try { File.Delete(p); } catch { }
            throw;
        }

        return new WhisperChunkBatch(paths, HasSpeech: true, Duration: duration);
    }

    private static WhisperChunkBatch SplitPcm16kMonoStreaming(WaveFileReader reader, int maxChunkSeconds)
    {
        long totalBytes = reader.Length;
        if (totalBytes <= 0)
            return new WhisperChunkBatch([], HasSpeech: false, Duration: TimeSpan.Zero);

        var duration = TimeSpan.FromSeconds((double)totalBytes / (WhisperSampleRate * 2));
        long bytesPerChunk = Math.Max(WhisperSampleRate * 2L, maxChunkSeconds * WhisperSampleRate * 2L);
        var targetFormat = new WaveFormat(WhisperSampleRate, 16, 1);
        var buffer = new byte[65536];
        var paths = new List<string>();
        bool anySpeech = false;

        try
        {
            long remaining = totalBytes;
            while (remaining > 0)
            {
                long chunkTarget = Math.Min(bytesPerChunk, remaining);
                var chunkPath = Path.Combine(Path.GetTempPath(), $"Atoll-whisper-{Guid.NewGuid():N}.wav");
                float chunkPeak = 0f;
                long written = 0;

                using (var writer = new WaveFileWriter(chunkPath, targetFormat))
                {
                    while (written < chunkTarget)
                    {
                        int toRead = (int)Math.Min(buffer.Length, chunkTarget - written);
                        toRead -= toRead % 2;
                        if (toRead <= 0) break;
                        int read = reader.Read(buffer, 0, toRead);
                        if (read <= 0) { remaining = 0; break; }
                        writer.Write(buffer, 0, read);
                        written += read;
                        for (int i = 0; i + 1 < read; i += 2)
                        {
                            short s = (short)(buffer[i] | (buffer[i + 1] << 8));
                            float abs = Math.Abs(s / 32768f);
                            if (abs > chunkPeak) chunkPeak = abs;
                        }
                    }
                }

                remaining -= written;
                if (written > 0 && chunkPeak >= SilencePeakThreshold)
                {
                    anySpeech = true;
                    paths.Add(chunkPath);
                }
                else
                {
                    try { File.Delete(chunkPath); } catch { }
                }
            }
        }
        catch
        {
            foreach (var p in paths)
                try { File.Delete(p); } catch { }
            throw;
        }

        return new WhisperChunkBatch(paths, HasSpeech: anySpeech, Duration: duration);
    }

    internal static float[] ResampleLinear(IReadOnlyList<float> input, int srcRate, int dstRate)
    {
        if (input.Count == 0) return [];
        if (srcRate == dstRate)
        {
            var copy = new float[input.Count];
            for (int i = 0; i < input.Count; i++) copy[i] = input[i];
            return copy;
        }

        double ratio = (double)srcRate / dstRate;
        int outLen = Math.Max(1, (int)Math.Round(input.Count / ratio));
        var output = new float[outLen];
        for (int i = 0; i < outLen; i++)
        {
            double pos = i * ratio;
            int idx = (int)pos;
            if (idx >= input.Count - 1)
            {
                output[i] = input[^1];
            }
            else
            {
                float frac = (float)(pos - idx);
                output[i] = input[idx] + (input[idx + 1] - input[idx]) * frac;
            }
        }
        return output;
    }

    /// <summary>
    /// One-shot dictation using Windows built-in speech recognition as a fallback when no local Whisper server is configured.
    /// </summary>
    public static async Task<string> RecognizeOnceWithWindowsAsync(CancellationToken cancellationToken = default)
    {
        WinSpeechRec.SpeechRecognizer? recognizer = null;
        try
        {
            var lang = TryPickWindowsSpeechLanguage();
            recognizer = lang != null
                ? new WinSpeechRec.SpeechRecognizer(lang)
                : new WinSpeechRec.SpeechRecognizer();

            recognizer.Timeouts.InitialSilenceTimeout = TimeSpan.FromSeconds(6);
            recognizer.Timeouts.EndSilenceTimeout = TimeSpan.FromSeconds(1.3);
            recognizer.Timeouts.BabbleTimeout = TimeSpan.FromSeconds(25);

            var compile = await recognizer.CompileConstraintsAsync();
            if (compile.Status != WinSpeechRec.SpeechRecognitionResultStatus.Success)
                throw new InvalidOperationException("Не удалось инициализировать встроенное распознавание речи Windows.");

            var op = recognizer.RecognizeAsync();
            using var reg = cancellationToken.Register(() =>
            {
                try { op.Cancel(); } catch { }
            });

            var result = await op;
            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(cancellationToken);

            if (result.Status == WinSpeechRec.SpeechRecognitionResultStatus.TimeoutExceeded)
                return "";
            if (result.Status != WinSpeechRec.SpeechRecognitionResultStatus.Success)
                throw new InvalidOperationException("Распознавание речи Windows не завершилось (" + result.Status + ").");

            return (result.Text ?? "").Trim();
        }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x80045509))
        {
            throw new InvalidOperationException(
                "В Windows отключено распознавание речи. Включите его в «Параметры → Конфиденциальность → Речь» или укажите локальный Whisper-сервер в настройках Local AI.", ex);
        }
        finally
        {
            recognizer?.Dispose();
        }
    }

    private static global::Windows.Globalization.Language? TryPickWindowsSpeechLanguage()
    {
        try
        {
            var supported = WinSpeechRec.SpeechRecognizer.SupportedTopicLanguages;
            var ru = supported.FirstOrDefault(l => l.LanguageTag.StartsWith("ru", StringComparison.OrdinalIgnoreCase));
            return ru ?? WinSpeechRec.SpeechRecognizer.SystemSpeechLanguage;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// Offline local text-to-speech: uses Piper neural Russian voices (0 VRAM, natural human intonation)
/// with automatic fallback to Windows OneCore voices, played through NAudio for instant stop & live volume.
/// </summary>
public sealed class LocalSpeechSpeaker : IDisposable
{
    private readonly object _sync = new();
    private readonly LocalPiperTtsEngine _piper = new();
    private CancellationTokenSource? _cts;
    private WaveOut? _player;
    private WaveFileReader? _reader;
    private MemoryStream? _stream;
    private float _volume = 0.85f;
    private string _voiceId = LocalPiperTtsEngine.DefaultVoiceId;
    private bool _speaking;

    public bool IsSpeaking { get { lock (_sync) return _speaking; } }
    public event Action<bool>? SpeakingChanged;
    public event Action<string>? StatusChanged;

    public void SetVolume(int percent)
    {
        _volume = Math.Clamp(percent, 0, 100) / 100f;
        lock (_sync)
        {
            if (_player != null)
            {
                try { _player.Volume = _volume; } catch { }
            }
        }
    }

    public void SetVoice(string? voiceId)
    {
        _voiceId = LocalPiperTtsEngine.ResolveVoice(voiceId).Id;
    }

    public Task EnsureVoiceReadyAsync(string? voiceId, CancellationToken ct = default)
    {
        var resolved = LocalPiperTtsEngine.ResolveVoice(voiceId).Id;
        if (resolved == LocalPiperTtsEngine.WindowsVoiceId) return Task.CompletedTask;
        var progress = new Progress<string>(msg => StatusChanged?.Invoke(msg));
        return _piper.EnsureVoiceInstalledAsync(resolved, progress, ct);
    }

    public async Task SpeakAsync(string text, CancellationToken externalToken = default)
    {
        var clean = LocalAiAssistantLogic.CleanForSpeech(text);
        if (string.IsNullOrWhiteSpace(clean)) return;

        Stop();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        lock (_sync)
        {
            _cts = cts;
            _speaking = true;
        }
        SpeakingChanged?.Invoke(true);

        try
        {
            byte[]? wavBytes = null;
            var voiceId = _voiceId;
            if (voiceId != LocalPiperTtsEngine.WindowsVoiceId)
            {
                try
                {
                    var progress = new Progress<string>(msg => StatusChanged?.Invoke(msg));
                    wavBytes = await _piper.SynthesizeToWavAsync(clean, voiceId, progress, cts.Token);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Log.Write("local AI piper TTS fallback to Windows: " + ex.GetType().Name + ": " + ex.Message);
                    StatusChanged?.Invoke("Нейроголос недоступен, использую системный голос Windows.");
                }
            }

            if (cts.IsCancellationRequested) return;

            MemoryStream ms;
            if (wavBytes != null)
            {
                ms = new MemoryStream(wavBytes, writable: false);
            }
            else
            {
                using var synth = new WinSpeechSynth.SpeechSynthesizer();
                var preferRussian = Regex.IsMatch(clean, @"\p{IsCyrillic}");
                var voice = WinSpeechSynth.SpeechSynthesizer.AllVoices.FirstOrDefault(v =>
                    v.Language.StartsWith(preferRussian ? "ru" : "en", StringComparison.OrdinalIgnoreCase));
                if (voice != null) synth.Voice = voice;

                using var speechStream = await synth.SynthesizeTextToStreamAsync(clean);
                if (cts.IsCancellationRequested) return;

                ms = new MemoryStream();
                using (var netStream = speechStream.AsStreamForRead())
                    await netStream.CopyToAsync(ms, cts.Token);
                ms.Position = 0;
            }

            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reader = new WaveFileReader(ms);
            var player = new WaveOut { Volume = _volume };
            player.PlaybackStopped += (_, _) => done.TrySetResult();

            lock (_sync)
            {
                if (cts.IsCancellationRequested)
                {
                    player.Dispose();
                    reader.Dispose();
                    ms.Dispose();
                    return;
                }
                _stream = ms;
                _reader = reader;
                _player = player;
                player.Init(reader);
                player.Play();
            }

            using var reg = cts.Token.Register(() =>
            {
                try { player.Stop(); } catch { }
                done.TrySetResult();
            });
            await done.Task;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Write("local AI TTS: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            CleanupPlayback(cts);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        WaveOut? player;
        lock (_sync)
        {
            cts = _cts;
            player = _player;
        }
        try { cts?.Cancel(); } catch { }
        try { player?.Stop(); } catch { }
    }

    private void CleanupPlayback(CancellationTokenSource owner)
    {
        bool notify = false;
        lock (_sync)
        {
            if (!ReferenceEquals(_cts, owner)) return;
            try { _player?.Dispose(); } catch { }
            try { _reader?.Dispose(); } catch { }
            try { _stream?.Dispose(); } catch { }
            _player = null;
            _reader = null;
            _stream = null;
            _cts = null;
            if (_speaking)
            {
                _speaking = false;
                notify = true;
            }
        }
        try { owner.Dispose(); } catch { }
        if (notify) SpeakingChanged?.Invoke(false);
    }

    public void Dispose() => Stop();
}

/// <summary>
/// Downmixes and resamples arbitrary WASAPI loopback audio (e.g. 48/96 kHz 32-bit float stereo/7.1)
/// straight into compact 16 kHz 16-bit mono PCM WAV on the fly (~1.9 MB/min instead of 23-92 MB/min),
/// allowing multi-hour call recordings without hitting memory or size limits.
/// </summary>
public sealed class StreamingMono16kWavWriter : IDisposable
{
    private readonly WaveFileWriter _writer;
    private readonly int _channels;
    private readonly bool _isFloat;
    private readonly int _bytesPerSample;
    private readonly double _step;
    private double _phase;
    private float _prevSample;
    private bool _hasPrev;

    public long Position => _writer.Position;

    public StreamingMono16kWavWriter(string outputPath, WaveFormat sourceFormat)
    {
        _channels = Math.Max(1, sourceFormat.Channels);
        _isFloat = sourceFormat.Encoding == WaveFormatEncoding.IeeeFloat ||
                   (sourceFormat is WaveFormatExtensible && sourceFormat.BitsPerSample == 32);
        _bytesPerSample = _isFloat ? 4 : Math.Max(2, sourceFormat.BitsPerSample / 8);
        _step = (double)Math.Max(1, sourceFormat.SampleRate) / LocalAiAudio.WhisperSampleRate;
        _writer = new WaveFileWriter(outputPath, new WaveFormat(LocalAiAudio.WhisperSampleRate, 16, 1));
    }

    public void Write(ReadOnlySpan<byte> buffer)
    {
        int frameBytes = _channels * _bytesPerSample;
        if (frameBytes <= 0 || buffer.Length < frameBytes) return;
        int frames = buffer.Length / frameBytes;
        if (frames <= 0) return;

        var mono = new float[frames];
        for (int f = 0; f < frames; f++)
        {
            float sum = 0f;
            int frameOffset = f * frameBytes;
            for (int c = 0; c < _channels; c++)
            {
                int at = frameOffset + c * _bytesPerSample;
                sum += _isFloat
                    ? BitConverter.ToSingle(buffer.Slice(at, 4))
                    : BitConverter.ToInt16(buffer.Slice(at, 2)) / 32768f;
            }
            mono[f] = sum / _channels;
        }

        int estimatedOut = (int)(frames / _step) + 4;
        var pcm = new byte[estimatedOut * 2];
        int outIdx = 0;

        while (_phase < frames)
        {
            int idx = (int)Math.Floor(_phase);
            float frac = (float)(_phase - idx);
            float s0 = idx < 0 ? (_hasPrev ? _prevSample : mono[0]) : mono[idx];
            float s1 = (idx + 1) < frames ? mono[idx + 1] : mono[frames - 1];
            float sample = Math.Clamp(s0 + (s1 - s0) * frac, -1f, 1f);
            short val = (short)Math.Round(sample * short.MaxValue);
            if (outIdx + 1 >= pcm.Length) Array.Resize(ref pcm, pcm.Length * 2);
            pcm[outIdx++] = (byte)(val & 0xFF);
            pcm[outIdx++] = (byte)((val >> 8) & 0xFF);
            _phase += _step;
        }

        _phase -= frames;
        _prevSample = mono[frames - 1];
        _hasPrev = true;

        if (outIdx > 0)
            _writer.Write(pcm, 0, outIdx);
    }

    public void Dispose() => _writer.Dispose();
}

/// <summary>
/// Lightweight background wake-phrase listener using Windows built-in speech recognition
/// with a constrained phrase list (0 VRAM, minimal CPU). Automatically restarts after silence timeouts
/// and can be cleanly paused while voice input, TTS, or call recording uses the audio devices.
/// </summary>
public sealed class LocalWakeWordListener : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WinSpeechRec.SpeechRecognizer? _recognizer;
    private IReadOnlyList<string> _phrases = [];
    private DateTime _lastTriggerUtc = DateTime.MinValue;
    private bool _running;
    private bool _disposed;

    public bool IsRunning => _running;
    public event Action<string>? WakeWordDetected;
    public event Action<string>? ErrorChanged;

    public async Task StartAsync(string? configuredPhrases)
    {
        await _gate.WaitAsync();
        try
        {
            if (_disposed) return;
            await StopLockedAsync();

            _phrases = LocalAiAssistantLogic.ParseWakePhrases(configuredPhrases);
            var preferRussian = _phrases.Any(p => Regex.IsMatch(p, @"\p{IsCyrillic}"));
            var lang = TryPickLanguage(preferRussian);
            var recognizer = lang != null
                ? new WinSpeechRec.SpeechRecognizer(lang)
                : new WinSpeechRec.SpeechRecognizer();

            recognizer.Constraints.Add(new WinSpeechRec.SpeechRecognitionListConstraint(_phrases, "wake"));
            var compile = await recognizer.CompileConstraintsAsync();
            if (compile.Status != WinSpeechRec.SpeechRecognitionResultStatus.Success)
            {
                recognizer.Dispose();
                ErrorChanged?.Invoke("Не удалось запустить прослушивание ключевой фразы (" + compile.Status + ").");
                return;
            }

            recognizer.ContinuousRecognitionSession.ResultGenerated += OnResultGenerated;
            recognizer.ContinuousRecognitionSession.Completed += OnSessionCompleted;
            await recognizer.ContinuousRecognitionSession.StartAsync(WinSpeechRec.SpeechContinuousRecognitionMode.Default);

            _recognizer = recognizer;
            _running = true;
            ErrorChanged?.Invoke("");
        }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x80045509))
        {
            Log.Write("wake word: Windows speech privacy declined");
            ErrorChanged?.Invoke("Фраза активации отключена в Windows: включите «Параметры → Конфиденциальность → Речь» (горячая клавиша всё равно работает).");
            await StopLockedAsync();
        }
        catch (Exception ex)
        {
            Log.Write("wake word start: " + ex.GetType().Name + ": " + ex.Message);
            ErrorChanged?.Invoke("Фраза активации недоступна: " + ex.Message);
            await StopLockedAsync();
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
            await StopLockedAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopLockedAsync()
    {
        _running = false;
        var rec = _recognizer;
        _recognizer = null;
        if (rec == null) return;

        try
        {
            rec.ContinuousRecognitionSession.ResultGenerated -= OnResultGenerated;
            rec.ContinuousRecognitionSession.Completed -= OnSessionCompleted;
            await rec.ContinuousRecognitionSession.CancelAsync();
        }
        catch { }
        try { rec.Dispose(); } catch { }
    }

    private void OnResultGenerated(
        WinSpeechRec.SpeechContinuousRecognitionSession sender,
        WinSpeechRec.SpeechContinuousRecognitionResultGeneratedEventArgs args)
    {
        if (!_running) return;
        var res = args.Result;
        if (res.Confidence == WinSpeechRec.SpeechRecognitionConfidence.Rejected) return;
        var text = (res.Text ?? "").Trim();
        if (!LocalAiAssistantLogic.MatchesWakePhrase(text, _phrases)) return;

        var now = DateTime.UtcNow;
        if (now - _lastTriggerUtc < TimeSpan.FromSeconds(3)) return;
        _lastTriggerUtc = now;
        WakeWordDetected?.Invoke(text);
    }

    private void OnSessionCompleted(
        WinSpeechRec.SpeechContinuousRecognitionSession sender,
        WinSpeechRec.SpeechContinuousRecognitionCompletedEventArgs args)
    {
        if (!_running || _disposed) return;
        // Windows stops continuous sessions after long silence; gently restart if still active.
        if (args.Status is WinSpeechRec.SpeechRecognitionResultStatus.Success or WinSpeechRec.SpeechRecognitionResultStatus.TimeoutExceeded)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(400);
                await _gate.WaitAsync();
                try
                {
                    if (_running && !_disposed && _recognizer != null)
                        await _recognizer.ContinuousRecognitionSession.StartAsync(WinSpeechRec.SpeechContinuousRecognitionMode.Default);
                }
                catch (Exception ex)
                {
                    Log.Write("wake word restart: " + ex.GetType().Name + ": " + ex.Message);
                }
                finally
                {
                    _gate.Release();
                }
            });
        }
    }

    private static global::Windows.Globalization.Language? TryPickLanguage(bool preferRussian)
    {
        try
        {
            var supported = WinSpeechRec.SpeechRecognizer.SupportedGrammarLanguages;
            var prefix = preferRussian ? "ru" : "en";
            return supported.FirstOrDefault(l => l.LanguageTag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                   ?? WinSpeechRec.SpeechRecognizer.SystemSpeechLanguage;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _running = false;
        var rec = _recognizer;
        _recognizer = null;
        if (rec == null) return;
        try
        {
            rec.ContinuousRecognitionSession.ResultGenerated -= OnResultGenerated;
            rec.ContinuousRecognitionSession.Completed -= OnSessionCompleted;
            rec.ContinuousRecognitionSession.CancelAsync().AsTask().Wait(500);
        }
        catch { }
        try { rec.Dispose(); } catch { }
    }
}
