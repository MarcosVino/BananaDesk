namespace VoxDeck;

/// <summary>Extension point for real-time voice stages (DSP or Phase 2 ONNX/RVC AI models).</summary>
public interface IVoiceStage
{
    void Process(Span<float> samples, int sampleRate);
    void Reset();
}

/// <summary>Zero-allocation 48kHz real-time voice DSP chain.</summary>
public sealed class DspEngine
{
    public const int SampleRate = 48000;

    private readonly BiquadFilter _inputHpf = new();
    private readonly NoiseGate _gate = new();
    private readonly DelayLinePitchShifter _pitchMain = new(1536);
    private readonly DelayLinePitchShifter _pitchSub = new(2048);
    private readonly RobotStage _robot = new();
    private readonly RadioStage _radio = new();
    private readonly FreeverbStage _reverb = new();
    private readonly EchoStage _echo = new();
    private readonly MemeDistortionStage _distortion = new();
    private readonly AlienChorusStage _alien = new();
    private readonly BitcrusherStage _bitcrush = new();
    private readonly BrickwallLimiter _limiter = new(0.94f);

    private VoiceEffectParams _params = new();
    private readonly object _paramLock = new();
    private float[] _subBuffer = new float[4096];

    public volatile bool VoiceChangerEnabled = true;
    public volatile bool NoiseGateEnabled = true;
    public float NoiseGateThresholdDb
    {
        get => _gate.ThresholdDb;
        set => _gate.ThresholdDb = Math.Clamp(value, -65f, -5f);
    }

    public bool GateOpen => _gate.IsOpen;
    public float InputPeakLevel { get; private set; }
    public float OutputPeakLevel { get; private set; }

    /// <summary>Optional external AI stage (Phase 2 ONNX/RVC voice conversion).</summary>
    public IVoiceStage? ExternalAiStage { get; set; }

    public DspEngine()
    {
        _inputHpf.SetHighPass(80f, 0.707f, SampleRate);
    }

    public void UpdateParams(VoiceEffectParams next)
    {
        lock (_paramLock)
        {
            _params = next.Clone();
        }
    }

    public void Reset()
    {
        _inputHpf.Reset();
        _gate.Reset();
        _pitchMain.Reset();
        _pitchSub.Reset();
        _robot.Reset();
        _radio.Reset();
        _reverb.Reset();
        _echo.Reset();
        _distortion.Reset();
        _alien.Reset();
        _bitcrush.Reset();
        _limiter.Reset();
        ExternalAiStage?.Reset();
    }

    public void Process(Span<float> buffer, float inputGain)
    {
        if (buffer.Length == 0) return;

        // 1. Input gain + rumble high-pass + raw peak metering
        float inPeak = 0f;
        for (int i = 0; i < buffer.Length; i++)
        {
            float s = Sanitize(buffer[i]) * inputGain;
            s = _inputHpf.ProcessSample(s);
            buffer[i] = s;
            float a = MathF.Abs(s);
            if (a > inPeak) inPeak = a;
        }
        InputPeakLevel = MathF.Min(1f, inPeak);

        // 2. Noise gate (bypassed when Live AI Voice is active so Whisper receives natural breaths & soft consonants without chopping!)
        bool aiActive = VoiceChangerEnabled && ExternalAiStage is AiVoiceStage { IsLiveActive: true };
        if (NoiseGateEnabled && !aiActive)
            _gate.Process(buffer, SampleRate);
        else
            _gate.ForceOpen();

        // 3. Voice effects chain
        VoiceEffectParams p;
        lock (_paramLock) p = _params;

        if (VoiceChangerEnabled)
        {
            ExternalAiStage?.Process(buffer, SampleRate);

            if (!p.IsBypassed)
            {
                // Optional sub-octave demon layer
                if (p.SubOctaveMix > 0.01f)
                {
                    if (_subBuffer.Length < buffer.Length)
                        _subBuffer = new float[buffer.Length];
                    Span<float> sub = _subBuffer.AsSpan(0, buffer.Length);
                    buffer.CopyTo(sub);
                    _pitchSub.Process(sub, -12f);

                    if (MathF.Abs(p.PitchSemitones) >= 0.05f)
                        _pitchMain.Process(buffer, p.PitchSemitones);

                    float mix = Math.Clamp(p.SubOctaveMix, 0f, 1f);
                    for (int i = 0; i < buffer.Length; i++)
                        buffer[i] = buffer[i] * (1f - mix * 0.35f) + sub[i] * mix;
                }
                else if (MathF.Abs(p.PitchSemitones) >= 0.05f)
                {
                    _pitchMain.Process(buffer, p.PitchSemitones);
                }

                if (p.RobotMix > 0.01f)
                    _robot.Process(buffer, p.RobotFreqHz, p.RobotMix, SampleRate);

                if (p.AlienMix > 0.01f)
                    _alien.Process(buffer, p.AlienRateHz, p.AlienMix, SampleRate);

                if (p.BitcrushMix > 0.01f)
                    _bitcrush.Process(buffer, p.BitcrushBits, p.BitcrushDownsample, p.BitcrushMix);

                if (p.RadioMix > 0.01f)
                    _radio.Process(buffer, p.RadioMix, p.RadioNoise, SampleRate);

                if (p.BassBoostDb > 0.1f || p.DistortionDrive > 0.01f)
                    _distortion.Process(buffer, p.BassBoostDb, p.DistortionDrive, SampleRate);

                if (p.EchoMix > 0.01f)
                    _echo.Process(buffer, p.EchoMs, p.EchoFeedback, p.EchoMix, SampleRate);

                if (p.ReverbMix > 0.01f)
                    _reverb.Process(buffer, p.ReverbRoomSize, p.ReverbMix);
            }
        }

        // 4. Always sanitize + brickwall safety limiter
        float outPeak = 0f;
        for (int i = 0; i < buffer.Length; i++)
        {
            float s = _limiter.ProcessSample(Sanitize(buffer[i]));
            buffer[i] = s;
            float a = MathF.Abs(s);
            if (a > outPeak) outPeak = a;
        }
        OutputPeakLevel = MathF.Min(1f, outPeak);
    }

    public static float Sanitize(float x) => float.IsFinite(x) ? Math.Clamp(x, -16f, 16f) : 0f;
}

internal sealed class BiquadFilter
{
    private float _b0 = 1f, _b1, _b2, _a1, _a2;
    private float _z1, _z2;

    public void Reset() { _z1 = 0f; _z2 = 0f; }

    public void SetHighPass(float freqHz, float q, int sr)
    {
        float f = Math.Clamp(freqHz, 20f, sr * 0.45f);
        float w0 = 2f * MathF.PI * f / sr;
        float cos = MathF.Cos(w0);
        float alpha = MathF.Sin(w0) / (2f * Math.Max(0.1f, q));
        float a0 = 1f + alpha;
        _b0 = ((1f + cos) * 0.5f) / a0;
        _b1 = -(1f + cos) / a0;
        _b2 = ((1f + cos) * 0.5f) / a0;
        _a1 = (-2f * cos) / a0;
        _a2 = (1f - alpha) / a0;
    }

    public void SetLowPass(float freqHz, float q, int sr)
    {
        float f = Math.Clamp(freqHz, 20f, sr * 0.45f);
        float w0 = 2f * MathF.PI * f / sr;
        float cos = MathF.Cos(w0);
        float alpha = MathF.Sin(w0) / (2f * Math.Max(0.1f, q));
        float a0 = 1f + alpha;
        _b0 = ((1f - cos) * 0.5f) / a0;
        _b1 = (1f - cos) / a0;
        _b2 = ((1f - cos) * 0.5f) / a0;
        _a1 = (-2f * cos) / a0;
        _a2 = (1f - alpha) / a0;
    }

    public void SetPeaking(float freqHz, float q, float gainDb, int sr)
    {
        float f = Math.Clamp(freqHz, 20f, sr * 0.45f);
        float a = MathF.Pow(10f, gainDb / 40f);
        float w0 = 2f * MathF.PI * f / sr;
        float cos = MathF.Cos(w0);
        float alpha = MathF.Sin(w0) / (2f * Math.Max(0.1f, q));
        float a0 = 1f + alpha / a;
        _b0 = (1f + alpha * a) / a0;
        _b1 = (-2f * cos) / a0;
        _b2 = (1f - alpha * a) / a0;
        _a1 = (-2f * cos) / a0;
        _a2 = (1f - alpha / a) / a0;
    }

    public void SetLowShelf(float freqHz, float gainDb, int sr)
    {
        float f = Math.Clamp(freqHz, 20f, sr * 0.45f);
        float a = MathF.Pow(10f, gainDb / 40f);
        float w0 = 2f * MathF.PI * f / sr;
        float cos = MathF.Cos(w0);
        float alpha = MathF.Sin(w0) / 2f * MathF.Sqrt(2f);
        float twoSqrtAAlpha = 2f * MathF.Sqrt(a) * alpha;
        float a0 = (a + 1f) + (a - 1f) * cos + twoSqrtAAlpha;
        _b0 = (a * ((a + 1f) - (a - 1f) * cos + twoSqrtAAlpha)) / a0;
        _b1 = (2f * a * ((a - 1f) - (a + 1f) * cos)) / a0;
        _b2 = (a * ((a + 1f) - (a - 1f) * cos - twoSqrtAAlpha)) / a0;
        _a1 = (-2f * ((a - 1f) + (a + 1f) * cos)) / a0;
        _a2 = ((a + 1f) + (a - 1f) * cos - twoSqrtAAlpha) / a0;
    }

    public float ProcessSample(float x)
    {
        // Direct Form II Transposed
        float y = _b0 * x + _z1;
        _z1 = _b1 * x - _a1 * y + _z2;
        _z2 = _b2 * x - _a2 * y;
        return y;
    }
}

internal sealed class NoiseGate
{
    public float ThresholdDb { get; set; } = -48f;
    public bool IsOpen { get; private set; }

    private float _env;
    private float _gain = 1f;
    private int _holdSamples;

    public void Reset() { _env = 0f; _gain = 0f; _holdSamples = 0; IsOpen = false; }
    public void ForceOpen() { _gain = 1f; IsOpen = true; }

    public void Process(Span<float> samples, int sr)
    {
        float openThresh = MathF.Pow(10f, ThresholdDb / 20f);
        float closeThresh = openThresh * 0.72f; // hysteresis avoids chatter
        float attackCoeff = 1f - MathF.Exp(-1f / (0.003f * sr));
        float releaseCoeff = 1f - MathF.Exp(-1f / (0.12f * sr));
        float envCoeff = 1f - MathF.Exp(-1f / (0.008f * sr));
        int holdMax = (int)(0.095f * sr);

        for (int i = 0; i < samples.Length; i++)
        {
            float abs = MathF.Abs(samples[i]);
            _env += (abs - _env) * envCoeff;

            if (_env >= openThresh)
            {
                IsOpen = true;
                _holdSamples = holdMax;
            }
            else if (_env < closeThresh)
            {
                if (_holdSamples > 0) _holdSamples--;
                else IsOpen = false;
            }

            float target = IsOpen ? 1f : 0f;
            float coeff = target > _gain ? attackCoeff : releaseCoeff;
            _gain += (target - _gain) * coeff;
            samples[i] *= _gain;
        }
    }
}

/// <summary>Dual-tap circular delay pitch shifter with constant-sum Hann crossfade.</summary>
internal sealed class DelayLinePitchShifter
{
    private const int BufSize = 8192;
    private const int BufMask = BufSize - 1;
    private readonly float[] _buf = new float[BufSize];
    private readonly float _window;
    private int _writePos;
    private float _phase;

    public DelayLinePitchShifter(int windowSamples)
    {
        _window = windowSamples;
    }

    public void Reset()
    {
        Array.Clear(_buf);
        _writePos = 0;
        _phase = 0f;
    }

    public void Process(Span<float> samples, float semitones)
    {
        float ratio = MathF.Pow(2f, Math.Clamp(semitones, -14f, 14f) / 12f);
        float phaseStep = (1f - ratio) / _window;

        for (int i = 0; i < samples.Length; i++)
        {
            _buf[_writePos] = samples[i];

            float p1 = _phase;
            float p2 = p1 + 0.5f;
            if (p2 >= 1f) p2 -= 1f;

            // Hann weights: w(p1) + w(p2) == 1.0 identically (zero tremolo)
            float w1 = 0.5f * (1f - MathF.Cos(2f * MathF.PI * p1));
            float w2 = 1f - w1;

            float d1 = 2f + p1 * _window;
            float d2 = 2f + p2 * _window;

            float s1 = ReadFrac(d1);
            float s2 = ReadFrac(d2);

            samples[i] = s1 * w1 + s2 * w2;

            _writePos = (_writePos + 1) & BufMask;
            _phase += phaseStep;
            if (_phase >= 1f) _phase -= 1f;
            else if (_phase < 0f) _phase += 1f;
        }
    }

    private float ReadFrac(float delay)
    {
        float pos = _writePos - delay;
        while (pos < 0f) pos += BufSize;
        int i0 = (int)pos & BufMask;
        int i1 = (i0 + 1) & BufMask;
        float frac = pos - MathF.Floor(pos);
        return _buf[i0] + (_buf[i1] - _buf[i0]) * frac;
    }
}

internal sealed class RobotStage
{
    private readonly float[] _comb = new float[2048];
    private int _combPos;
    private float _carrierPhase;

    public void Reset() { Array.Clear(_comb); _combPos = 0; _carrierPhase = 0f; }

    public void Process(Span<float> samples, float freqHz, float mix, int sr)
    {
        float f = Math.Clamp(freqHz, 30f, 220f);
        float step = 2f * MathF.PI * f / sr;
        int combDelay = Math.Clamp((int)(sr / (f * 1.5f)), 120, _comb.Length - 2);
        float m = Math.Clamp(mix, 0f, 1f);

        for (int i = 0; i < samples.Length; i++)
        {
            float dry = samples[i];
            float carrier = MathF.Sin(_carrierPhase);
            _carrierPhase += step;
            if (_carrierPhase >= 2f * MathF.PI) _carrierPhase -= 2f * MathF.PI;

            // Blend ring-mod with short metallic comb resonator for recognizable robotic timbre
            float ring = dry * (0.35f + 0.65f * carrier);
            int readIdx = (_combPos - combDelay + _comb.Length) % _comb.Length;
            float combOut = _comb[readIdx];
            float wet = ring + combOut * 0.52f;
            _comb[_combPos] = Math.Clamp(dry * 0.5f + combOut * 0.62f, -2f, 2f);
            _combPos = (_combPos + 1) % _comb.Length;

            samples[i] = dry * (1f - m) + wet * m;
        }
    }
}

internal sealed class RadioStage
{
    private readonly BiquadFilter _hp1 = new(), _hp2 = new(), _lp1 = new(), _lp2 = new(), _mid = new();
    private bool _init;
    private uint _rng = 0x9E3779B9u;
    private float _env;

    public void Reset() { _hp1.Reset(); _hp2.Reset(); _lp1.Reset(); _lp2.Reset(); _mid.Reset(); _env = 0f; }

    public void Process(Span<float> samples, float mix, float noiseLevel, int sr)
    {
        if (!_init)
        {
            _hp1.SetHighPass(460f, 0.707f, sr);
            _hp2.SetHighPass(460f, 0.707f, sr);
            _lp1.SetLowPass(2550f, 0.707f, sr);
            _lp2.SetLowPass(2550f, 0.707f, sr);
            _mid.SetPeaking(1450f, 1.1f, 6.5f, sr);
            _init = true;
        }

        float m = Math.Clamp(mix, 0f, 1f);
        float nl = Math.Clamp(noiseLevel, 0f, 0.2f);

        for (int i = 0; i < samples.Length; i++)
        {
            float dry = samples[i];
            _env = _env * 0.995f + MathF.Abs(dry) * 0.005f;

            float x = _hp2.ProcessSample(_hp1.ProcessSample(dry));
            x = _lp2.ProcessSample(_lp1.ProcessSample(x));
            x = _mid.ProcessSample(x);
            x = MathF.Tanh(x * 2.8f) * 0.75f;

            if (nl > 0.0005f && _env > 0.006f)
            {
                // xorshift32 white noise gated by speech activity
                _rng ^= _rng << 13;
                _rng ^= _rng >> 17;
                _rng ^= _rng << 5;
                float n = ((_rng & 0xFFFF) / 32768f) - 1f;
                x += n * nl;
            }

            samples[i] = dry * (1f - m) + x * m;
        }
    }
}

/// <summary>Jezar's Freeverb (8 parallel damped combs + 4 series allpass diffusers), tuned for 48kHz.</summary>
internal sealed class FreeverbStage
{
    private static readonly int[] CombLens = [1215, 1293, 1388, 1476, 1549, 1623, 1694, 1762];
    private static readonly int[] AllpassLens = [605, 480, 371, 245];

    private readonly float[][] _combBufs;
    private readonly int[] _combIdx = new int[8];
    private readonly float[] _combStore = new float[8];
    private readonly float[][] _apBufs;
    private readonly int[] _apIdx = new int[4];

    public FreeverbStage()
    {
        _combBufs = new float[CombLens.Length][];
        for (int i = 0; i < CombLens.Length; i++) _combBufs[i] = new float[CombLens[i]];
        _apBufs = new float[AllpassLens.Length][];
        for (int i = 0; i < AllpassLens.Length; i++) _apBufs[i] = new float[AllpassLens[i]];
    }

    public void Reset()
    {
        foreach (var b in _combBufs) Array.Clear(b);
        foreach (var b in _apBufs) Array.Clear(b);
        Array.Clear(_combIdx);
        Array.Clear(_combStore);
        Array.Clear(_apIdx);
    }

    public void Process(Span<float> samples, float roomSize, float mix)
    {
        float fb = Math.Clamp(0.28f + roomSize * 0.68f, 0.28f, 0.94f);
        const float damp1 = 0.25f;
        const float damp2 = 1f - damp1;
        float wet = Math.Clamp(mix, 0f, 1f);
        float dryGain = 1f - wet * 0.45f;

        for (int i = 0; i < samples.Length; i++)
        {
            float input = samples[i];
            float feed = input * 0.025f;
            float acc = 0f;

            for (int c = 0; c < 8; c++)
            {
                float[] buf = _combBufs[c];
                int idx = _combIdx[c];
                float output = buf[idx];
                _combStore[c] = output * damp2 + _combStore[c] * damp1;
                buf[idx] = feed + _combStore[c] * fb;
                if (++idx >= buf.Length) idx = 0;
                _combIdx[c] = idx;
                acc += output;
            }

            float y = acc;
            for (int a = 0; a < 4; a++)
            {
                float[] buf = _apBufs[a];
                int idx = _apIdx[a];
                float bufOut = buf[idx];
                float next = -y + bufOut;
                buf[idx] = y + bufOut * 0.5f;
                if (++idx >= buf.Length) idx = 0;
                _apIdx[a] = idx;
                y = next;
            }

            samples[i] = input * dryGain + y * wet * 1.8f;
        }
    }
}

internal sealed class EchoStage
{
    private readonly float[] _buf = new float[48000];
    private int _pos;
    private float _lpState;

    public void Reset() { Array.Clear(_buf); _pos = 0; _lpState = 0f; }

    public void Process(Span<float> samples, float delayMs, float feedback, float mix, int sr)
    {
        int delaySamples = Math.Clamp((int)(delayMs * sr / 1000f), 120, _buf.Length - 2);
        float fb = Math.Clamp(feedback, 0f, 0.82f);
        float m = Math.Clamp(mix, 0f, 1f);

        for (int i = 0; i < samples.Length; i++)
        {
            float dry = samples[i];
            int rIdx = (_pos - delaySamples + _buf.Length) % _buf.Length;
            float delayed = _buf[rIdx];
            _lpState = _lpState * 0.35f + delayed * 0.65f;
            _buf[_pos] = Math.Clamp(dry + _lpState * fb, -2f, 2f);
            if (++_pos >= _buf.Length) _pos = 0;
            samples[i] = dry + delayed * m;
        }
    }
}

internal sealed class MemeDistortionStage
{
    private readonly BiquadFilter _lowShelf = new();
    private float _lastBassDb = -999f;

    public void Reset() { _lowShelf.Reset(); _lastBassDb = -999f; }

    public void Process(Span<float> samples, float bassBoostDb, float drive, int sr)
    {
        float clampedBass = Math.Clamp(bassBoostDb, 0f, 24f);
        if (MathF.Abs(clampedBass - _lastBassDb) > 0.1f)
        {
            _lowShelf.SetLowShelf(135f, clampedBass, sr);
            _lastBassDb = clampedBass;
        }

        float d = Math.Clamp(drive, 0f, 1f);
        float preGain = 1f + d * 18f;
        float postGain = 1f / (1f + d * 0.55f);

        for (int i = 0; i < samples.Length; i++)
        {
            float x = samples[i];
            if (clampedBass > 0.1f) x = _lowShelf.ProcessSample(x);
            if (d > 0.01f)
            {
                // Asymmetric soft clipping for crunchy meme mic grit
                float driven = x * preGain + 0.08f * d;
                x = (MathF.Tanh(driven) - MathF.Tanh(0.08f * d)) * postGain;
            }
            samples[i] = x;
        }
    }
}

internal sealed class AlienChorusStage
{
    private const int BufSize = 2048;
    private const int Mask = BufSize - 1;
    private readonly float[] _buf = new float[BufSize];
    private int _writePos;
    private float _lfoPhase;

    public void Reset() { Array.Clear(_buf); _writePos = 0; _lfoPhase = 0f; }

    public void Process(Span<float> samples, float rateHz, float mix, int sr)
    {
        float step = 2f * MathF.PI * Math.Clamp(rateHz, 0.5f, 20f) / sr;
        float m = Math.Clamp(mix, 0f, 1f);
        const float centerDelay = 480f; // 10ms
        const float depth = 220f;       // +/-4.6ms

        for (int i = 0; i < samples.Length; i++)
        {
            float dry = samples[i];
            _buf[_writePos] = dry;

            float modDelay = centerDelay + MathF.Sin(_lfoPhase) * depth;
            _lfoPhase += step;
            if (_lfoPhase >= 2f * MathF.PI) _lfoPhase -= 2f * MathF.PI;

            float pos = _writePos - modDelay;
            while (pos < 0f) pos += BufSize;
            int i0 = (int)pos & Mask;
            int i1 = (i0 + 1) & Mask;
            float frac = pos - MathF.Floor(pos);
            float wet = _buf[i0] + (_buf[i1] - _buf[i0]) * frac;

            _writePos = (_writePos + 1) & Mask;
            samples[i] = dry * (1f - m * 0.5f) + wet * m * 0.85f;
        }
    }
}

internal sealed class BitcrusherStage
{
    private int _holdCounter;
    private float _heldSample;

    public void Reset() { _holdCounter = 0; _heldSample = 0f; }

    public void Process(Span<float> samples, float bits, int downsample, float mix)
    {
        int ds = Math.Clamp(downsample, 1, 24);
        float steps = MathF.Pow(2f, Math.Clamp(bits, 2f, 16f));
        float m = Math.Clamp(mix, 0f, 1f);

        for (int i = 0; i < samples.Length; i++)
        {
            float dry = samples[i];
            if (_holdCounter <= 0)
            {
                _heldSample = MathF.Round(dry * steps) / steps;
                _holdCounter = ds;
            }
            _holdCounter--;
            samples[i] = dry * (1f - m) + _heldSample * m;
        }
    }
}

internal sealed class BrickwallLimiter
{
    private readonly float _ceiling;
    private float _gain = 1f;

    public BrickwallLimiter(float ceiling) => _ceiling = ceiling;
    public void Reset() => _gain = 1f;

    public float ProcessSample(float x)
    {
        float abs = MathF.Abs(x);
        float target = abs > _ceiling ? _ceiling / abs : 1f;
        if (target < _gain)
            _gain = target; // instant attack
        else
            _gain += (target - _gain) * 0.002f; // smooth release (~10ms)
        return Math.Clamp(x * _gain, -_ceiling, _ceiling);
    }
}
