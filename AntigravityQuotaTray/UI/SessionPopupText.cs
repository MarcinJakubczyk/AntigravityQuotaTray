using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;

namespace AntigravityQuotaTray.UI;

[Flags]
internal enum QuotaWindows { None = 0, FiveHour = 1, Weekly = 2, Both = FiveHour | Weekly }

internal static class SessionPopupText
{
    public static string Provider(AiProvider provider, bool compact = false) => provider == AiProvider.Antigravity
        ? "Antigravity" : compact ? "Codex" : "OpenAI Codex";

    public static string Model(AiProvider provider, string? model, StringBundle strings) =>
        string.IsNullOrWhiteSpace(model) ? strings.Analytics.UnknownModel :
        provider == AiProvider.Antigravity ? ModelNameFormatter.Parse(model).DisplayName : model;

    public static string Number(long amount, StringBundle strings) => amount.ToString("N0", Culture(strings));

    public static string CompactTokens(long amount, StringBundle strings)
    {
        var culture = Culture(strings);
        var polish = strings.NumberLocale == "pl-PL";
        if (amount >= 999_500)
        {
            return (amount / 1_000_000d).ToString("0.#", culture) + (polish ? " mln" : "M");
        }

        return amount >= 1_000
            ? (amount / 1_000d).ToString(amount >= 10_000 ? "0" : "0.#", culture) + (polish ? " tys." : "K")
            : Number(amount, strings);
    }

    public static ToolTip Tooltip(string text) => new()
    {
        Content = new TextBlock { MaxWidth = 290, TextWrapping = TextWrapping.Wrap, Text = text }
    };

    public static string Share(double fraction, StringBundle strings) => Percent(100 * fraction, strings);

    public static string FiveHour(double amount, StringBundle strings) => $"{QuotaPercent(amount, strings)} 5h";

    public static QuotaWindows Windows(QuotaSnapshot? snapshot, AiProvider provider)
    {
        var (fiveHour, weekly) = snapshot?.GetBuckets(provider == AiProvider.Codex
            ? PrimaryQuotaSource.OpenAiCodex : PrimaryQuotaSource.AntigravityGemini) ?? default;
        return (fiveHour is null ? QuotaWindows.None : QuotaWindows.FiveHour) |
            (weekly is null ? QuotaWindows.None : QuotaWindows.Weekly);
    }

    public static string Cost(QuotaCost cost, StringBundle strings, QuotaWindows windows = QuotaWindows.Both,
        bool compact = false, string prefix = "")
    {
        var fiveHour = windows.HasFlag(QuotaWindows.FiveHour) ? prefix + FiveHour(cost.FiveHourPercent, strings) : "";
        var weekly = windows.HasFlag(QuotaWindows.Weekly)
            ? $"{prefix}{QuotaPercent(cost.WeeklyPercent, strings)} {strings.Analytics.Weekly}" : "";
        return fiveHour.Length == 0 ? weekly : compact || weekly.Length == 0 ? fiveHour : $"{fiveHour} / {weekly}";
    }

    public static QuotaWindows CostWindows(QuotaWindows windows, QuotaWeights? weights, QuotaCost cost,
        PrepaidCreditCost prepaid)
    {
        windows = ChargedWindows(windows, weights);
        return prepaid.HasUsage
            ? windows & ((cost.FiveHourPercent > 0 ? QuotaWindows.FiveHour : QuotaWindows.None) |
                (cost.WeeklyPercent > 0 ? QuotaWindows.Weekly : QuotaWindows.None))
            : windows;
    }

    public static string CostSummary(QuotaCost cost, PrepaidCreditCost prepaid, StringBundle strings,
        QuotaWindows windows, string prefix, bool prepaidFirst = false)
    {
        var quota = Cost(cost, strings, windows, compact: true, prefix: prefix);
        if (!prepaid.HasUsage)
        {
            return quota;
        }

        var money = PrepaidMoney(prepaid.Credits, strings);
        if (quota.Length == 0)
        {
            return money;
        }

        return prepaidFirst ? $"{money} + {quota}" : $"{quota} + {money}";
    }

    internal const double UsdPerCredit = 0.01;
    internal const double PlnPerCredit = 0.049;

    public static string PrepaidMoney(double credits, StringBundle strings, string prefix = "~")
    {
        var culture = Culture(strings);
        var polish = strings.NumberLocale == "pl-PL";
        var amount = credits * (polish ? PlnPerCredit : UsdPerCredit);
        if (polish)
        {
            return amount is > 0 and < 0.01
                ? $"{prefix}<{0.01.ToString("0.00", culture)} zł"
                : $"{prefix}{amount.ToString("0.00", culture)} zł";
        }

        return amount is > 0 and < 0.01
            ? $"{prefix}<${0.01.ToString("0.00", culture)}"
            : $"{prefix}${amount.ToString("0.00", culture)}";
    }

    public static string PrepaidCreditsLabel(double credits, StringBundle strings, bool observed)
    {
        var culture = Culture(strings);
        var formatted = credits is > 0 and < 1
            ? "<1"
            : credits.ToString(credits < 10 ? "0.#" : "N0", culture);
        var prefix = observed ? "" : "~";
        return strings.NumberLocale == "pl-PL"
            ? $"{prefix}{formatted} kr."
            : $"{prefix}{formatted} credits";
    }

    public static string PrepaidTooltip(PrepaidCreditCost cost, StringBundle strings)
    {
        var creditsLabel = PrepaidCreditsLabel(cost.Credits, strings, cost.IsFullyObserved);
        return strings.NumberLocale == "pl-PL"
            ? (cost.IsFullyObserved
                ? $"Zaobserwowane zużycie kredytów przedpłaconych ({creditsLabel})"
                : $"Szacowane zużycie kredytów przedpłaconych ({creditsLabel})")
            : (cost.IsFullyObserved
                ? $"Observed prepaid AI credits cost ({creditsLabel})"
                : $"Estimated prepaid AI credits cost ({creditsLabel})");
    }

    public static string Evidence(StringBundle strings, double observed, double total) => observed <= 0
        ? strings.Analytics.Estimated
        : observed >= total - 1e-8 ? strings.Analytics.Observed
        : $"{strings.Analytics.Observed} / {strings.Analytics.Estimated}";

    public static IEnumerable<QuotaWindows> IndividualWindows(QuotaWindows windows) =>
        new[] { QuotaWindows.FiveHour, QuotaWindows.Weekly }.Where(window => windows.HasFlag(window));

    public static QuotaWindows ChargedWindows(QuotaWindows windows, QuotaWeights? weights) => weights is { } current
        ? windows & ((current.FiveHour > 0 ? QuotaWindows.FiveHour : QuotaWindows.None) |
            (current.Weekly > 0 ? QuotaWindows.Weekly : QuotaWindows.None))
        : windows;

    public static double Weight(QuotaWeights? weights, QuotaWindows window, double total) => weights is { } current
        ? window == QuotaWindows.FiveHour ? current.FiveHour : current.Weekly
        : total;

    public static string Scope(StringBundle strings, bool request, bool currentWindow)
    {
        if (currentWindow)
        {
            return strings.NumberLocale == "pl-PL"
                ? "Zużycie w bieżącym oknie limitu do ostatniego odczytu Codex"
                : "Usage in the current quota window through the latest Codex reading";
        }

        return Scope(strings, request);
    }

    public static string Scope(StringBundle strings, bool request) => (strings.NumberLocale == "pl-PL", request) switch
    {
        (true, true) => "Udział zapytania w pojemności limitu",
        (true, false) => "Łączny udział wszystkich tur czatu w pojemności jednego okna limitu",
        (false, true) => "Share of quota capacity used by this request",
        _ => "Combined usage of all turns in this chat as a share of one quota window"
    };

    internal static string Percent(double amount, StringBundle strings) => amount is > 0 and < 0.01
        ? "<" + 0.01.ToString("0.00", Culture(strings)) + "%"
        : amount.ToString(amount is > 0 and < 0.1 ? "0.##" : "0.#", Culture(strings)) + "%";

    private static string QuotaPercent(double amount, StringBundle strings)
    {
        var culture = Culture(strings);
        const double minimumPercent = 0.001;
        if (amount is > 0 and < minimumPercent)
        {
            return "<" + minimumPercent.ToString("0.000", culture) + "%";
        }

        var format = amount switch
        {
            > 0 and < 0.1 => "0.###",
            >= 0.1 and < 1 => "0.##",
            _ => "0.#"
        };
        return amount.ToString(format, culture) + "%";
    }

    public static CultureInfo Culture(StringBundle strings) => CultureInfo.GetCultureInfo(strings.NumberLocale);

    public static string Format(StringBundle strings, string format, object value) =>
        string.Format(Culture(strings), format, value);

    public static string Prompt(SessionPrompt prompt, StringBundle strings)
    {
        var text = prompt.Text.Trim();
        if (text.Length == 0)
        {
            return strings.Analytics.NoPrompt;
        }

        var lineBreak = text.AsSpan().IndexOfAny('\r', '\n');
        var length = Math.Min(160, lineBreak < 0 ? text.Length : lineBreak);
        if (char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return length == text.Length ? text : text[..length].TrimEnd() + "…";
    }

    public static string PromptTooltipPreview(SessionPrompt prompt, StringBundle strings)
    {
        const int maxLength = 200;
        var preview = string.Join(" ", prompt.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (preview.Length == 0)
        {
            return strings.Analytics.NoPrompt;
        }

        if (preview.Length <= maxLength)
        {
            return preview;
        }

        var length = maxLength - 1;
        if (char.IsHighSurrogate(preview[length - 1]))
        {
            length--;
        }

        return preview[..length].TrimEnd() + "…";
    }
}
