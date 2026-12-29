using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace VoxDeck;

/// <summary>
/// Real-time & offline Zero-Shot AI Voice Cloning stage (Seed-VC on local CUDA GPU).
/// Plugs directly into DspEngine.ExternalAiStage without blocking the WASAPI audio thread.
/// Uses 0 MB VRAM when stopped.
/// </summary>
public sealed class AiVoiceStage : IVoiceStage, IDisposable
{
    private const byte OpAudioChunk = 0x01;
    private const byte OpSetReference = 0x02;
    private const byte OpUpdateParams = 0x03;
    private const byte OpOfflineClone = 0x04;
    private const byte OpPingStatus = 0x05;
    private const byte OpShutdown = 0xFF;

    // Large 5.4s lock-free ring buffers so 0.60–1.00s HD blocks NEVER get truncated or chopped!
    private readonly FloatRingBuffer _txRing = new(262144, maxFill: 144000, targetFill: 48000);
    private readonly FloatRingBuffer _rxRing = new(262144, maxFill: 144000, targetFill: 48000);
    private readonly AutoResetEvent _txSignal = new(false);
    private readonly object _ipcLock = new();
    private readonly object _lifecycleLock = new();

    private Process? _proc;
    private TcpClient? _client;
    private NetworkStream? _stream;
    private Thread? _streamThread;
    private volatile bool _stopStreamThread;
    private volatile bool _intentionalStop;
    private volatile bool _disposed;
    private Task<(bool Ok, string Message)>? _inflightStart;

    private volatile bool _liveActive;
    private volatile bool _isReady;
    private volatile bool _rxPrimed;
    private volatile int _blockSamples = 28800; // 0.60s @ 48kHz (HD default)
    private volatile float _lastInferMs;
    private float _rxFadeGain;
    private float _lastRxSample;

    public string LoadedQuality { get; private set; } = "ultra";

    public bool IsRunning => _proc != null && !_proc.HasExited && _isReady;
    public bool IsLiveActive
    {
        get => _liveActive && IsRunning && !string.IsNullOrEmpty(LoadedReferencePath);
        set
        {
            _liveActive = value;
            if (value) Reset();
        }
    }

    public string GpuName { get; private set; } = "";
    public int VramMb { get; private set; }
    public float LastInferMs => _lastInferMs;
    public string LoadedReferencePath { get; private set; } = "";
    public string StatusMessage { get; private set; } = "Motor IA desligado (0 MB VRAM)";

    public event Action<string>? StatusChanged;

    public static (string? PythonExe, string? ServerScript, string? WorkerDir) LocateWorker()
    {
        // 1. Check dedicated installed directory (%LocalAppData%\BananaDesk\ai-worker)
        string localAi = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BananaDesk", "ai-worker");
        if (HasReadyWorker(localAi, out var py1, out var srv1))
            return (py1, srv1, localAi);

        // 2. Walk up from app binary directory (portable / dev repo)
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            string candidate = Path.Combine(dir, "ai-worker");
            if (HasReadyWorker(candidate, out var py, out var srv))
                return (py, srv, candidate);
            dir = Directory.GetParent(dir)?.FullName;
        }
        return (null, null, null);
    }

    public static bool IsAiModuleInstalled() => LocateWorker().PythonExe != null;

    public static string? LocateAiInstallScript()
    {
        string localScript = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BananaDesk", "install-ai-module.ps1");
        if (File.Exists(localScript)) return localScript;

        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            string c1 = Path.Combine(dir, "install-ai-module.ps1");
            if (File.Exists(c1)) return c1;
            string c2 = Path.Combine(dir, "scripts", "install-ai-module.ps1");
            if (File.Exists(c2)) return c2;
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }

    private static bool HasReadyWorker(string workerDir, out string py, out string srv)
    {
        py = Path.Combine(workerDir, ".venv", "Scripts", "python.exe");
        srv = Path.Combine(workerDir, "voxdeck_ai_server.py");
        return File.Exists(py) && File.Exists(srv);
    }

    public async Task<(bool Ok, string Message)> InstallAiModuleAsync(Action<string>? onProgress = null, CancellationToken ct = default)
    {
        string? script = LocateAiInstallScript();
        if (script == null)
            return (false, "Script install-ai-module.ps1 não encontrado na instalação do BananaDesk.");

        string targetAiDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BananaDesk", "ai-worker");

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -TargetDir \"{targetAiDir}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        var errBuf = new StringBuilder();
        using var proc = new Process { StartInfo = psi };
        proc.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                string line = e.Data.Trim();
                SetStatus(line);
                onProgress?.Invoke(line);
            }
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data) && errBuf.Length < 1200)
                errBuf.AppendLine(e.Data);
        };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);

        if (proc.ExitCode == 0 && IsAiModuleInstalled())
        {
            SetStatus("Módulo IA instalado! Pronto para ligar na GPU.");
            return (true, "Módulo IA instalado com sucesso!");
        }
        return (false, $"Falha na instalação do Módulo IA (código {proc.ExitCode}):\n{errBuf}");
    }

    public Task<(bool Ok, string Message)> StartEngineAsync(string quality = "ultra", CancellationToken ct = default)
    {
        string q = quality is "ultra" or "hd" or "fast" ? quality : "ultra";
        if (IsRunning && LoadedQuality == q) return Task.FromResult((true, $"Motor IA pronto ({GpuName})"));

        lock (_lifecycleLock)
        {
            if (IsRunning && LoadedQuality == q) return Task.FromResult((true, $"Motor IA pronto ({GpuName})"));
            if (_inflightStart != null && !_inflightStart.IsCompleted && LoadedQuality == q)
                return _inflightStart;

            LoadedQuality = q;
            _inflightStart = StartEngineCoreAsync(q, ct);
            return _inflightStart;
        }
    }

    private async Task<(bool Ok, string Message)> StartEngineCoreAsync(string quality, CancellationToken ct)
    {
        var (pyExe, serverScript, workerDir) = LocateWorker();
        if (pyExe == null || serverScript == null || workerDir == null)
            return (false, "Módulo IA opcional ainda não instalado neste PC.");

        StopEngine();
        _intentionalStop = false;
        string modeName = quality switch
        {
            "ultra" => "Ultra 44.1kHz (Whisper + RMVPE F0 + BigVGAN 44k)",
            "hd" => "Estúdio HD 22kHz (Whisper + WaveNet + BigVGAN 22k)",
            _ => "Rápido (XLSR-Tiny)"
        };
        SetStatus($"Carregando {modeName} na GPU...");

        var readyTcs = new TaskCompletionSource<(int Port, string Gpu, int Vram)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastErr = new StringBuilder();
        var logLines = new StringBuilder();

        var psi = new ProcessStartInfo
        {
            FileName = pyExe,
            Arguments = $"-u \"{serverScript}\" --port 0 --quality {quality} --fp16",
            WorkingDirectory = workerDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Data)) return;
            string line = e.Data.Trim();
            lock (logLines)
            {
                if (logLines.Length < 4000) logLines.AppendLine(line);
            }
            if (line.StartsWith("VOXDECK_AI_READY ", StringComparison.Ordinal))
            {
                int port = 0, vram = 0;
                string gpu = "GPU";
                foreach (var token in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (token.StartsWith("port=") && int.TryParse(token[5..], out int p)) port = p;
                    else if (token.StartsWith("vram_mb=") && int.TryParse(token[8..], out int v)) vram = v;
                }
                int gpuIdx = line.IndexOf("gpu=", StringComparison.Ordinal);
                int vramIdx = line.IndexOf(" vram_mb=", StringComparison.Ordinal);
                if (gpuIdx >= 0 && vramIdx > gpuIdx) gpu = line[(gpuIdx + 4)..vramIdx];
                readyTcs.TrySetResult((port, gpu, vram));
            }
            else if (line.StartsWith("[VoxDeck-AI]", StringComparison.Ordinal))
            {
                SetStatus(line.Replace("[VoxDeck-AI]", "").Trim());
            }
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                lock (lastErr)
                {
                    if (lastErr.Length < 2000) lastErr.AppendLine(e.Data);
                }
            }
        };
        proc.Exited += (_, _) =>
        {
            if (_intentionalStop) return;
            Task.Run(async () =>
            {
                await Task.Delay(200); // allow stderr async pipe to flush
                string errText;
                lock (lastErr) errText = lastErr.ToString().Trim();
                try
                {
                    string logPath = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "BananaDesk", "ai_worker.log");
                    Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                    string outText;
                    lock (logLines) outText = logLines.ToString();
                    File.WriteAllText(logPath, $"ExitCode={proc.ExitCode}\n--- STDOUT ---\n{outText}\n--- STDERR ---\n{errText}");
                }
                catch { }
                readyTcs.TrySetException(new InvalidOperationException(
                    string.IsNullOrEmpty(errText)
                        ? $"Motor IA encerrou (código {proc.ExitCode})."
                        : $"Motor IA encerrou (código {proc.ExitCode}):\n{errText}"));
                _isReady = false;
                SetStatus("Motor IA desligado (0 MB VRAM)");
            });
        };

        lock (_lifecycleLock)
        {
            _proc = proc;
        }

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));
            using var reg = timeoutCts.Token.Register(() => readyTcs.TrySetCanceled());

            var (port, gpu, vram) = await readyTcs.Task.ConfigureAwait(false);
            GpuName = gpu;
            VramMb = vram;

            var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync("127.0.0.1", port, timeoutCts.Token).ConfigureAwait(false);

            lock (_lifecycleLock)
            {
                _client = tcp;
                _stream = tcp.GetStream();
                _isReady = true;
                _stopStreamThread = false;
                _streamThread = new Thread(StreamWorkerLoop)
                {
                    IsBackground = true,
                    Name = "VoxDeck-AI-Stream",
                    Priority = ThreadPriority.AboveNormal
                };
                _streamThread.Start();
            }

            SetStatus($"Ativo • {GpuName} ({VramMb} MB VRAM)");
            return (true, StatusMessage);
        }
        catch (Exception ex)
        {
            StopEngine();
            string msg = $"Falha ao iniciar motor IA: {ex.Message}";
            SetStatus(msg);
            return (false, msg);
        }
    }

    public void StopEngine()
    {
        lock (_lifecycleLock)
        {
            _intentionalStop = true;
            _liveActive = false;
            _isReady = false;
            _stopStreamThread = true;
            if (!_disposed)
            {
                try { _txSignal.Set(); } catch (ObjectDisposedException) { }
            }

            try
            {
                if (_stream != null && _client?.Connected == true)
                {
                    lock (_ipcLock)
                    {
                        SendFrame(_stream, OpShutdown, ReadOnlySpan<byte>.Empty);
                    }
                }
            }
            catch { }

            try { _stream?.Dispose(); } catch { }
            try { _client?.Dispose(); } catch { }
            _stream = null;
            _client = null;

            try
            {
                if (_proc != null && !_proc.HasExited)
                {
                    if (!_proc.WaitForExit(1200))
                        _proc.Kill(entireProcessTree: true);
                }
            }
            catch { }
            _proc?.Dispose();
            _proc = null;

            VramMb = 0;
            _lastInferMs = 0;
            LoadedReferencePath = "";
            Reset();
        }
        SetStatus("Motor IA desligado (0 MB VRAM)");
    }

    public Task<(bool Ok, string Error)> SetReferenceAsync(
        string wavPath, int diffusionSteps, float cfgRate, float blockTimeSec, float maxPromptSec, float vadDb,
        bool autoF0 = true, float pitchShift = 0f)
    {
        return Task.Run(() =>
        {
            if (!IsRunning || _stream == null) return (false, "Motor IA não está ligado.");
            SetBlockTime(blockTimeSec);

            var req = JsonSerializer.SerializeToUtf8Bytes(new
            {
                path = wavPath,
                diffusion_steps = Math.Clamp(diffusionSteps, 2, 30),
                cfg_rate = Math.Clamp(cfgRate, 0f, 1f),
                block_time = Math.Clamp(blockTimeSec, 0.24f, 1.40f),
                max_prompt_s = Math.Clamp(maxPromptSec, 2f, 25f),
                vad_db = vadDb,
                auto_f0 = autoF0,
                pitch_shift = Math.Clamp(pitchShift, -12f, 12f)
            });

            lock (_ipcLock)
            {
                if (_stream == null) return (false, "Conexão encerrada.");
                SendFrame(_stream, OpSetReference, req);
                var (_, payload) = RecvFrame(_stream);
                using var doc = JsonDocument.Parse(payload);
                bool ok = doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
                if (!ok)
                {
                    string err = doc.RootElement.TryGetProperty("error", out var eEl) ? eEl.GetString() ?? "Erro" : "Erro";
                    return (false, err);
                }
                if (doc.RootElement.TryGetProperty("vram_mb", out var vEl)) VramMb = vEl.GetInt32();
                LoadedReferencePath = wavPath;
                Reset();
                SetStatus($"Pronto • {GpuName} ({VramMb} MB VRAM)");
                return (true, "");
            }
        });
    }

    public Task UpdateParamsAsync(int diffusionSteps, float cfgRate, float blockTimeSec, float vadDb,
        bool autoF0 = true, float pitchShift = 0f)
    {
        return Task.Run(() =>
        {
            if (!IsRunning || _stream == null) return;
            SetBlockTime(blockTimeSec);
            var req = JsonSerializer.SerializeToUtf8Bytes(new
            {
                diffusion_steps = Math.Clamp(diffusionSteps, 2, 30),
                cfg_rate = Math.Clamp(cfgRate, 0f, 1f),
                block_time = Math.Clamp(blockTimeSec, 0.24f, 1.40f),
                vad_db = vadDb,
                auto_f0 = autoF0,
                pitch_shift = Math.Clamp(pitchShift, -12f, 12f)
            });
            try
            {
                lock (_ipcLock)
                {
                    if (_stream == null) return;
                    SendFrame(_stream, OpUpdateParams, req);
                    RecvFrame(_stream);
                }
            }
            catch { }
        });
    }

    public Task<(bool Ok, double Seconds, string Error)> OfflineCloneAsync(
        string sourceWavPath, string refWavPath, string outWavPath,
        int diffusionSteps = 25, float cfgRate = 0.7f, float maxPromptSec = 10f)
    {
        return Task.Run(() =>
        {
            if (!IsRunning || _stream == null) return (false, 0.0, "Ligue o Motor IA primeiro.");
            var req = JsonSerializer.SerializeToUtf8Bytes(new
            {
                source_path = sourceWavPath,
                ref_path = refWavPath,
                out_path = outWavPath,
                diffusion_steps = Math.Clamp(diffusionSteps, 4, 50),
                cfg_rate = Math.Clamp(cfgRate, 0f, 1f),
                max_prompt_s = Math.Clamp(maxPromptSec, 2f, 15f)
            });

            try
            {
                lock (_ipcLock)
                {
                    if (_stream == null) return (false, 0.0, "Conexão encerrada.");
                    SendFrame(_stream, OpOfflineClone, req);
                    var (_, payload) = RecvFrame(_stream);
                    using var doc = JsonDocument.Parse(payload);
                    bool ok = doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
                    if (!ok)
                    {
                        string err = doc.RootElement.TryGetProperty("error", out var eEl) ? eEl.GetString() ?? "Erro" : "Erro";
                        return (false, 0.0, err);
                    }
                    double secs = doc.RootElement.TryGetProperty("seconds", out var sEl) ? sEl.GetDouble() : 0.0;
                    LoadedReferencePath = refWavPath;
                    return (true, secs, "");
                }
            }
            catch (Exception ex)
            {
                return (false, 0.0, ex.Message);
            }
        });
    }

    public void SetBlockTime(float blockTimeSec)
    {
        // Align to 20ms frames (960 samples @ 48kHz), supporting up to 1.40s for ultra-fluid 44kHz blocks
        int frames20ms = Math.Clamp((int)Math.Round(blockTimeSec / 0.02f), 12, 70);
        _blockSamples = frames20ms * 960;
    }

    // --- Real-time non-blocking IVoiceStage hot path (jitter-primed, zero chopping!) ---

    public void Process(Span<float> samples, int sampleRate)
    {
        if (!IsLiveActive || samples.Length == 0) return;

        // Soft-clamp incoming mic peaks so Mic 200% never clips the encoder
        for (int i = 0; i < samples.Length; i++)
        {
            float s = samples[i];
            if (MathF.Abs(s) > 0.75f)
                samples[i] = MathF.Sign(s) * (0.75f + 0.15f * MathF.Tanh((MathF.Abs(s) - 0.75f) * 4f));
        }

        _txRing.Write(samples);
        if (_txRing.Available >= _blockSamples)
            _txSignal.Set();

        // Wait until at least 1/2 block cushion is buffered before starting playback so consecutive
        // GPU chunks flow seamlessly without underrun gaps/chopping!
        if (!_rxPrimed)
        {
            if (_rxRing.Available >= Math.Max(samples.Length * 4, _blockSamples / 2))
                _rxPrimed = true;
            else
            {
                samples.Clear();
                return;
            }
        }

        if (_rxRing.Available >= samples.Length)
        {
            _rxRing.Read(samples);
            if (_rxFadeGain < 0.999f)
            {
                const float fadeStep = 1f / 720f; // smooth 15ms resume fade
                for (int i = 0; i < samples.Length; i++)
                {
                    _rxFadeGain = MathF.Min(1f, _rxFadeGain + fadeStep);
                    samples[i] *= _rxFadeGain;
                }
            }
            _lastRxSample = samples[^1];
        }
        else
        {
            // Brief jitter underrun: smoothly fade last sample to zero & re-prime cushion
            float s = _lastRxSample;
            for (int i = 0; i < samples.Length; i++)
            {
                s *= 0.97f;
                samples[i] = s;
            }
            _lastRxSample = MathF.Abs(s) < 1e-5f ? 0f : s;
            _rxFadeGain = 0f;
            _rxPrimed = false;
        }
    }

    public void Reset()
    {
        _txRing.Clear();
        _rxRing.Clear();
        _rxPrimed = false;
        _rxFadeGain = 0f;
        _lastRxSample = 0f;
    }

    private void StreamWorkerLoop()
    {
        float[] chunkBuf = new float[48000];
        byte[] txBytes = new byte[48000 * 4];

        while (!_stopStreamThread)
        {
            _txSignal.WaitOne(25);
            if (_stopStreamThread) break;
            if (!IsLiveActive || _stream == null) continue;

            int blockLen = _blockSamples;
            if (_txRing.Available < blockLen) continue;

            // Keep latency bounded without chopping active sentences: only trim if > 3 blocks behind
            if (_txRing.Available > blockLen * 3)
                _txRing.Skip(_txRing.Available - blockLen);

            if (chunkBuf.Length < blockLen)
            {
                chunkBuf = new float[blockLen];
                txBytes = new byte[blockLen * 4];
            }

            _txRing.Read(chunkBuf.AsSpan(0, blockLen));
            Buffer.BlockCopy(chunkBuf, 0, txBytes, 0, blockLen * 4);

            try
            {
                byte[] respPayload;
                lock (_ipcLock)
                {
                    if (_stream == null || !IsLiveActive) continue;
                    SendFrame(_stream, OpAudioChunk, txBytes.AsSpan(0, blockLen * 4));
                    var (op, payload) = RecvFrame(_stream);
                    if (op != OpAudioChunk || payload.Length < 4) continue;
                    respPayload = payload;
                }

                _lastInferMs = BitConverter.ToSingle(respPayload, 0);
                int outFloats = (respPayload.Length - 4) / 4;
                if (outFloats > 0)
                {
                    if (chunkBuf.Length < outFloats) chunkBuf = new float[outFloats];
                    Buffer.BlockCopy(respPayload, 4, chunkBuf, 0, outFloats * 4);
                    _rxRing.Write(chunkBuf.AsSpan(0, outFloats));
                }
            }
            catch
            {
                if (!_stopStreamThread)
                {
                    _isReady = false;
                    SetStatus("Conexão com Motor IA perdida.");
                }
                break;
            }
        }
    }

    private static void SendFrame(NetworkStream stream, byte opcode, ReadOnlySpan<byte> payload)
    {
        Span<byte> hdr = stackalloc byte[5];
        hdr[0] = opcode;
        BitConverter.TryWriteBytes(hdr[1..], payload.Length);
        stream.Write(hdr);
        if (payload.Length > 0)
            stream.Write(payload);
    }

    private static (byte Opcode, byte[] Payload) RecvFrame(NetworkStream stream)
    {
        byte[] hdr = ReadExact(stream, 5);
        byte op = hdr[0];
        int len = BitConverter.ToInt32(hdr, 1);
        if (len < 0 || len > 32 * 1024 * 1024)
            throw new InvalidDataException($"Tamanho de frame inválido: {len}");
        byte[] payload = len > 0 ? ReadExact(stream, len) : [];
        return (op, payload);
    }

    private static byte[] ReadExact(NetworkStream stream, int count)
    {
        byte[] buf = new byte[count];
        int read = 0;
        while (read < count)
        {
            int n = stream.Read(buf, read, count - read);
            if (n <= 0) throw new EndOfStreamException();
            read += n;
        }
        return buf;
    }

    private void SetStatus(string msg)
    {
        StatusMessage = msg;
        StatusChanged?.Invoke(msg);
    }

    public void Dispose()
    {
        if (_disposed) return;
        StopEngine();
        _disposed = true;
        try { _txSignal.Dispose(); } catch { }
    }
}
