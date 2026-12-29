using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace VoxDeck;

/// <summary>Real-time dual-bus WASAPI audio engine (Mic -> DSP -> Mixer (+ Soundboard) -> Virtual Cable + Monitor).</summary>
public sealed class AudioEngine : IDisposable
{
    public const int BusRate = DspEngine.SampleRate;
    private static readonly WaveFormat BusStereoFormat = WaveFormat.CreateIeeeFloatWaveFormat(BusRate, 2);

    private sealed class PlayingSound
    {
        public required string SoundId;
        public required float[] StereoSamples;
        public int Position;
        public float Volume;
    }

    public DspEngine Dsp { get; } = new();

    // Thread-safe runtime controls
    public volatile float MicVolume = 1.0f;
    public volatile float SoundboardCableVolume = 0.85f;
    public volatile float SoundboardMonitorVolume = 0.65f;
    public volatile float MonitorMicVolume = 0.85f;
    public volatile bool HearMyself;
    public volatile bool MicMuted;
    public volatile bool OverlapSounds = true;

    public float InputLevel => Dsp.InputPeakLevel;
    public float OutputLevel => _outputPeak;
    public bool GateOpen => Dsp.GateOpen;
    public bool IsRunning { get; private set; }
    public string StatusText { get; private set; } = "Parado";

    public event Action<string>? StatusChanged;

    private readonly FloatRingBuffer _micRing = new(16384, maxFill: 2600, targetFill: 960);
    private readonly FloatRingBuffer _monitorRing = new(32768, maxFill: 5200, targetFill: 1920);
    private readonly List<PlayingSound> _activeVoices = [];
    private readonly object _voicesLock = new();
    private readonly object _lifecycleLock = new();
    private readonly object _recLock = new();
    private List<float>? _recBuffer;
    private volatile bool _isRecordingClip;

    public bool IsRecordingClip => _isRecordingClip;

    private WasapiCapture? _capture;
    private WasapiOut? _cableOut;
    private WasapiOut? _monitorOut;
    private float _resamplePhase;
    private float _lastMonoSample;
    private float[] _captureScratch = new float[8192];
    private float[] _micFrameScratch = new float[4096];
    private volatile float _outputPeak;

    public static List<AudioDeviceInfo> ListInputDevices()
    {
        var list = new List<AudioDeviceInfo>();
        using var enumerator = new MMDeviceEnumerator();
        string? defaultId = null;
        try { defaultId = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia)?.ID; } catch { }

        foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            using (dev)
            {
                bool isVb = dev.FriendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase)
                         || dev.FriendlyName.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase);
                list.Add(new AudioDeviceInfo(dev.ID, dev.FriendlyName, dev.ID == defaultId, isVb));
            }
        }
        return list;
    }

    public static List<AudioDeviceInfo> ListOutputDevices()
    {
        var list = new List<AudioDeviceInfo>();
        using var enumerator = new MMDeviceEnumerator();
        string? defaultId = null;
        try { defaultId = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)?.ID; } catch { }

        foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (dev)
            {
                bool isVb = dev.FriendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase)
                         || dev.FriendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase);
                list.Add(new AudioDeviceInfo(dev.ID, dev.FriendlyName, dev.ID == defaultId, isVb));
            }
        }
        return list;
    }

    public static AudioDeviceInfo? PickDefaultVirtualCable(IReadOnlyList<AudioDeviceInfo> outputs) =>
        outputs.FirstOrDefault(d => d.Name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase))
        ?? outputs.FirstOrDefault(d => d.IsVirtualCable && !d.Name.Contains("16 Ch", StringComparison.OrdinalIgnoreCase))
        ?? outputs.FirstOrDefault(d => d.IsVirtualCable);

    public static AudioDeviceInfo? PickDefaultMonitor(IReadOnlyList<AudioDeviceInfo> outputs) =>
        outputs.FirstOrDefault(d => d.IsDefault && !d.IsVirtualCable)
        ?? outputs.FirstOrDefault(d => !d.IsVirtualCable);

    public static AudioDeviceInfo? PickDefaultMic(IReadOnlyList<AudioDeviceInfo> inputs) =>
        inputs.FirstOrDefault(d => d.IsDefault && !d.IsVirtualCable)
        ?? inputs.FirstOrDefault(d => !d.IsVirtualCable)
        ?? inputs.FirstOrDefault();

    public void Start(string? inputDeviceId, string? virtualOutputDeviceId, string? monitorOutputDeviceId)
    {
        lock (_lifecycleLock)
        {
            StopInternal();
            _micRing.Clear();
            _monitorRing.Clear();
            _resamplePhase = 0f;
            _lastMonoSample = 0f;
            Dsp.Reset();

            using var enumerator = new MMDeviceEnumerator();
            MMDevice? micDev = TryGetDevice(enumerator, inputDeviceId);
            MMDevice? cableDev = TryGetDevice(enumerator, virtualOutputDeviceId);
            MMDevice? monDev = TryGetDevice(enumerator, monitorOutputDeviceId);

            if (cableDev != null && monDev != null && cableDev.ID == monDev.ID)
            {
                monDev.Dispose();
                monDev = null;
            }

            if (cableDev == null && monDev == null)
            {
                micDev?.Dispose();
                SetStatus("Selecione pelo menos um dispositivo de saída");
                return;
            }

            try
            {
                if (micDev != null)
                {
                    _capture = new WasapiCapture(micDev, useEventSync: true, audioBufferMillisecondsLength: 20);
                    _capture.DataAvailable += OnMicDataAvailable;
                    _capture.RecordingStopped += (_, e) =>
                    {
                        if (e.Exception != null) SetStatus($"Erro no mic: {e.Exception.Message}");
                    };
                }

                if (cableDev != null)
                {
                    // Virtual cable drives the master clock; monitor consumes secondary ring buffer
                    var masterProvider = new MasterBusProvider(this, isMonitorOnly: false);
                    _cableOut = CreateOutput(cableDev, masterProvider);

                    if (monDev != null)
                    {
                        var monProvider = new MonitorBusProvider(this);
                        _monitorOut = CreateOutput(monDev, monProvider);
                    }
                }
                else if (monDev != null)
                {
                    // Fallback: monitor-only mode (lets user test Voice FX + Soundboard without VB-Cable)
                    var masterProvider = new MasterBusProvider(this, isMonitorOnly: true);
                    _monitorOut = CreateOutput(monDev, masterProvider);
                }

                _capture?.StartRecording();
                _cableOut?.Play();
                _monitorOut?.Play();

                IsRunning = true;
                SetStatus(cableDev != null
                    ? "Ativo • Enviando para Cabo Virtual"
                    : "Ativo • Modo Fone (selecione VB-Cable p/ Discord)");
            }
            catch (Exception ex)
            {
                StopInternal();
                SetStatus($"Erro ao iniciar áudio: {ex.Message}");
            }
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            StopInternal();
            SetStatus("Parado");
        }
    }

    public void TriggerSound(string soundId, float[] stereo48kSamples, float volume)
    {
        if (stereo48kSamples.Length < 2) return;
        lock (_voicesLock)
        {
            if (!OverlapSounds) _activeVoices.Clear();
            if (_activeVoices.Count >= 16) _activeVoices.RemoveAt(0);
            _activeVoices.Add(new PlayingSound
            {
                SoundId = soundId,
                StereoSamples = stereo48kSamples,
                Position = 0,
                Volume = Math.Clamp(volume, 0f, 2f)
            });
        }
    }

    public void StopAllSounds()
    {
        lock (_voicesLock) _activeVoices.Clear();
    }

    public void StartRecordingClip()
    {
        lock (_recLock)
        {
            _recBuffer = new List<float>(BusRate * 15);
            _isRecordingClip = true;
        }
    }

    public (bool Ok, double Seconds) StopRecordingClipToWav(string outWavPath)
    {
        float[] samples;
        lock (_recLock)
        {
            _isRecordingClip = false;
            samples = _recBuffer?.ToArray() ?? [];
            _recBuffer = null;
        }
        if (samples.Length < BusRate / 3) return (false, 0);

        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outWavPath)!);
        using var writer = new WaveFileWriter(outWavPath, WaveFormat.CreateIeeeFloatWaveFormat(BusRate, 1));
        writer.WriteSamples(samples, 0, samples.Length);
        return (true, samples.Length / (double)BusRate);
    }

    public HashSet<string> GetPlayingSoundIds()
    {
        var set = new HashSet<string>();
        lock (_voicesLock)
        {
            foreach (var v in _activeVoices) set.Add(v.SoundId);
        }
        return set;
    }

    private static MMDevice? TryGetDevice(MMDeviceEnumerator enumerator, string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try
        {
            var dev = enumerator.GetDevice(id);
            if (dev.State == DeviceState.Active) return dev;
            dev.Dispose();
            return null;
        }
        catch { return null; }
    }

    private static WasapiOut CreateOutput(MMDevice device, ISampleProvider stereo48k)
    {
        int devRate = device.AudioClient.MixFormat.SampleRate;
        ISampleProvider source = devRate == BusRate
            ? stereo48k
            : new WdlResamplingSampleProvider(stereo48k, devRate);

        var output = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 25);
        output.Init(source);
        return output;
    }

    private void OnMicDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || _capture == null) return;
        WaveFormat fmt = _capture.WaveFormat;
        int channels = Math.Max(1, fmt.Channels);
        int bytesPerSample = fmt.BitsPerSample / 8;
        int frameBytes = bytesPerSample * channels;
        if (frameBytes <= 0) return;

        int frames = e.BytesRecorded / frameBytes;
        if (frames <= 0) return;

        if (_captureScratch.Length < frames)
            _captureScratch = new float[frames];

        // Decode incoming WASAPI format to mono float
        for (int f = 0; f < frames; f++)
        {
            float sum = 0f;
            int frameOff = f * frameBytes;
            for (int c = 0; c < channels; c++)
            {
                int off = frameOff + c * bytesPerSample;
                float sample = fmt.Encoding switch
                {
                    WaveFormatEncoding.IeeeFloat when bytesPerSample == 4 =>
                        BitConverter.ToSingle(e.Buffer, off),
                    WaveFormatEncoding.Pcm when bytesPerSample == 2 =>
                        BitConverter.ToInt16(e.Buffer, off) / 32768f,
                    WaveFormatEncoding.Pcm when bytesPerSample == 3 =>
                        ((sbyte)e.Buffer[off + 2] << 16 | e.Buffer[off + 1] << 8 | e.Buffer[off]) / 8388608f,
                    WaveFormatEncoding.Pcm when bytesPerSample == 4 =>
                        BitConverter.ToInt32(e.Buffer, off) / 2147483648f,
                    _ => 0f
                };
                sum += sample;
            }
            _captureScratch[f] = sum / channels;
        }

        if (fmt.SampleRate == BusRate)
        {
            _micRing.Write(_captureScratch.AsSpan(0, frames));
            return;
        }

        // Fast stateful linear resampler (captureRate -> 48000 Hz)
        float ratio = (float)fmt.SampleRate / BusRate;
        float pos = _resamplePhase;
        while (pos < frames)
        {
            int idx = (int)MathF.Floor(pos);
            float frac = pos - idx;
            float s0 = idx < 0 ? _lastMonoSample : _captureScratch[idx];
            float s1 = idx + 1 < frames ? _captureScratch[idx + 1] : _captureScratch[frames - 1];
            _micRing.WriteSingle(s0 + (s1 - s0) * frac);
            pos += ratio;
        }
        _resamplePhase = pos - frames;
        _lastMonoSample = _captureScratch[frames - 1];
    }

    private int PullMasterStereo(float[] dest, int offset, int count, bool monitorOnly)
    {
        int frames = count / 2;
        if (frames <= 0) return 0;

        if (_micFrameScratch.Length < frames)
            _micFrameScratch = new float[frames];
        Span<float> micSpan = _micFrameScratch.AsSpan(0, frames);

        // 1. Pull mic audio & optionally record clean clip before DSP
        if (MicMuted || _capture == null)
        {
            micSpan.Clear();
            Dsp.Process(micSpan, 0f);
        }
        else
        {
            _micRing.Read(micSpan);
            if (_isRecordingClip)
            {
                lock (_recLock)
                {
                    if (_recBuffer != null && _recBuffer.Count < BusRate * 45)
                    {
                        float g = MicVolume;
                        for (int i = 0; i < micSpan.Length; i++)
                            _recBuffer.Add(Math.Clamp(micSpan[i] * g, -0.98f, 0.98f));
                    }
                }
            }
            Dsp.Process(micSpan, MicVolume);
        }

        // 2. Mix active soundboard voices + route to Virtual Cable & Monitor
        float sbCableGain = SoundboardCableVolume;
        float sbMonGain = SoundboardMonitorVolume;
        float monMicGain = HearMyself ? MonitorMicVolume : 0f;
        bool hasSecondaryMonitor = !monitorOnly && _monitorOut != null;
        float peak = 0f;

        lock (_voicesLock)
        {
            for (int f = 0; f < frames; f++)
            {
                float sbL = 0f, sbR = 0f;
                for (int v = _activeVoices.Count - 1; v >= 0; v--)
                {
                    var voice = _activeVoices[v];
                    int p = voice.Position;
                    if (p + 1 < voice.StereoSamples.Length)
                    {
                        sbL += voice.StereoSamples[p] * voice.Volume;
                        sbR += voice.StereoSamples[p + 1] * voice.Volume;
                        voice.Position = p + 2;
                    }
                    else
                    {
                        _activeVoices.RemoveAt(v);
                    }
                }

                float mic = micSpan[f];
                float cableL = SoftLimit(mic + sbL * sbCableGain);
                float cableR = SoftLimit(mic + sbR * sbCableGain);
                float monL = SoftLimit(mic * monMicGain + sbL * sbMonGain);
                float monR = SoftLimit(mic * monMicGain + sbR * sbMonGain);

                if (monitorOnly)
                {
                    dest[offset + f * 2] = monL;
                    dest[offset + f * 2 + 1] = monR;
                }
                else
                {
                    dest[offset + f * 2] = cableL;
                    dest[offset + f * 2 + 1] = cableR;
                    if (hasSecondaryMonitor)
                    {
                        _monitorRing.WriteSingle(monL);
                        _monitorRing.WriteSingle(monR);
                    }
                }

                float mag = MathF.Max(MathF.Abs(cableL), MathF.Abs(cableR));
                if (mag > peak) peak = mag;
            }
        }

        _outputPeak = MathF.Min(1f, peak);
        return frames * 2;
    }

    private static float SoftLimit(float x)
    {
        if (!float.IsFinite(x)) return 0f;
        if (x > 0.92f) return 0.92f + MathF.Tanh((x - 0.92f) * 4f) * 0.06f;
        if (x < -0.92f) return -0.92f + MathF.Tanh((x + 0.92f) * 4f) * 0.06f;
        return x;
    }

    private void StopInternal()
    {
        IsRunning = false;
        try { _capture?.StopRecording(); } catch { }
        try { _cableOut?.Stop(); } catch { }
        try { _monitorOut?.Stop(); } catch { }
        _capture?.Dispose(); _capture = null;
        _cableOut?.Dispose(); _cableOut = null;
        _monitorOut?.Dispose(); _monitorOut = null;
        _outputPeak = 0f;
    }

    private void SetStatus(string status)
    {
        StatusText = status;
        StatusChanged?.Invoke(status);
    }

    public void Dispose() => Stop();

    private sealed class MasterBusProvider(AudioEngine owner, bool isMonitorOnly) : ISampleProvider
    {
        public WaveFormat WaveFormat => BusStereoFormat;
        public int Read(float[] buffer, int offset, int count) =>
            owner.PullMasterStereo(buffer, offset, count, isMonitorOnly);
    }

    private sealed class MonitorBusProvider(AudioEngine owner) : ISampleProvider
    {
        public WaveFormat WaveFormat => BusStereoFormat;
        public int Read(float[] buffer, int offset, int count)
        {
            owner._monitorRing.Read(buffer.AsSpan(offset, count));
            return count;
        }
    }
}

/// <summary>Single-producer/single-consumer ring buffer with automatic clock-drift cap.</summary>
internal sealed class FloatRingBuffer
{
    private readonly float[] _buf;
    private readonly int _mask;
    private readonly int _maxFill;
    private readonly int _targetFill;
    private int _writePos;
    private int _readPos;

    public FloatRingBuffer(int powerOfTwoCapacity, int maxFill, int targetFill)
    {
        _buf = new float[powerOfTwoCapacity];
        _mask = powerOfTwoCapacity - 1;
        _maxFill = maxFill;
        _targetFill = targetFill;
    }

    public int Available => Volatile.Read(ref _writePos) - Volatile.Read(ref _readPos);

    public void Clear()
    {
        Volatile.Write(ref _readPos, 0);
        Volatile.Write(ref _writePos, 0);
    }

    public void Skip(int count)
    {
        int w = Volatile.Read(ref _writePos);
        int r = Volatile.Read(ref _readPos);
        int toSkip = Math.Clamp(count, 0, Math.Max(0, w - r));
        Volatile.Write(ref _readPos, r + toSkip);
    }

    public void WriteSingle(float sample)
    {
        int w = Volatile.Read(ref _writePos);
        int r = Volatile.Read(ref _readPos);
        if (w - r >= _buf.Length - 2) return; // full
        _buf[w & _mask] = sample;
        Volatile.Write(ref _writePos, w + 1);
    }

    public void Write(ReadOnlySpan<float> src)
    {
        int w = Volatile.Read(ref _writePos);
        int r = Volatile.Read(ref _readPos);
        int free = _buf.Length - 2 - (w - r);
        int toWrite = Math.Min(src.Length, Math.Max(0, free));
        for (int i = 0; i < toWrite; i++)
            _buf[(w + i) & _mask] = src[i];
        Volatile.Write(ref _writePos, w + toWrite);
    }

    public void Read(Span<float> dest)
    {
        int w = Volatile.Read(ref _writePos);
        int r = Volatile.Read(ref _readPos);
        int avail = w - r;

        // Prevent clock drift latency buildup across independent audio hardware clocks
        if (avail > _maxFill + dest.Length)
        {
            int skip = avail - _targetFill - dest.Length;
            // Align skip to even sample count (stereo safety)
            skip &= ~1;
            if (skip > 0)
            {
                r += skip;
                avail -= skip;
            }
        }

        int toRead = Math.Min(dest.Length, Math.Max(0, avail));
        for (int i = 0; i < toRead; i++)
            dest[i] = _buf[(r + i) & _mask];
        if (toRead < dest.Length)
            dest.Slice(toRead).Clear();

        Volatile.Write(ref _readPos, r + toRead);
    }
}
