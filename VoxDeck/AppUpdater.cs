using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace VoxDeck;

public sealed record UpdateCheckResult(
    bool Available,
    string CurrentVersion,
    string LatestVersion,
    string DownloadUrl,
    string Sha256,
    string Notes);

/// <summary>
/// Official BananaLab-style GitHub Releases auto-updater for BananaDesk.
/// Checks GitHub /releases/latest redirect (zero API rate-limit) + version.json (notes & SHA-256),
/// verifies SHA-256, swaps running BananaDesk.exe atomically (.old), and restarts seamlessly.
/// </summary>
public static class AppUpdater
{
    public const string CurrentVersion = "1.0.2";
    public const string RepoOwner = "MarcosVino";
    public const string RepoName = "BananaDesk";
    public const string ReleasesLatestUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/latest";
    public const string ReleaseManifestUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/latest/download/version.json";
    public const string ManifestUrl = $"https://raw.githubusercontent.com/{RepoOwner}/{RepoName}/main/version.json";
    private const string TrustedPrefix = $"https://github.com/{RepoOwner}/{RepoName}/releases/download/";

    private static readonly HttpClient Http = CreateHttpClient(allowRedirect: true);
    private static readonly HttpClient HttpNoRedirect = CreateHttpClient(allowRedirect: false);

    private static HttpClient CreateHttpClient(bool allowRedirect)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = allowRedirect };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"BananaDesk-Updater/{CurrentVersion}");
        return client;
    }

    public static void CleanupOldBinary()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            TryDelete(exe + ".old");
            TryDelete(exe + ".new");
        }
        catch { }
    }

    public static bool IsTrustedDownloadUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url)
        && url.StartsWith(TrustedPrefix, StringComparison.OrdinalIgnoreCase)
        && !url.Contains("..", StringComparison.Ordinal)
        && url.EndsWith("/BananaDesk.exe", StringComparison.OrdinalIgnoreCase);

    public static bool IsNewerVersion(string remote, string local)
    {
        var r = ParseVersion(remote);
        var l = ParseVersion(local);
        for (int i = 0; i < 3; i++)
        {
            if (r[i] != l[i]) return r[i] > l[i];
        }
        return false;
    }

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        string bestVer = "";
        string bestUrl = "";
        string bestSha = "";
        string bestNotes = "";

        void Consider(string rawVer, string url, string sha, string notes)
        {
            string v = rawVer.Trim().TrimStart('v', 'V');
            if (string.IsNullOrEmpty(v) || !IsTrustedDownloadUrl(url)) return;
            if (string.IsNullOrEmpty(bestVer) || IsNewerVersion(v, bestVer))
            {
                bestVer = v;
                bestUrl = url;
                bestSha = sha.Trim().ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(notes)) bestNotes = notes.Trim();
            }
            else if (string.Equals(v, bestVer, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(sha)) bestSha = sha.Trim().ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(notes)) bestNotes = notes.Trim();
            }
        }

        // 1. Live GitHub /releases/latest redirect (zero API quota, always fresh)
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, ReleasesLatestUrl);
            using var resp = await HttpNoRedirect.SendAsync(req, ct).ConfigureAwait(false);
            string? loc = resp.Headers.Location?.ToString();
            if (!string.IsNullOrEmpty(loc))
            {
                int idx = loc.LastIndexOf("/tag/", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    string tag = loc[(idx + 5)..].Trim('/');
                    if (!string.IsNullOrEmpty(tag))
                        Consider(tag, $"{TrustedPrefix}{tag}/BananaDesk.exe", "", "");
                }
            }
        }
        catch { }

        // 2. Official version.json manifest (prefer Release asset so CI-built SHA-256 always matches 100%)
        foreach (string mUrl in new[] { ReleaseManifestUrl, ManifestUrl })
        {
            try
            {
                string json = await Http.GetStringAsync(mUrl, ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                string v = root.TryGetProperty("version", out var ve) ? ve.GetString() ?? "" : "";
                string u = root.TryGetProperty("url", out var ue) ? ue.GetString() ?? "" : "";
                string s = root.TryGetProperty("sha256", out var se) ? se.GetString() ?? "" : "";
                string n = root.TryGetProperty("notes", out var ne) ? ne.GetString() ?? "" : "";
                Consider(v, u, s, n);
            }
            catch { }
        }

        bool avail = !string.IsNullOrEmpty(bestVer) && IsNewerVersion(bestVer, CurrentVersion);
        return new UpdateCheckResult(avail, CurrentVersion, bestVer, bestUrl, bestSha, bestNotes);
    }

    public static async Task<(bool Ok, string Error)> DownloadAndApplyUpdateAsync(
        UpdateCheckResult info,
        bool startInTray,
        Action<int>? onProgress = null,
        CancellationToken ct = default)
    {
        if (!info.Available || !IsTrustedDownloadUrl(info.DownloadUrl))
            return (false, "URL de atualização inválida ou não confiável.");

        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            return (false, "Não foi possível localizar o executável atual.");

        // Guard against running via `dotnet.exe` in dev mode
        if (Path.GetFileName(exePath).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return (false, "Auto-atualização disponível apenas no BananaDesk.exe compilado.");

        string newPath = exePath + ".new";
        string oldPath = exePath + ".old";

        try
        {
            using var resp = await Http.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? -1;

            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = File.Create(newPath))
            {
                var buf = new byte[32768];
                long done = 0;
                int read;
                while ((read = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                    done += read;
                    if (total > 0) onProgress?.Invoke((int)Math.Clamp(done * 100 / total, 0, 99));
                }
            }

            // Verify SHA-256 when manifest provides checksum
            if (!string.IsNullOrWhiteSpace(info.Sha256))
            {
                string actualSha = await ComputeFileSha256Async(newPath, ct).ConfigureAwait(false);
                if (!actualSha.Equals(info.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(newPath);
                    return (false, "Falha na verificação de segurança (SHA-256 diferente). Atualização cancelada.");
                }
            }

            onProgress?.Invoke(100);

            // Atomic swap: Windows allows renaming a currently running .exe!
            TryDelete(oldPath);
            File.Move(exePath, oldPath);
            try
            {
                File.Move(newPath, exePath);
            }
            catch
            {
                try { File.Move(oldPath, exePath); } catch { }
                throw;
            }

            // Launch updated binary cleanly
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = startInTray ? "--tray" : "",
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? "",
                UseShellExecute = true
            });
            return (true, "");
        }
        catch (Exception ex)
        {
            TryDelete(newPath);
            return (false, $"Erro ao aplicar atualização: {ex.Message}");
        }
    }

    private static async Task<string> ComputeFileSha256Async(string path, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        byte[] hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static int[] ParseVersion(string v)
    {
        var parts = v.Trim().TrimStart('v', 'V').Split('.');
        int[] res = [0, 0, 0];
        for (int i = 0; i < Math.Min(3, parts.Length); i++)
        {
            string digits = new(parts[i].TakeWhile(char.IsDigit).ToArray());
            if (int.TryParse(digits, out int n)) res[i] = n;
        }
        return res;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
