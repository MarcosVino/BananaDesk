using System.IO;
using VoxDeck;
using Xunit;

namespace VoxDeck.Tests;

public class DspTests
{
    [Fact]
    public void AllBuiltInPresets_ProduceFiniteSafeBoundedAudio()
    {
        const int sr = DspEngine.SampleRate;
        const int totalFrames = sr / 2; // 0.5s
        const int block = 480;          // 10ms blocks

        foreach (var preset in BuiltInPresets.All)
        {
            var dsp = new DspEngine { NoiseGateEnabled = false, VoiceChangerEnabled = true };
            dsp.UpdateParams(preset.Params);

            float maxPeak = 0f;
            double energy = 0;
            var buf = new float[block];

            for (int offset = 0; offset < totalFrames; offset += block)
            {
                for (int i = 0; i < block; i++)
                {
                    float t = (offset + i) / (float)sr;
                    // Speech-like multi-harmonic test wave (180 Hz + 360 Hz + 720 Hz)
                    buf[i] = 0.35f * MathF.Sin(2f * MathF.PI * 180f * t)
                           + 0.18f * MathF.Sin(2f * MathF.PI * 360f * t)
                           + 0.08f * MathF.Sin(2f * MathF.PI * 720f * t);
                }

                dsp.Process(buf, 1.0f);

                for (int i = 0; i < block; i++)
                {
                    Assert.True(float.IsFinite(buf[i]), $"Preset '{preset.Name}' produced NaN/Inf");
                    float abs = MathF.Abs(buf[i]);
                    if (abs > maxPeak) maxPeak = abs;
                    energy += buf[i] * buf[i];
                }
            }

            Assert.True(maxPeak <= 0.95f, $"Preset '{preset.Name}' exceeded safe limiter ceiling: {maxPeak}");
            Assert.True(energy > 10.0, $"Preset '{preset.Name}' unexpectedly produced silence");
        }
    }

    [Fact]
    public void NoiseGate_MutesQuietFloorAndPassesVoice()
    {
        var dsp = new DspEngine
        {
            NoiseGateEnabled = true,
            NoiseGateThresholdDb = -30f,
            VoiceChangerEnabled = false
        };

        var quiet = new float[4800]; // 100ms of -60 dB hum
        for (int i = 0; i < quiet.Length; i++)
            quiet[i] = 0.001f * MathF.Sin(2f * MathF.PI * 200f * i / DspEngine.SampleRate);

        // Run twice so hold/release settles closed
        dsp.Process(quiet, 1f);
        dsp.Process(quiet, 1f);
        Assert.False(dsp.GateOpen);
        Assert.True(dsp.OutputPeakLevel < 0.0005f);

        // Now feed loud voice (-10 dB)
        var voice = new float[4800];
        for (int i = 0; i < voice.Length; i++)
            voice[i] = 0.32f * MathF.Sin(2f * MathF.PI * 220f * i / DspEngine.SampleRate);

        dsp.Process(voice, 1f);
        Assert.True(dsp.GateOpen);
        Assert.True(dsp.OutputPeakLevel > 0.2f);
    }

    [Fact]
    public void DspEngine_SanitizesNaNAndInfinityInputs()
    {
        var dsp = new DspEngine { NoiseGateEnabled = false, VoiceChangerEnabled = true };
        dsp.UpdateParams(BuiltInPresets.All.First(p => p.Id == "earrape").Params);

        float[] bad = [float.NaN, float.PositiveInfinity, float.NegativeInfinity, 9999f, -9999f, 0.25f];
        dsp.Process(bad, 1.0f);

        foreach (float s in bad)
        {
            Assert.True(float.IsFinite(s));
            Assert.InRange(s, -0.95f, 0.95f);
        }
    }

    [Fact]
    public void SoundboardStore_GeneratesStarterPack_DecodesAndPersistsConfig()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "voxdeck_test_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new SoundboardStore(tempDir);
            var cfg = store.LoadOrCreateConfig();

            Assert.Equal(8, cfg.SoundPads.Count);
            foreach (var pad in cfg.SoundPads)
            {
                Assert.True(File.Exists(pad.FilePath), $"Missing starter WAV: {pad.FilePath}");
                var cached = store.GetOrLoadSound(pad.FilePath);
                Assert.NotNull(cached);
                Assert.True(cached!.DurationSeconds > 0.3);
                Assert.True(cached.Stereo48k.Length % 2 == 0);
                Assert.Contains(cached.Stereo48k, s => MathF.Abs(s) > 0.05f);
            }

            cfg.MicVolume = 1.35f;
            cfg.ActivePresetId = "robot";
            store.SaveConfig(cfg);

            var reloaded = store.LoadOrCreateConfig();
            Assert.Equal(1.35f, reloaded.MicVolume, 2);
            Assert.Equal("robot", reloaded.ActivePresetId);
            Assert.Equal(8, reloaded.SoundPads.Count);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AudioEngine_DetectsActiveDevicesAndVbCableOnHost()
    {
        var inputs = AudioEngine.ListInputDevices();
        var outputs = AudioEngine.ListOutputDevices();

        Assert.NotEmpty(inputs);
        Assert.NotEmpty(outputs);
        Assert.NotNull(AudioEngine.PickDefaultVirtualCable(outputs));
        Assert.NotNull(AudioEngine.PickDefaultMonitor(outputs));
        Assert.NotNull(AudioEngine.PickDefaultMic(inputs));
    }

    [Fact]
    public void AiVoiceStage_IsZeroCostPassThroughWhenStopped_AndImportsReferenceWav()
    {
        using var ai = new AiVoiceStage();
        Assert.False(ai.IsRunning);
        Assert.False(ai.IsLiveActive);

        float[] samples = [0.25f, -0.5f, 0.75f, -0.1f];
        float[] expected = (float[])samples.Clone();
        ai.Process(samples, DspEngine.SampleRate);
        Assert.Equal(expected, samples);

        string tempDir = Path.Combine(Path.GetTempPath(), "voxdeck_ai_test_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new SoundboardStore(tempDir);
            var cfg = store.LoadOrCreateConfig();
            // Import one of the generated starter WAVs as a voice reference
            var imported = store.ImportAiVoiceReference(cfg.SoundPads[0].FilePath, "Teste Clone");
            Assert.Equal("Teste Clone", imported.Name);
            Assert.True(File.Exists(imported.ReferenceWavPath));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SoundboardStore_MinesCleanSpeechFromLongAudioStream()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "voxdeck_mine_" + Guid.NewGuid().ToString("N")[..8]);
        string longWav = Path.Combine(tempDir, "long_live_mock.wav");
        try
        {
            Directory.CreateDirectory(tempDir);
            // Generate an 85-second mock stream (>65s triggers long-media voice miner):
            // dead silence in first half, clean speech-band tone in 2nd half
            const int sr = 16000;
            using (var w = new NAudio.Wave.WaveFileWriter(longWav, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(sr, 1)))
            {
                var silence = new float[sr];
                var speech = new float[sr];
                for (int i = 0; i < sr; i++)
                    speech[i] = 0.25f * MathF.Sin(2f * MathF.PI * 520f * i / sr)
                              + 0.15f * MathF.Sin(2f * MathF.PI * 1100f * i / sr);
                for (int s = 0; s < 40; s++) w.WriteSamples(silence, 0, sr);
                for (int s = 0; s < 45; s++) w.WriteSamples(speech, 0, sr);
            }

            var store = new SoundboardStore(tempDir);
            var profile = store.ImportAiVoiceReference(longWav, "Mock Live");

            Assert.Equal("Mock Live", profile.Name);
            Assert.Contains("Live", profile.Description);
            Assert.True(File.Exists(profile.ReferenceWavPath));
            var decoded = store.GetOrLoadSound(profile.ReferenceWavPath);
            Assert.NotNull(decoded);
            Assert.True(decoded!.DurationSeconds >= 8.0, $"Expected mined speech >= 8s, got {decoded.DurationSeconds}");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AiVoiceStage_EndToEnd_ConcurrentStart_SetReference_AndStop()
    {
        var (py, srv, workerDir) = AiVoiceStage.LocateWorker();
        Assert.NotNull(py);
        Assert.NotNull(srv);

        using var ai = new AiVoiceStage();
        // Simulate double-clicking Power + Live toggle simultaneously
        var t1 = ai.StartEngineAsync();
        var t2 = ai.StartEngineAsync();
        var results = await Task.WhenAll(t1, t2);

        Assert.True(results[0].Ok, results[0].Message);
        Assert.True(results[1].Ok, results[1].Message);
        Assert.True(ai.IsRunning);
        Assert.True(ai.VramMb > 100);

        string refWav = Path.Combine(workerDir!, "seed-vc", "examples", "reference", "trump_0.wav");
        var (refOk, refErr) = await ai.SetReferenceAsync(refWav, 5, 0.7f, 0.32f, 3.0f, -48f);
        Assert.True(refOk, refErr);

        ai.StopEngine();
        Assert.False(ai.IsRunning);
    }

    [Fact]
    public void AppUpdater_ValidatesSemVerAndTrustedReleaseUrls()
    {
        Assert.True(AppUpdater.IsNewerVersion("1.0.1", "1.0.0"));
        Assert.True(AppUpdater.IsNewerVersion("v2.0.0", "1.9.9"));
        Assert.False(AppUpdater.IsNewerVersion("1.0.0", "1.0.0"));
        Assert.False(AppUpdater.IsNewerVersion("0.9.9", "1.0.0"));

        Assert.True(AppUpdater.IsTrustedDownloadUrl("https://github.com/MarcosVino/BananaDesk/releases/download/v1.0.1/BananaDesk.exe"));
        Assert.False(AppUpdater.IsTrustedDownloadUrl("https://evil.example.com/BananaDesk.exe"));
        Assert.False(AppUpdater.IsTrustedDownloadUrl("https://github.com/MarcosVino/BananaDesk/releases/download/../evil/BananaDesk.exe"));
    }

    [Fact]
    public void HardwareAdvisor_FlagsHeavyAiConfigsAndWeakHardware()
    {
        var cpuOnly = new HardwareProfile("Intel UHD", 0, false, 8, HardwareTier.CpuOnly);
        var (heavy1, crit1, _) = cpuOnly.EvaluateAiConfig("fast", 6, 3.5f);
        Assert.True(heavy1);
        Assert.True(crit1);

        var rtx4060 = new HardwareProfile("NVIDIA GeForce RTX 4060", 8188, true, 32, HardwareTier.HighGpu);
        var (heavyFast, _, _) = rtx4060.EvaluateAiConfig("fast", 6, 3.5f);
        Assert.False(heavyFast);

        var (heavyUltra, critUltra, _) = rtx4060.EvaluateAiConfig("ultra", 10, 6.0f);
        Assert.True(heavyUltra);
        Assert.False(critUltra);
    }

    [Fact]
    public void SupportManager_FollowsPoliteReminderCadence()
    {
        var sup = new SupportConfig { Enabled = true, RemindAfterLaunches = 3, RemindEveryDays = 5 };
        var now = new DateTime(2026, 12, 29, 18, 0, 0, DateTimeKind.Utc);

        // Launches 1 and 2 never nag
        var cfg = new AppConfig { LaunchCount = 2 };
        Assert.False(SupportManager.ShouldShowPeriodicReminder(cfg, sup, now));

        // Launch 3 shows reminder
        cfg.LaunchCount = 3;
        Assert.True(SupportManager.ShouldShowPeriodicReminder(cfg, sup, now));

        // Respects 5-day cooldown after showing
        cfg.LastSupportPromptUtc = now.AddDays(-2).ToString("O");
        Assert.False(SupportManager.ShouldShowPeriodicReminder(cfg, sup, now));
        cfg.LastSupportPromptUtc = now.AddDays(-6).ToString("O");
        Assert.True(SupportManager.ShouldShowPeriodicReminder(cfg, sup, now));

        // Supporters get 90-day quiet grace period
        cfg.IsSupporter = true;
        cfg.LastSupportPromptUtc = now.AddDays(-30).ToString("O");
        Assert.False(SupportManager.ShouldShowPeriodicReminder(cfg, sup, now));
    }
}
