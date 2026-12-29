using System.Net.Http;
using System.Text.Json;

namespace VoxDeck;

public sealed class SupportConfig
{
    public bool Enabled { get; set; } = true;
    public string Title { get; set; } = "Curtiu o BananaDesk? Paga um café pro dev! ☕🍌";
    public string Subtitle { get; set; } =
        "Tipo o WinRAR: o BananaDesk é 100% gratuito para sempre e você pode fechar esta janela e continuar usando TUDO sem pagar nada.\n\n" +
        "Se o app te rendeu boas risadas no Discord com a galera, qualquer doação voluntária ajuda a manter o projeto vivo e cheio de atualizações!";
    public string PixKey { get; set; } = "";
    public string PixLabel { get; set; } = "Chave Pix (Copia e Cola)";
    public string DonateUrl { get; set; } = "https://marcosvino.github.io/BananaDesk/#apoiar";
    public string DonateButtonLabel { get; set; } = "💛 Apoiar o BananaDesk";
    public int RemindAfterLaunches { get; set; } = 3;
    public int RemindEveryDays { get; set; } = 5;
}

/// <summary>
/// Polite WinRAR-style donation reminder:
/// - 100% free forever, zero locked features, zero countdown nagging
/// - Pulls remote site/support.json so Pix/donation link can be updated anytime without a new .exe!
/// </summary>
public static class SupportManager
{
    private const string PagesSupportUrl = "https://marcosvino.github.io/BananaDesk/support.json";
    private const string RawSupportUrl = "https://raw.githubusercontent.com/MarcosVino/BananaDesk/main/site/support.json";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    static SupportManager()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd($"BananaDesk/{AppUpdater.CurrentVersion}");
    }

    public static async Task<SupportConfig> FetchConfigAsync(CancellationToken ct = default)
    {
        foreach (string url in new[] { PagesSupportUrl, RawSupportUrl })
        {
            try
            {
                string json = await Http.GetStringAsync(url, ct).ConfigureAwait(false);
                var parsed = JsonSerializer.Deserialize<SupportConfig>(json, JsonOpts);
                if (parsed != null) return parsed;
            }
            catch { }
        }
        return new SupportConfig();
    }

    public static bool ShouldShowPeriodicReminder(AppConfig appConfig, SupportConfig support, DateTime utcNow)
    {
        if (!support.Enabled) return false;
        int minLaunches = Math.Max(2, support.RemindAfterLaunches);
        if (appConfig.LaunchCount < minLaunches) return false;

        int cooldownDays = appConfig.IsSupporter ? 90 : Math.Max(2, support.RemindEveryDays);
        if (!string.IsNullOrWhiteSpace(appConfig.LastSupportPromptUtc) &&
            DateTime.TryParse(appConfig.LastSupportPromptUtc, out var lastUtc))
        {
            if ((utcNow - lastUtc.ToUniversalTime()).TotalDays < cooldownDays)
                return false;
        }
        return true;
    }
}
