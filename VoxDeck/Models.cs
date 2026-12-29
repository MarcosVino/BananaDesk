namespace VoxDeck;

public sealed class VoiceEffectParams
{
    public float PitchSemitones { get; set; }
    public float SubOctaveMix { get; set; }
    public float RobotMix { get; set; }
    public float RobotFreqHz { get; set; } = 75f;
    public float RadioMix { get; set; }
    public float RadioNoise { get; set; } = 0.03f;
    public float ReverbMix { get; set; }
    public float ReverbRoomSize { get; set; } = 0.72f;
    public float EchoMix { get; set; }
    public float EchoMs { get; set; } = 220f;
    public float EchoFeedback { get; set; } = 0.42f;
    public float DistortionDrive { get; set; }
    public float BassBoostDb { get; set; }
    public float AlienMix { get; set; }
    public float AlienRateHz { get; set; } = 5.5f;
    public float BitcrushMix { get; set; }
    public float BitcrushBits { get; set; } = 6f;
    public int BitcrushDownsample { get; set; } = 1;

    public VoiceEffectParams Clone() => (VoiceEffectParams)MemberwiseClone();

    public bool IsBypassed =>
        MathF.Abs(PitchSemitones) < 0.05f &&
        SubOctaveMix < 0.01f &&
        RobotMix < 0.01f &&
        RadioMix < 0.01f &&
        ReverbMix < 0.01f &&
        EchoMix < 0.01f &&
        DistortionDrive < 0.01f &&
        BassBoostDb < 0.1f &&
        AlienMix < 0.01f &&
        BitcrushMix < 0.01f;
}

public sealed class VoicePreset
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Emoji { get; set; } = "🎙️";
    public string AccentHex { get; set; } = "#5865F2";
    public string Description { get; set; } = "";
    public bool IsBuiltIn { get; set; }
    public VoiceEffectParams Params { get; set; } = new();
}

public sealed class SoundPad
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Novo Som";
    public string Emoji { get; set; } = "🔊";
    public string AccentHex { get; set; } = "#5865F2";
    public string FilePath { get; set; } = "";
    public float Volume { get; set; } = 1.0f;
    public string Hotkey { get; set; } = "";
}

public sealed class AiVoiceProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Nova Voz IA";
    public string Emoji { get; set; } = "🧬";
    public string AccentHex { get; set; } = "#00B0F4";
    public string ReferenceWavPath { get; set; } = "";
    public string Description { get; set; } = "Clone de voz zero-shot";
    public bool IsBuiltIn { get; set; }
}

public sealed class AppConfig
{
    public string? InputDeviceId { get; set; }
    public string? VirtualOutputDeviceId { get; set; }
    public string? MonitorOutputDeviceId { get; set; }

    public float MicVolume { get; set; } = 1.0f;
    public float SoundboardCableVolume { get; set; } = 0.85f;
    public float SoundboardMonitorVolume { get; set; } = 0.65f;
    public float MonitorMicVolume { get; set; } = 0.85f;

    public bool NoiseGateEnabled { get; set; } = true;
    public float NoiseGateThresholdDb { get; set; } = -48f;

    public bool HearMyself { get; set; }
    public bool VoiceChangerEnabled { get; set; } = true;
    public bool MicMuted { get; set; }
    public bool OverlapSounds { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;

    public string ActivePresetId { get; set; } = "clean";
    public VoiceEffectParams ActiveParams { get; set; } = new();

    public string HotkeyStopAll { get; set; } = "Ctrl+Shift+X";
    public string HotkeyToggleFx { get; set; } = "Ctrl+Shift+V";
    public string HotkeyToggleMute { get; set; } = "Ctrl+Shift+M";
    public string HotkeyToggleHear { get; set; } = "Ctrl+Shift+H";

    public List<SoundPad> SoundPads { get; set; } = [];
    public List<VoicePreset> CustomPresets { get; set; } = [];

    // Phase 2: Local Zero-Shot AI Voice Cloning (Seed-VC Ultra 44.1kHz F0 / HD / Fast GPU)
    public string? ActiveAiVoiceId { get; set; }
    public string AiQualityMode { get; set; } = ""; // "ultra" (44.1kHz F0) | "hd" (22kHz WaveNet) | "fast" (XLSR-Tiny)
    public int AiDiffusionSteps { get; set; } = 10;
    public float AiCfgRate { get; set; } = 0.65f;
    public float AiBlockTimeSec { get; set; } = 0.90f;
    public float AiMaxPromptSec { get; set; } = 6.0f;
    public bool AiAutoF0 { get; set; } = true;
    public float AiPitchShift { get; set; } = 0.0f;
    public bool AiWarningDismissed { get; set; }

    // WinRAR-style friendly donation reminder tracking
    public int LaunchCount { get; set; }
    public string? LastSupportPromptUtc { get; set; }
    public bool IsSupporter { get; set; }

    public List<AiVoiceProfile> AiVoices { get; set; } = [];
}

public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault, bool IsVirtualCable)
{
    public override string ToString() => IsDefault ? $"{Name} (Padrão)" : Name;
}

public static class BuiltInPresets
{
    public static IReadOnlyList<VoicePreset> All { get; } =
    [
        new VoicePreset
        {
            Id = "clean", Name = "Voz Normal", Emoji = "🎙️", AccentHex = "#3BA55D",
            Description = "Sem efeitos (apenas Noise Gate)", IsBuiltIn = true,
            Params = new VoiceEffectParams()
        },
        new VoicePreset
        {
            Id = "robot", Name = "Robô Cyber", Emoji = "🤖", AccentHex = "#00B0F4",
            Description = "Modulador metálico futurista", IsBuiltIn = true,
            Params = new VoiceEffectParams { RobotMix = 0.85f, RobotFreqHz = 78f, RadioMix = 0.25f, RadioNoise = 0f }
        },
        new VoicePreset
        {
            Id = "chipmunk", Name = "Esquilo", Emoji = "🐿️", AccentHex = "#FAA61A",
            Description = "Voz aguda acelerada (+7 semitons)", IsBuiltIn = true,
            Params = new VoiceEffectParams { PitchSemitones = 7.0f }
        },
        new VoicePreset
        {
            Id = "demon", Name = "Demônio", Emoji = "👹", AccentHex = "#ED4245",
            Description = "Voz grave dupla + caverna sombria", IsBuiltIn = true,
            Params = new VoiceEffectParams
            {
                PitchSemitones = -5.5f, SubOctaveMix = 0.45f, BassBoostDb = 8f,
                DistortionDrive = 0.22f, ReverbMix = 0.35f, ReverbRoomSize = 0.82f
            }
        },
        new VoicePreset
        {
            Id = "giant", Name = "Gigante", Emoji = "🗿", AccentHex = "#9B59B6",
            Description = "Voz super grossa e encorpada", IsBuiltIn = true,
            Params = new VoiceEffectParams { PitchSemitones = -4.5f, BassBoostDb = 7f, ReverbMix = 0.18f, ReverbRoomSize = 0.65f }
        },
        new VoicePreset
        {
            Id = "radio", Name = "Rádio / Polícia", Emoji = "📻", AccentHex = "#E67E22",
            Description = "Walkie-talkie com chiado leve", IsBuiltIn = true,
            Params = new VoiceEffectParams { RadioMix = 1.0f, RadioNoise = 0.035f, DistortionDrive = 0.25f }
        },
        new VoicePreset
        {
            Id = "cave", Name = "Caverna", Emoji = "🏔️", AccentHex = "#1ABC9C",
            Description = "Reverb gigante de caverna/igreja", IsBuiltIn = true,
            Params = new VoiceEffectParams { ReverbMix = 0.65f, ReverbRoomSize = 0.90f, EchoMix = 0.22f, EchoMs = 280f, EchoFeedback = 0.35f }
        },
        new VoicePreset
        {
            Id = "megaphone", Name = "Megafone", Emoji = "📢", AccentHex = "#F1C40F",
            Description = "Estádio / alto-falante com eco", IsBuiltIn = true,
            Params = new VoiceEffectParams { RadioMix = 0.85f, RadioNoise = 0.01f, DistortionDrive = 0.35f, EchoMix = 0.32f, EchoMs = 190f, EchoFeedback = 0.35f }
        },
        new VoicePreset
        {
            Id = "earrape", Name = "Mic Estourado", Emoji = "💥", AccentHex = "#FF3B30",
            Description = "Meme bass-boosted (com limiter seguro)", IsBuiltIn = true,
            Params = new VoiceEffectParams { BassBoostDb = 18f, DistortionDrive = 0.92f }
        },
        new VoicePreset
        {
            Id = "alien", Name = "Alien / Fantasma", Emoji = "👽", AccentHex = "#2ECC71",
            Description = "Oscilação espacial sobrenatural", IsBuiltIn = true,
            Params = new VoiceEffectParams { PitchSemitones = 2.0f, AlienMix = 0.85f, AlienRateHz = 6.2f, ReverbMix = 0.42f, ReverbRoomSize = 0.80f }
        },
        new VoicePreset
        {
            Id = "retro8bit", Name = "8-Bit Retro", Emoji = "👾", AccentHex = "#E91E63",
            Description = "Áudio pixelado de videogame antigo", IsBuiltIn = true,
            Params = new VoiceEffectParams { BitcrushMix = 0.95f, BitcrushBits = 4.5f, BitcrushDownsample = 6 }
        },
        new VoicePreset
        {
            Id = "baby", Name = "Bebê / Agudo", Emoji = "🧒", AccentHex = "#FF85A1",
            Description = "Tom mais leve e agudo (+4.5 semitons)", IsBuiltIn = true,
            Params = new VoiceEffectParams { PitchSemitones = 4.5f }
        }
    ];
}
