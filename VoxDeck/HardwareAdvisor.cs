using System.Diagnostics;

namespace VoxDeck;

public enum HardwareTier { CpuOnly, LowGpu, MidGpu, HighGpu }

public sealed record HardwareProfile(
    string GpuName,
    int VramMb,
    bool HasNvidiaCuda,
    int TotalRamGb,
    HardwareTier Tier)
{
    public string RecommendedMode => Tier switch
    {
        HardwareTier.HighGpu => "ultra",
        HardwareTier.MidGpu => "hd",
        _ => "fast"
    };

    public string SummaryBadge => HasNvidiaCuda && VramMb > 0
        ? $"GPU: {GpuName} ({VramMb / 1024.0:0.#} GB VRAM) • RAM: {TotalRamGb} GB"
        : $"GPU: {GpuName} (Sem CUDA NVIDIA) • RAM: {TotalRamGb} GB";

    public (bool IsHeavy, bool IsCritical, string Message) EvaluateAiConfig(string mode, int steps, float promptSec)
    {
        if (!HasNvidiaCuda)
        {
            return (true, true,
                "⚠️ Nenhuma GPU NVIDIA CUDA detectada — a IA ao vivo vai rodar na CPU e pode travar jogos/Discord. Recomendamos o modo offline (Clonar Frase → Soundboard).");
        }

        double estVramGb = mode switch
        {
            "ultra" => 1.9,
            "hd" => 1.25,
            _ => 0.70
        };

        if (VramMb > 0 && VramMb < 4096)
        {
            return (true, true,
                $"⚠️ Sua GPU tem pouca VRAM ({VramMb / 1024.0:0.#} GB). Usar {mode.ToUpper()} (~{estVramGb:0.#} GB) pode causar quedas fortes de FPS ou travamentos em jogos.");
        }

        if (mode == "ultra" && (VramMb < 6144 || steps >= 12 || promptSec >= 10f))
        {
            return (true, false,
                $"⚠️ Configuração pesada (~{estVramGb:0.#} GB VRAM, {steps} passos) — pode reduzir FPS ou causar engasgos em jogos pesados.");
        }

        if (mode == "ultra")
        {
            return (true, false,
                $"⚡ Modo Ultra 44k usa ~{estVramGb:0.#} GB de VRAM da GPU. Em jogos pesados, prefira HD 22k ou Rápido se notar queda de FPS.");
        }

        if (steps >= 14 || promptSec >= 12f)
        {
            return (true, false,
                $"⚠️ {steps} passos / {promptSec:0}s de prompt aumentam o uso da GPU e o atraso da voz ao vivo.");
        }

        return (false, false, "");
    }
}

public static class HardwareAdvisor
{
    private static HardwareProfile? _cached;

    public static Task<HardwareProfile> DetectAsync()
    {
        if (_cached != null) return Task.FromResult(_cached);
        return Task.Run(() =>
        {
            int ramGb = (int)Math.Max(1, Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024 * 1024)));

            // 1. Try nvidia-smi (fast, accurate VRAM for RTX/GTX GPUs; avoids Win32 4GB uint32 cap)
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "nvidia-smi",
                    Arguments = "--query-gpu=name,memory.total --format=csv,noheader,nounits",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi);
                if (p != null)
                {
                    string output = p.StandardOutput.ReadToEnd().Trim();
                    p.WaitForExit(2500);
                    if (p.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
                    {
                        var firstLine = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0];
                        var parts = firstLine.Split(',');
                        string name = parts[0].Trim();
                        int vram = parts.Length > 1 && int.TryParse(parts[1].Trim(), out int mb) ? mb : 0;
                        var tier = vram >= 6000 ? HardwareTier.HighGpu
                                 : vram >= 3800 ? HardwareTier.MidGpu
                                 : HardwareTier.LowGpu;
                        _cached = new HardwareProfile(name, vram, true, ramGb, tier);
                        return _cached;
                    }
                }
            }
            catch { }

            // 2. Fallback: non-NVIDIA GPU or integrated graphics
            _cached = new HardwareProfile("Vídeo Integrado / AMD", 0, false, ramGb, HardwareTier.CpuOnly);
            return _cached;
        });
    }
}
