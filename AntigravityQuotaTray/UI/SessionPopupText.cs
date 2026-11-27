using System.Globalization;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;

namespace AntigravityQuotaTray.UI;

internal static class SessionPopupText
{
    public static string Provider(AiProvider provider, bool compact = false) => provider == AiProvider.Antigravity
        ? "Antigravity" : compact ? "Codex" : "OpenAI Codex";

    public static string Model(AiProvider provider, string? model, StringBundle strings) =>
        string.IsNullOrWhiteSpace(model) ? strings.Analytics.UnknownModel :
        provider == AiProvider.Antigravity ? ModelNameFormatter.Parse(model).DisplayName : model;

    public static string Number(long amount, StringBundle strings) => amount.ToString("N0", Culture(strings));

    public static string Share(double fraction, StringBundle strings) => Percent(100 * fraction, strings);

    public static string FiveHour(double amount, StringBundle strings) => $"{Percent(amount, strings)} 5h";

    public static string Cost(QuotaCost cost, StringBundle strings) =>
        $"{FiveHour(cost.FiveHourPercent, strings)} / {Percent(cost.WeeklyPercent, strings)} {strings.Analytics.Weekly}";

    private static string Percent(double amount, StringBundle strings) =>
        amount.ToString(amount is > 0 and < 0.1 ? "0.##" : "0.#", Culture(strings)) + "%";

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
}
