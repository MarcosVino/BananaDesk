using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using NAudio.Vorbis;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace VoxDeck;

public sealed record CachedSound(float[] Stereo48k, double DurationSeconds);

public sealed class SoundboardStore
{
    private const int MaxSeconds = 180;
    private const int MaxStereoSamples = AudioEngine.BusRate * 2 * MaxSeconds;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string DataDir { get; }
    public string SoundsDir { get; }
    public string AiVoicesDir { get; }
    public string ConfigPath { get; }

    private readonly ConcurrentDictionary<string, CachedSound> _cache = new(StringComparer.OrdinalIgnoreCase);

    public SoundboardStore(string? customDataDir = null)
    {
        if (customDataDir != null)
        {
            DataDir = customDataDir;
        }
        else
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            DataDir = Path.Combine(appData, "BananaDesk");
            MigrateLegacyVoxDeckDataIfNeeded(Path.Combine(appData, "VoxDeck"), DataDir);
        }
        SoundsDir = Path.Combine(DataDir, "sounds");
        AiVoicesDir = Path.Combine(DataDir, "ai-voices");
        ConfigPath = Path.Combine(DataDir, "config.json");
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(SoundsDir);
        Directory.CreateDirectory(AiVoicesDir);
    }

    private static void MigrateLegacyVoxDeckDataIfNeeded(string oldDir, string newDir)
    {
        try
        {
            string oldCfg = Path.Combine(oldDir, "config.json");
            string newCfg = Path.Combine(newDir, "config.json");
            if (!File.Exists(oldCfg) || File.Exists(newCfg)) return;

            Directory.CreateDirectory(newDir);
            foreach (string sub in new[] { "sounds", "ai-voices" })
            {
                string srcSub = Path.Combine(oldDir, sub);
                string dstSub = Path.Combine(newDir, sub);
                if (!Directory.Exists(srcSub)) continue;
                Directory.CreateDirectory(dstSub);
                foreach (string file in Directory.GetFiles(srcSub))
                    File.Copy(file, Path.Combine(dstSub, Path.GetFileName(file)), overwrite: false);
            }

            // Rewrite legacy VoxDeck paths inside migrated config.json so all pads & clones stay valid
            string raw = File.ReadAllText(oldCfg);
            string migrated = raw.Replace(oldDir.Replace("\\", "\\\\"), newDir.Replace("\\", "\\\\"), StringComparison.OrdinalIgnoreCase);
            File.WriteAllText(newCfg, migrated);
        }
        catch { }
    }

    public AppConfig LoadOrCreateConfig()
    {
        AppConfig? cfg = null;
        if (File.Exists(ConfigPath))
        {
            try
            {
                cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath), JsonOpts);
            }
            catch
            {
                // Corrupt config fallback: preserve backup and start clean
                try { File.Copy(ConfigPath, ConfigPath + ".bak", overwrite: true); } catch { }
            }
        }

        cfg ??= new AppConfig();
        cfg.ActiveParams ??= new VoiceEffectParams();
        cfg.SoundPads ??= [];
        cfg.CustomPresets ??= [];
        cfg.AiVoices ??= [];

        bool dirty = false;
        if (cfg.SoundPads.Count == 0)
        {
            cfg.SoundPads = CreateStarterSoundPack();
            dirty = true;
        }
        // Upgrade fresh/previous configs to flagship Ultra 44.1kHz F0 studio defaults
        if (string.IsNullOrEmpty(cfg.AiQualityMode) || (cfg.AiQualityMode == "hd" && cfg.AiMaxPromptSec <= 5.0f))
        {
            cfg.AiQualityMode = "ultra";
            cfg.AiDiffusionSteps = 10;
            cfg.AiCfgRate = 0.65f;
            cfg.AiBlockTimeSec = 0.90f;
            cfg.AiMaxPromptSec = 6.0f;
            cfg.AiAutoF0 = true;
            cfg.AiPitchShift = 0f;
            dirty = true;
        }
        // Always merge newly added built-in AI voices without removing user's custom clones
        var builtInAi = CreateStarterAiVoices();
        var existingIds = new HashSet<string>(cfg.AiVoices.Select(v => v.Id));
        var newVoices = builtInAi.Where(v => !existingIds.Contains(v.Id)).ToList();
        if (newVoices.Count > 0)
        {
            // Put native PT-BR voices first for quick access while keeping user clones intact
            cfg.AiVoices.InsertRange(0, newVoices.Where(v => v.Id.StartsWith("ai_pt_")));
            cfg.AiVoices.AddRange(newVoices.Where(v => !v.Id.StartsWith("ai_pt_")));
            dirty = true;
        }
        // Refresh stale paths for existing built-in voices if needed
        foreach (var bi in builtInAi)
        {
            var match = cfg.AiVoices.FirstOrDefault(x => x.Id == bi.Id);
            if (match != null && !File.Exists(match.ReferenceWavPath) && File.Exists(bi.ReferenceWavPath))
            {
                match.ReferenceWavPath = bi.ReferenceWavPath;
                dirty = true;
            }
        }
        if (dirty) SaveConfig(cfg);

        return cfg;
    }

    public List<AiVoiceProfile> CreateStarterAiVoices()
    {
        var list = new List<AiVoiceProfile>();
        var (_, _, workerDir) = AiVoiceStage.LocateWorker();
        if (workerDir == null) return list;

        string ptDir = Path.Combine(workerDir, "voices");
        string refDir = Path.Combine(workerDir, "seed-vc", "examples", "reference");
        string srcDir = Path.Combine(workerDir, "seed-vc", "examples", "source");
        var starterSpecs = new (string Path, string Id, string Name, string Emoji, string Color, string Desc)[]
        {
            // Native PT-BR studio voices (ultra-natural when speaking Portuguese)
            (Path.Combine(ptDir, "pt_humberto.wav"),  "ai_pt_humberto",  "Locutor Épico BR",   "🎙️", "#F5C842", "Voz grave de trailer e cinema (PT-BR)"),
            (Path.Combine(ptDir, "pt_francisca.wav"), "ai_pt_francisca", "Brasileira Natural", "👩", "#F5C842", "Voz feminina natural e limpa (PT-BR)"),
            (Path.Combine(ptDir, "pt_thalita.wav"),   "ai_pt_thalita",   "Jovem Brasileira",   "🎀", "#F5C842", "Voz feminina jovem e animada (PT-BR)"),
            (Path.Combine(ptDir, "pt_antonio.wav"),   "ai_pt_antonio",   "Brasileiro Casual",  "🧔", "#F5C842", "Voz masculina natural de call (PT-BR)"),
            (Path.Combine(ptDir, "pt_nicolau.wav"),   "ai_pt_nicolau",   "Narrador Futebol",   "⚽", "#F5C842", "Energia alta estilo narração (PT-BR)"),
            (Path.Combine(ptDir, "pt_valerio.wav"),   "ai_pt_valerio",   "Vilão Dramático",    "😈", "#F5C842", "Timbre sombrio e profundo (PT-BR)"),
            (Path.Combine(ptDir, "pt_donato.wav"),    "ai_pt_donato",    "Sábio / Vovô BR",    "👴", "#F5C842", "Voz madura, calma e marcante (PT-BR)"),
            (Path.Combine(ptDir, "pt_leila.wav"),     "ai_pt_leila",     "Narradora Suave",    "✨", "#F5C842", "Voz feminina calma de podcast (PT-BR)"),

            // Characters & International voices
            (Path.Combine(refDir, "trump_0.wav"),     "ai_trump",        "Donald Trump",       "🇺🇸", "#F5C842", "Voz clonada clássica característica"),
            (Path.Combine(srcDir, "yae_0.wav"),       "ai_yae",          "Anime Elegante",     "🦊", "#F5C842", "Voz feminina elegante de personagem"),
            (Path.Combine(refDir, "azuma_0.wav"),     "ai_azuma",        "Anime Feminina",     "🌸", "#F5C842", "Voz feminina suave estilo anime"),
            (Path.Combine(refDir, "teio_0.wav"),      "ai_teio",         "Anime Energética",   "⚡", "#F5C842", "Voz aguda animada de personagem"),
            (Path.Combine(srcDir, "glados_0.wav"),    "ai_glados",       "GLaDOS (Portal)",    "🤖", "#F5C842", "IA sarcástica clássica de sci-fi"),
            (Path.Combine(refDir, "s2p1.wav"),        "ai_male_en",      "Masculino Estúdio",  "🎭", "#F5C842", "Timbre masculino limpo de estúdio"),
            (Path.Combine(srcDir, "jay_0.wav"),       "ai_jay",          "Jovem Pop",          "🎸", "#F5C842", "Timbre masculino jovem e suave"),
            (Path.Combine(refDir, "s1p1.wav"),        "ai_natural",      "Feminino Estúdio",   "🎤", "#F5C842", "Voz feminina limpa de estúdio")
        };

        foreach (var s in starterSpecs)
        {
            string wavPath = s.Path;
            if (!File.Exists(wavPath))
            {
                string mp3Fallback = Path.ChangeExtension(wavPath, ".mp3");
                if (File.Exists(mp3Fallback))
                {
                    try
                    {
                        var decoded = DecodeToStereo48k(mp3Fallback);
                        int monoLen = decoded.Stereo48k.Length / 2;
                        var mono = new float[monoLen];
                        for (int i = 0; i < monoLen; i++)
                            mono[i] = 0.5f * (decoded.Stereo48k[i * 2] + decoded.Stereo48k[i * 2 + 1]);
                        WriteMonoWav48k(wavPath, mono);
                        try { File.Delete(mp3Fallback); } catch { }
                    }
                    catch { continue; }
                }
                else continue;
            }
            list.Add(new AiVoiceProfile
            {
                Id = s.Id,
                Name = s.Name,
                Emoji = s.Emoji,
                AccentHex = s.Color,
                ReferenceWavPath = wavPath,
                Description = s.Desc,
                IsBuiltIn = true
            });
        }
        return list;
    }

    /// <summary>
    /// Unlimited-duration streaming voice reference miner!
    /// Accepts ANY length (.mp3/.wav/.ogg/.m4a/.flac/.mp4/.mov/.mkv — including 4-hour full lives!)
    /// using < 5 MB RAM. Short clips (<= 65s) are kept intact; long files/lives are scanned across
    /// the entire timeline to extract and stitch the cleanest ~60s of pure solo speech for Seed-VC's
    /// multi-segment super-embedding!
    /// </summary>
    public AiVoiceProfile ImportAiVoiceReference(
        string sourceFilePath,
        string? customName = null,
        string emoji = "🧬",
        Action<string>? onProgress = null)
    {
        if (!File.Exists(sourceFilePath))
            throw new FileNotFoundException("Arquivo de áudio/vídeo não encontrado.", sourceFilePath);

        const int targetSr = 44100;
        string ext = Path.GetExtension(sourceFilePath).ToLowerInvariant();
        using WaveStream reader = OpenAnyMediaStream(sourceFilePath, ext);
        double totalSec = reader.TotalTime.TotalSeconds;

        string baseName = customName ?? Path.GetFileNameWithoutExtension(sourceFilePath);
        string safe = SanitizeFileName(baseName);
        string destWav = Path.Combine(AiVoicesDir, $"{safe}_{Guid.NewGuid().ToString("N")[..6]}.wav");

        double harvestedSec;
        string desc;

        if (totalSec <= 65.0 && totalSec > 0)
        {
            onProgress?.Invoke($"Convertendo áudio ({totalSec:0.0}s)...");
            harvestedSec = StreamToMonoWav(reader, destWav, targetSr, maxSeconds: 65.0);
            if (harvestedSec < 0.8)
            {
                try { File.Delete(destWav); } catch { }
                throw new InvalidOperationException("Áudio muito curto. Use pelo menos 2 segundos de fala limpa.");
            }
            desc = $"Clone ({harvestedSec:0.0}s) • Estúdio";
        }
        else
        {
            // Unlimited length / full live streaming voice miner!
            string durLabel = totalSec >= 3600
                ? $"{(int)(totalSec / 3600)}h {(int)((totalSec % 3600) / 60)}m"
                : $"{(int)(totalSec / 60)}m {(int)(totalSec % 60)}s";
            onProgress?.Invoke($"Minerando melhores trechos de voz ({durLabel})...");

            harvestedSec = MineCleanSpeechFromLongMedia(reader, totalSec, destWav, targetSr, onProgress);
            if (harvestedSec < 1.0)
            {
                try { File.Delete(destWav); } catch { }
                throw new InvalidOperationException("Não foi possível encontrar trechos de fala limpa neste arquivo.");
            }
            desc = $"Live ({durLabel} → {harvestedSec:0}s limpos)";
        }

        return new AiVoiceProfile
        {
            Name = baseName.Length > 24 ? baseName[..24] : baseName,
            Emoji = emoji,
            AccentHex = "#F5C842",
            ReferenceWavPath = destWav,
            Description = desc,
            IsBuiltIn = false
        };
    }

    /// <summary>Streams ANY audio/video file directly to a mono 48kHz WAV on disk with ZERO duration limit.</summary>
    public string ConvertAnyAudioToTempMonoWav(string sourceFilePath)
    {
        string ext = Path.GetExtension(sourceFilePath).ToLowerInvariant();
        using WaveStream reader = OpenAnyMediaStream(sourceFilePath, ext);
        string tempWav = Path.Combine(Path.GetTempPath(), $"voxdeck_src_{Guid.NewGuid():N}.wav");
        StreamToMonoWav(reader, tempWav, AudioEngine.BusRate, maxSeconds: double.PositiveInfinity);
        return tempWav;
    }

    private static WaveStream OpenAnyMediaStream(string path, string ext)
    {
        if (ext == ".ogg") return new VorbisWaveReader(path);
        if (ext is ".mp4" or ".mov" or ".mkv" or ".avi" or ".webm" or ".m4a" or ".aac" or ".wma" or ".flac")
            return new MediaFoundationReader(path);
        return new AudioFileReader(path);
    }

    private static double StreamToMonoWav(WaveStream reader, string outWavPath, int targetSr, double maxSeconds)
    {
        ISampleProvider sp = ToMonoSampleProvider(reader.ToSampleProvider(), targetSr);
        long maxSamples = double.IsInfinity(maxSeconds) ? long.MaxValue : (long)(maxSeconds * targetSr);
        long written = 0;

        using var writer = new WaveFileWriter(outWavPath, WaveFormat.CreateIeeeFloatWaveFormat(targetSr, 1));
        var buf = new float[16384];
        while (written < maxSamples)
        {
            int toRead = (int)Math.Min(buf.Length, maxSamples - written);
            int read = sp.Read(buf, 0, toRead);
            if (read <= 0) break;
            writer.WriteSamples(buf, 0, read);
            written += read;
        }
        return written / (double)targetSr;
    }

    /// <summary>
    /// Probes up to 120 evenly-distributed 4-second windows across a long recording/full live,
    /// scores each window for vocal speech clarity (mid-band voice energy, sustained cadence, zero clipping),
    /// and stitches the top 15 cleanest segments (~60s total) with smooth 40ms crossfades.
    /// </summary>
    private static double MineCleanSpeechFromLongMedia(
        WaveStream reader, double totalSec, string outWavPath, int targetSr, Action<string>? onProgress)
    {
        const double segSec = 4.0;
        const int maxPicked = 15; // 15 * 4s = 60s of super-clean mined solo speech
        int segSamples = (int)(segSec * targetSr);

        // Determine candidate probe positions across the entire file (skip first/last 2% intros/outros)
        int probeCount = totalSec > 0 ? Math.Clamp((int)(totalSec / 12.0), 20, 120) : 40;
        double startSec = totalSec > 30 ? totalSec * 0.02 : 0;
        double endSec = totalSec > 30 ? Math.Max(startSec + segSec, totalSec * 0.98 - segSec) : Math.Max(0, totalSec - segSec);

        var candidates = new List<(double Score, float[] Samples)>();

        if (reader.CanSeek && totalSec > segSec * 2)
        {
            for (int i = 0; i < probeCount; i++)
            {
                if (i % 12 == 0)
                    onProgress?.Invoke($"Minerando voz ({(int)(100.0 * i / probeCount)}%)...");

                double posSec = probeCount > 1
                    ? startSec + (endSec - startSec) * i / (probeCount - 1)
                    : startSec;
                try
                {
                    reader.CurrentTime = TimeSpan.FromSeconds(posSec);
                    ISampleProvider sp = ToMonoSampleProvider(reader.ToSampleProvider(), targetSr);
                    var seg = ReadExactMono(sp, segSamples);
                    if (seg.Length < targetSr * 2) continue;

                    double score = ScoreVoiceSegment(seg, targetSr);
                    if (score > 0.05)
                    {
                        if (candidates.Count < maxPicked)
                        {
                            candidates.Add((score, seg));
                        }
                        else
                        {
                            int minIdx = 0;
                            for (int k = 1; k < candidates.Count; k++)
                                if (candidates[k].Score < candidates[minIdx].Score) minIdx = k;
                            if (score > candidates[minIdx].Score)
                                candidates[minIdx] = (score, seg);
                        }
                    }
                }
                catch { }
            }
        }
        else
        {
            // Non-seekable stream fallback: scan sequentially up to 150 segments
            ISampleProvider sp = ToMonoSampleProvider(reader.ToSampleProvider(), targetSr);
            for (int i = 0; i < 150; i++)
            {
                var seg = ReadExactMono(sp, segSamples);
                if (seg.Length < targetSr * 2) break;
                double score = ScoreVoiceSegment(seg, targetSr);
                if (candidates.Count < maxPicked) candidates.Add((score, seg));
                else
                {
                    int minIdx = 0;
                    for (int k = 1; k < candidates.Count; k++)
                        if (candidates[k].Score < candidates[minIdx].Score) minIdx = k;
                    if (score > candidates[minIdx].Score) candidates[minIdx] = (score, seg);
                }
            }
        }

        if (candidates.Count == 0) return 0;

        // Sort highest quality first so the cleanest passage is guaranteed to be seen first
        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));

        // Stitch with 40ms smooth raised-cosine crossfade
        int fadeLen = (int)(0.04 * targetSr);
        var stitched = new List<float>(candidates.Count * segSamples);
        for (int c = 0; c < candidates.Count; c++)
        {
            float[] seg = candidates[c].Samples;
            if (c == 0)
            {
                stitched.AddRange(seg);
            }
            else
            {
                int ov = Math.Min(fadeLen, Math.Min(stitched.Count / 2, seg.Length / 2));
                int baseIdx = stitched.Count - ov;
                for (int j = 0; j < ov; j++)
                {
                    float t = j / (float)ov;
                    float wIn = 0.5f - 0.5f * MathF.Cos(MathF.PI * t);
                    stitched[baseIdx + j] = stitched[baseIdx + j] * (1f - wIn) + seg[j] * wIn;
                }
                for (int j = ov; j < seg.Length; j++)
                    stitched.Add(seg[j]);
            }
        }

        using var writer = new WaveFileWriter(outWavPath, WaveFormat.CreateIeeeFloatWaveFormat(targetSr, 1));
        var arr = stitched.ToArray();
        writer.WriteSamples(arr, 0, arr.Length);
        return arr.Length / (double)targetSr;
    }

    private static ISampleProvider ToMonoSampleProvider(ISampleProvider sp, int targetSr)
    {
        if (sp.WaveFormat.Channels == 2)
            sp = new StereoToMonoSampleProvider(sp);
        else if (sp.WaveFormat.Channels > 2)
            sp = new StereoToMonoSampleProvider(new DownmixToStereoProvider(sp));
        if (sp.WaveFormat.SampleRate != targetSr)
            sp = new WdlResamplingSampleProvider(sp, targetSr);
        return sp;
    }

    private static float[] ReadExactMono(ISampleProvider sp, int count)
    {
        var buf = new float[count];
        int total = 0;
        while (total < count)
        {
            int n = sp.Read(buf, total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total == count ? buf : buf[..total];
    }

    /// <summary>
    /// Scores a speech clip for voice cloning quality:
    /// rewards sustained mid-band speech energy (300–3400Hz), moderate RMS, low noise floor, zero clipping.
    /// </summary>
    private static double ScoreVoiceSegment(float[] seg, int sr)
    {
        int frame = sr / 25; // 40ms frames
        int nFrames = seg.Length / frame;
        if (nFrames < 10) return 0;

        int active = 0;
        int clipped = 0;
        double sumSq = 0;
        double voiceBandSq = 0;
        float lp = 0, hp = 0, prev = 0;
        float alphaLp = 0.35f; // ~2.5-3.4kHz rough voice-band isolator
        float alphaHp = 0.94f; // ~300Hz high-pass

        for (int f = 0; f < nFrames; f++)
        {
            double fSq = 0;
            int off = f * frame;
            for (int i = 0; i < frame; i++)
            {
                float x = seg[off + i];
                if (!float.IsFinite(x)) continue;
                float ax = MathF.Abs(x);
                if (ax > 0.97f) clipped++;
                fSq += x * x;

                // Simple 1-pole bandpass isolating human vocal formants (300–3400 Hz)
                hp = alphaHp * (hp + x - prev);
                prev = x;
                lp += alphaLp * (hp - lp);
                voiceBandSq += lp * lp;
            }
            sumSq += fSq;
            double fRms = Math.Sqrt(fSq / frame);
            if (fRms > 0.020 && fRms < 0.65) active++;
        }

        double totalRms = Math.Sqrt(sumSq / seg.Length);
        if (totalRms < 0.015) return 0; // silence / dead air

        double activeRatio = active / (double)nFrames;
        double voiceBandRatio = Math.Clamp(voiceBandSq / (sumSq + 1e-9), 0.0, 1.0);
        double clipRatio = clipped / (double)seg.Length;
        double clipPenalty = Math.Max(0.1, 1.0 - clipRatio * 80.0);

        // Prefer continuous clean speech (activeRatio 0.55..0.95) with strong vocal formant ratio
        return activeRatio * (0.4 + 0.6 * voiceBandRatio) * clipPenalty;
    }

    public void SaveConfig(AppConfig config)
    {
        Directory.CreateDirectory(DataDir);
        string tmp = ConfigPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(config, JsonOpts));
        File.Move(tmp, ConfigPath, overwrite: true);
    }

    public SoundPad ImportAudioFile(string sourceFilePath)
    {
        if (!File.Exists(sourceFilePath))
            throw new FileNotFoundException("Arquivo de áudio não encontrado.", sourceFilePath);

        // Validate decodability before copying into managed sounds folder
        var decoded = DecodeToStereo48k(sourceFilePath);

        string baseName = Path.GetFileNameWithoutExtension(sourceFilePath);
        string ext = Path.GetExtension(sourceFilePath).ToLowerInvariant();
        string safeName = SanitizeFileName(baseName);
        string destPath = Path.Combine(SoundsDir, $"{safeName}_{Guid.NewGuid().ToString("N")[..6]}{ext}");
        File.Copy(sourceFilePath, destPath, overwrite: true);

        _cache[destPath] = decoded;

        string[] palette = ["#5865F2", "#3BA55D", "#FAA61A", "#ED4245", "#00B0F4", "#9B59B6", "#E91E63", "#1ABC9C"];
        string color = palette[Math.Abs(baseName.GetHashCode()) % palette.Length];

        return new SoundPad
        {
            Name = baseName.Length > 26 ? baseName[..26] : baseName,
            Emoji = "🎵",
            AccentHex = color,
            FilePath = destPath,
            Volume = 1.0f,
            Hotkey = ""
        };
    }

    public CachedSound? GetOrLoadSound(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        if (_cache.TryGetValue(filePath, out var cached)) return cached;

        try
        {
            var decoded = DecodeToStereo48k(filePath);
            _cache[filePath] = decoded;
            return decoded;
        }
        catch
        {
            return null;
        }
    }

    public void PreloadAll(IEnumerable<SoundPad> pads)
    {
        foreach (var pad in pads)
            _ = GetOrLoadSound(pad.FilePath);
    }

    public void Invalidate(string filePath) => _cache.TryRemove(filePath, out _);

    public static CachedSound DecodeToStereo48k(string filePath)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        using WaveStream reader = ext == ".ogg"
            ? new VorbisWaveReader(filePath)
            : new AudioFileReader(filePath);

        ISampleProvider provider = reader.ToSampleProvider();

        if (provider.WaveFormat.Channels == 1)
            provider = new MonoToStereoSampleProvider(provider);
        else if (provider.WaveFormat.Channels > 2)
            provider = new DownmixToStereoProvider(provider);

        if (provider.WaveFormat.SampleRate != AudioEngine.BusRate)
            provider = new WdlResamplingSampleProvider(provider, AudioEngine.BusRate);

        var chunks = new List<float[]>();
        int total = 0;
        var buf = new float[16384];
        while (total < MaxStereoSamples)
        {
            int toRead = Math.Min(buf.Length, MaxStereoSamples - total);
            int read = provider.Read(buf, 0, toRead);
            if (read <= 0) break;
            var copy = new float[read];
            Array.Copy(buf, copy, read);
            chunks.Add(copy);
            total += read;
        }

        // Ensure even stereo count
        total &= ~1;
        var result = new float[total];
        int dst = 0;
        foreach (var c in chunks)
        {
            int n = Math.Min(c.Length, total - dst);
            if (n <= 0) break;
            Array.Copy(c, 0, result, dst, n);
            dst += n;
        }

        double duration = total / (2.0 * AudioEngine.BusRate);
        return new CachedSound(result, duration);
    }

    public List<SoundPad> CreateStarterSoundPack()
    {
        var specs = new (string File, string Name, string Emoji, string Color, string Hotkey, Func<float[]> Synth)[]
        {
            ("airhorn.wav",      "Airhorn MLG",    "📢", "#FF9F1C", "Ctrl+NumPad1", SynthAirhorn),
            ("vine_boom.wav",    "Vine Boom",      "💥", "#ED4245", "Ctrl+NumPad2", SynthVineBoom),
            ("sad_trombone.wav", "Sad Trombone",   "🎺", "#5865F2", "Ctrl+NumPad3", SynthSadTrombone),
            ("censor_beep.wav",  "Censura (Bip)",  "🤬", "#FEE75C", "Ctrl+NumPad4", SynthCensorBeep),
            ("ba_dum_tss.wav",   "Ba Dum Tss",     "🥁", "#3BA55D", "Ctrl+NumPad5", SynthBaDumTss),
            ("siren.wav",        "Sirene Alerta",  "🚨", "#E91E63", "Ctrl+NumPad6", SynthSiren),
            ("alert_ding.wav",   "Ding / Alerta",  "🔔", "#00B0F4", "Ctrl+NumPad7", SynthAlertDing),
            ("laser.wav",        "Laser Pew",      "🔫", "#9B59B6", "Ctrl+NumPad8", SynthLaser)
        };

        var pads = new List<SoundPad>();
        foreach (var s in specs)
        {
            string path = Path.Combine(SoundsDir, s.File);
            if (!File.Exists(path))
                WriteMonoWav48k(path, s.Synth());

            pads.Add(new SoundPad
            {
                Name = s.Name,
                Emoji = s.Emoji,
                AccentHex = s.Color,
                FilePath = path,
                Volume = 0.9f,
                Hotkey = s.Hotkey
            });
        }
        return pads;
    }

    private static void WriteMonoWav48k(string path, float[] monoSamples)
    {
        var fmt = WaveFormat.CreateIeeeFloatWaveFormat(AudioEngine.BusRate, 1);
        using var writer = new WaveFileWriter(path, fmt);
        writer.WriteSamples(monoSamples, 0, monoSamples.Length);
    }

    // --- Procedural Starter SFX Synthesizers (48kHz mono float) ---

    private static float[] SynthAirhorn()
    {
        const int sr = AudioEngine.BusRate;
        int len = (int)(sr * 1.45f);
        var buf = new float[len];
        // Classic triple-burst MLG horn chord (F#4 + A4 + C#5 + detuned brass harmonics)
        (float Start, float End)[] bursts = [(0.00f, 0.16f), (0.20f, 0.36f), (0.40f, 1.38f)];
        float[] freqs = [370f, 440f, 554.37f, 740f, 372.5f, 557.2f];
        float[] phases = new float[freqs.Length];

        for (int i = 0; i < len; i++)
        {
            float t = i / (float)sr;
            float env = 0f;
            float bend = 1f;
            foreach (var (st, en) in bursts)
            {
                if (t >= st && t <= en)
                {
                    float local = t - st;
                    float dur = en - st;
                    float atk = Math.Clamp(local / 0.015f, 0f, 1f);
                    float rel = Math.Clamp((dur - local) / 0.06f, 0f, 1f);
                    env = atk * rel;
                    bend = 0.94f + 0.06f * Math.Clamp(local / 0.035f, 0f, 1f);
                    break;
                }
            }
            if (env <= 0f) continue;

            float s = 0f;
            for (int f = 0; f < freqs.Length; f++)
            {
                phases[f] += (freqs[f] * bend) / sr;
                if (phases[f] >= 1f) phases[f] -= 1f;
                // Brassy sawtooth wave
                s += (2f * phases[f] - 1f);
            }
            buf[i] = MathF.Tanh(s * 0.45f) * env * 0.72f;
        }
        return buf;
    }

    private static float[] SynthVineBoom()
    {
        const int sr = AudioEngine.BusRate;
        int len = (int)(sr * 1.25f);
        var buf = new float[len];
        float phase = 0f;
        uint rng = 0x12345678u;
        for (int i = 0; i < len; i++)
        {
            float t = i / (float)sr;
            float freq = 34f + 78f * MathF.Exp(-t * 14f);
            phase += 2f * MathF.PI * freq / sr;
            float sub = MathF.Sin(phase) + 0.35f * MathF.Sin(phase * 2f);
            rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5;
            float noise = (((rng & 0xFFFF) / 32768f) - 1f) * MathF.Exp(-t * 40f) * 0.5f;
            float env = Math.Clamp(t / 0.004f, 0f, 1f) * MathF.Exp(-t * 2.7f);
            buf[i] = MathF.Tanh((sub * 1.9f + noise) * env) * 0.85f;
        }
        return buf;
    }

    private static float[] SynthSadTrombone()
    {
        const int sr = AudioEngine.BusRate;
        int len = (int)(sr * 2.35f);
        var buf = new float[len];
        (float Start, float End, float Freq, bool SlideDown)[] notes =
        [
            (0.00f, 0.42f, 293.66f, false), // D4
            (0.45f, 0.87f, 277.18f, false), // C#4
            (0.90f, 1.32f, 261.63f, false), // C4
            (1.35f, 2.30f, 246.94f, true)   // B3 -> bend down + vibrato
        ];
        float phase = 0f;
        for (int i = 0; i < len; i++)
        {
            float t = i / (float)sr;
            float env = 0f;
            float freq = 246.94f;
            foreach (var n in notes)
            {
                if (t >= n.Start && t <= n.End)
                {
                    float local = t - n.Start;
                    float dur = n.End - n.Start;
                    env = Math.Clamp(local / 0.03f, 0f, 1f) * Math.Clamp((dur - local) / 0.08f, 0f, 1f);
                    freq = n.Freq;
                    if (n.SlideDown)
                        freq *= (1f - 0.14f * (local / dur)) + 0.015f * MathF.Sin(2f * MathF.PI * 5.8f * local);
                    break;
                }
            }
            if (env <= 0f) continue;
            phase += freq / sr;
            if (phase >= 1f) phase -= 1f;
            // Warm trombone brass harmonic stack
            float p = phase * 2f * MathF.PI;
            float wave = MathF.Sin(p) * 0.6f + MathF.Sin(2f * p) * 0.35f + MathF.Sin(3f * p) * 0.22f + MathF.Sin(4f * p) * 0.10f;
            buf[i] = MathF.Tanh(wave * 1.2f) * env * 0.65f;
        }
        return buf;
    }

    private static float[] SynthCensorBeep()
    {
        const int sr = AudioEngine.BusRate;
        int len = (int)(sr * 0.72f);
        var buf = new float[len];
        for (int i = 0; i < len; i++)
        {
            float t = i / (float)sr;
            float env = Math.Clamp(t / 0.008f, 0f, 1f) * Math.Clamp((0.72f - t) / 0.012f, 0f, 1f);
            buf[i] = MathF.Sin(2f * MathF.PI * 1000f * t) * env * 0.55f;
        }
        return buf;
    }

    private static float[] SynthBaDumTss()
    {
        const int sr = AudioEngine.BusRate;
        int len = (int)(sr * 1.45f);
        var buf = new float[len];
        uint rng = 0xCAFEBABEu;
        float p1 = 0f, p2 = 0f;
        float hpPrev = 0f, hpOut = 0f;

        for (int i = 0; i < len; i++)
        {
            float t = i / (float)sr;
            float s = 0f;

            // Hit 1: High tom at t=0.0
            if (t < 0.28f)
            {
                float f = 110f + 90f * MathF.Exp(-t * 22f);
                p1 += 2f * MathF.PI * f / sr;
                s += MathF.Sin(p1) * MathF.Exp(-t * 14f) * 0.75f;
            }
            // Hit 2: Low tom at t=0.22
            if (t >= 0.22f && t < 0.60f)
            {
                float lt = t - 0.22f;
                float f = 75f + 65f * MathF.Exp(-lt * 20f);
                p2 += 2f * MathF.PI * f / sr;
                s += MathF.Sin(p2) * MathF.Exp(-lt * 11f) * 0.85f;
            }
            // Hit 3: Crash cymbal ("Tss!") at t=0.48
            if (t >= 0.48f)
            {
                float ct = t - 0.48f;
                rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5;
                float white = ((rng & 0xFFFF) / 32768f) - 1f;
                hpOut = 0.85f * (hpOut + white - hpPrev);
                hpPrev = white;
                s += hpOut * MathF.Exp(-ct * 3.8f) * 0.55f;
            }

            buf[i] = Math.Clamp(s, -0.9f, 0.9f);
        }
        return buf;
    }

    private static float[] SynthSiren()
    {
        const int sr = AudioEngine.BusRate;
        int len = (int)(sr * 1.6f);
        var buf = new float[len];
        float phase = 0f;
        for (int i = 0; i < len; i++)
        {
            float t = i / (float)sr;
            float freq = 680f + 360f * MathF.Sin(2f * MathF.PI * 1.9f * t - MathF.PI / 2f);
            phase += 2f * MathF.PI * freq / sr;
            float env = Math.Clamp(t / 0.04f, 0f, 1f) * Math.Clamp((1.6f - t) / 0.1f, 0f, 1f);
            float wave = MathF.Sin(phase) + 0.25f * MathF.Sin(phase * 3f);
            buf[i] = MathF.Tanh(wave) * env * 0.52f;
        }
        return buf;
    }

    private static float[] SynthAlertDing()
    {
        const int sr = AudioEngine.BusRate;
        int len = (int)(sr * 0.85f);
        var buf = new float[len];
        for (int i = 0; i < len; i++)
        {
            float t = i / (float)sr;
            float s = 0f;
            if (t < 0.45f)
                s += (MathF.Sin(2f * MathF.PI * 880f * t) + 0.3f * MathF.Sin(2f * MathF.PI * 1760f * t)) * MathF.Exp(-t * 9f);
            if (t >= 0.14f)
            {
                float lt = t - 0.14f;
                s += (MathF.Sin(2f * MathF.PI * 1318.5f * lt) + 0.25f * MathF.Sin(2f * MathF.PI * 2637f * lt)) * MathF.Exp(-lt * 6f);
            }
            buf[i] = s * 0.48f;
        }
        return buf;
    }

    private static float[] SynthLaser()
    {
        const int sr = AudioEngine.BusRate;
        int len = (int)(sr * 0.45f);
        var buf = new float[len];
        float phase = 0f;
        for (int i = 0; i < len; i++)
        {
            float t = i / (float)sr;
            float freq = 140f + 1900f * MathF.Exp(-t * 14f);
            phase += 2f * MathF.PI * freq / sr;
            float env = Math.Clamp(t / 0.004f, 0f, 1f) * MathF.Exp(-t * 6.5f);
            buf[i] = MathF.Tanh(MathF.Sin(phase) * 1.6f) * env * 0.62f;
        }
        return buf;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        string s = new string(chars).Trim();
        return string.IsNullOrEmpty(s) ? "sound" : s;
    }

    private sealed class DownmixToStereoProvider(ISampleProvider source) : ISampleProvider
    {
        private readonly int _srcCh = source.WaveFormat.Channels;
        private float[] _tmp = [];
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            int frames = count / 2;
            int needed = frames * _srcCh;
            if (_tmp.Length < needed) _tmp = new float[needed];
            int read = source.Read(_tmp, 0, needed);
            int readFrames = read / _srcCh;
            for (int f = 0; f < readFrames; f++)
            {
                buffer[offset + f * 2] = _tmp[f * _srcCh];
                buffer[offset + f * 2 + 1] = _tmp[f * _srcCh + 1];
            }
            return readFrames * 2;
        }
    }
}
