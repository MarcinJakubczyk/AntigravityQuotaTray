using System.Globalization;
using System.Text.Json.Serialization;

namespace AntigravityQuotaTray.Models;

public enum QuotaStatus
{
    Unknown,
    Ok,
    Moderate,
    Low
}

public enum TrayIconStyle
{
    NumberWithWeeklyBar,
    DualBars,
    RingGauge
}

public enum ProviderDetectionMode
{
    AutoDetect,
    Enabled,
    Disabled
}

public readonly record struct ProviderAvailability(bool Antigravity, bool Codex)
{
    public PrimaryQuotaSource GetTrayPreference(PrimaryQuotaSource preference) =>
        (Antigravity, Codex, preference) switch
        {
            (false, true, _) => PrimaryQuotaSource.OpenAiCodex,
            (true, false, PrimaryQuotaSource.OpenAiCodex) => PrimaryQuotaSource.Auto,
            _ => preference
        };

    public bool HasSeparateCodexTrayIcon(AppSettings settings) =>
        Antigravity && Codex && settings.ShowCodexTrayIcon;

    public PrimaryQuotaSource ResolveTraySource(AppSettings settings, QuotaSnapshot? snapshot)
    {
        if (HasSeparateCodexTrayIcon(settings))
        {
            return settings.PrimaryQuotaSource switch
            {
                PrimaryQuotaSource.AntigravityGemini => PrimaryQuotaSource.AntigravityGemini,
                PrimaryQuotaSource.AntigravityClaude => PrimaryQuotaSource.AntigravityClaude,
                _ when snapshot is { Gemini5h: null, GeminiWeekly: null } &&
                       (snapshot.Claude5h is not null || snapshot.ClaudeWeekly is not null) =>
                    PrimaryQuotaSource.AntigravityClaude,
                _ => PrimaryQuotaSource.AntigravityGemini
            };
        }

        var preference = GetTrayPreference(settings.PrimaryQuotaSource);
        return snapshot?.ResolvePrimarySource(preference) ??
            (preference == PrimaryQuotaSource.Auto ? PrimaryQuotaSource.AntigravityGemini : preference);
    }
}

public enum PrimaryQuotaSource
{
    Auto,
    AntigravityGemini,
    AntigravityClaude,
    OpenAiCodex
}

public enum AppLanguage
{
    En,
    Pl
}

public sealed record QuotaBucket(
    string ModelGroup,
    string LimitType,
    string Window,
    double RemainingFraction,
    int RemainingPercent,
    QuotaStatus Status,
    DateTimeOffset ResetUtc)
{
    public bool HasResetTime => ResetUtc > DateTimeOffset.UnixEpoch;

    public bool IsResetDue(DateTimeOffset nowUtc) => HasResetTime && ResetUtc <= nowUtc;

    internal static QuotaBucket? AfterCodexReset(QuotaBucket? bucket, DateTimeOffset nowUtc) =>
        bucket is not null && bucket.IsResetDue(nowUtc)
            ? bucket with { RemainingFraction = 1, RemainingPercent = 100, Status = QuotaStatus.Ok,
                ResetUtc = DateTimeOffset.UnixEpoch }
            : bucket;

    public string ResetLocalText
    {
        get
        {
            if (!HasResetTime)
            {
                return "-";
            }

            var local = ResetUtc.ToLocalTime();
            var today = DateTimeOffset.Now.Date;
            return local.Date == today
                ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
                : local.ToString("dd.MM HH:mm", CultureInfo.InvariantCulture);
        }
    }

    public string FormatResetIn(DateTimeOffset nowUtc, AppLanguage language = AppLanguage.En)
    {
        if (!HasResetTime)
        {
            return "-";
        }

        var delta = ResetUtc.ToUniversalTime() - nowUtc.ToUniversalTime();
        if (delta.TotalSeconds <= 0)
        {
            return language == AppLanguage.Pl ? "teraz" : "now";
        }

        if (delta.Days > 0)
        {
            return $"{delta.Days}d {delta.Hours}h";
        }

        if (delta.Hours > 0)
        {
            return $"{delta.Hours}h {delta.Minutes}m";
        }

        return $"{Math.Max(1, delta.Minutes)}m";
    }

    public TimeSpan? GetWindowDuration()
    {
        if (Window.Equals("5h", StringComparison.OrdinalIgnoreCase))
        {
            return TimeSpan.FromHours(5);
        }

        if (Window.Equals("weekly", StringComparison.OrdinalIgnoreCase))
        {
            return TimeSpan.FromDays(7);
        }

        return null;
    }

    /// <summary>
    /// Returns rising progress toward reset in range [0.0, 1.0]:
    /// 0.0 at window start, 1.0 when reset is due. Returns null if reset or window is unknown.
    /// </summary>
    public double? GetResetProgressFraction(DateTimeOffset nowUtc)
    {
        if (!HasResetTime)
        {
            return null;
        }

        var duration = GetWindowDuration();
        if (duration is null || duration.Value.TotalSeconds <= 0)
        {
            return null;
        }

        var remainingSeconds = (ResetUtc.ToUniversalTime() - nowUtc.ToUniversalTime()).TotalSeconds;
        var elapsedFraction = 1.0 - (remainingSeconds / duration.Value.TotalSeconds);
        return Math.Clamp(elapsedFraction, 0.0, 1.0);
    }
}

public sealed record ImageQuotaCooldown(
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ResetUtc,
    TimeSpan ReportedDuration)
{
    public static readonly TimeSpan WindowDuration = TimeSpan.FromHours(5);

    public bool IsActive(DateTimeOffset nowUtc) => ResetUtc.ToUniversalTime() > nowUtc.ToUniversalTime();

    public TimeSpan GetRemaining(DateTimeOffset nowUtc)
    {
        var remaining = ResetUtc.ToUniversalTime() - nowUtc.ToUniversalTime();
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    /// <summary>
    /// Returns rising progress toward reset in range [0.0, 1.0] against the 5-hour cooldown window.
    /// </summary>
    public double GetCooldownProgressFraction(DateTimeOffset nowUtc)
    {
        var remainingSeconds = GetRemaining(nowUtc).TotalSeconds;
        return Math.Clamp(1.0 - (remainingSeconds / WindowDuration.TotalSeconds), 0.0, 1.0);
    }

    public QuotaBucket ToBucket() => new(
        "Nano Banana",
        "Image generation cooldown",
        "5h",
        0.0,
        0,
        QuotaStatus.Low,
        ResetUtc);
}

public sealed record QuotaSnapshot(
    DateTimeOffset TimestampUtc,
    QuotaBucket? Gemini5h,
    QuotaBucket? GeminiWeekly,
    QuotaBucket? Claude5h,
    QuotaBucket? ClaudeWeekly,
    int? RemainingCredits,
    bool? UseAiCreditsEnabled,
    string? ErrorMessage)
{
    public QuotaBucket? Codex5h { get; init; }
    public QuotaBucket? CodexWeekly { get; init; }
    public ImageQuotaCooldown? ImageCooldown { get; init; }
    internal DateTimeOffset? AntigravityObservedUtc { get; init; }
    internal DateTimeOffset? CodexObservedUtc { get; init; }
    internal bool CodexResetEstimated { get; init; }

    public PrimaryQuotaSource ResolvePrimarySource(PrimaryQuotaSource preference)
    {
        if (preference != PrimaryQuotaSource.Auto)
        {
            return preference;
        }

        if (Gemini5h is not null || GeminiWeekly is not null)
        {
            return PrimaryQuotaSource.AntigravityGemini;
        }

        if (Codex5h is not null || CodexWeekly is not null)
        {
            return PrimaryQuotaSource.OpenAiCodex;
        }

        return Claude5h is not null || ClaudeWeekly is not null
            ? PrimaryQuotaSource.AntigravityClaude
            : PrimaryQuotaSource.AntigravityGemini;
    }

    public (QuotaBucket? FiveHour, QuotaBucket? Weekly) GetBuckets(PrimaryQuotaSource preference) =>
        ResolvePrimarySource(preference) switch
        {
            PrimaryQuotaSource.AntigravityClaude => (Claude5h, ClaudeWeekly),
            PrimaryQuotaSource.OpenAiCodex => (Codex5h, CodexWeekly),
            _ => (Gemini5h, GeminiWeekly)
        };

    public static QuotaStatus StatusFromPercent(int percent) => percent switch
    {
        < 20 => QuotaStatus.Low,
        < 40 => QuotaStatus.Moderate,
        _ => QuotaStatus.Ok
    };

    public static QuotaSnapshot Failure(DateTimeOffset timestampUtc, string errorMessage, bool? useAiCreditsEnabled = null) =>
        new(timestampUtc, null, null, null, null, null, useAiCreditsEnabled, errorMessage);
}

public sealed record HistoryPoint(
    DateTimeOffset T,
    int? G5,
    int? Gw,
    int? C5,
    int? Cw,
    int? Cr,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Models = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? Codex5hPercent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? CodexWeeklyPercent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? CodexActiveModels = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Codex5hResetUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? CodexWeeklyResetUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Gemini5hResetUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? GeminiWeeklyResetUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Claude5hResetUtc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ClaudeWeeklyResetUtc { get; init; }

    [JsonIgnore]
    public bool HasAntigravityData => G5.HasValue || Gw.HasValue || C5.HasValue || Cw.HasValue || Cr.HasValue;

    [JsonIgnore]
    public bool HasCodexData => Codex5hPercent.HasValue || CodexWeeklyPercent.HasValue;
}

public sealed record PopupGeometry(int X, int Y, double? Width = null, double? Height = null, string? FullScreenDisplay = null);

public sealed record PopupZoomSettings(int CompactPercent = 100, int FullScreenPercent = 100);

public sealed class AppSettings
{
    public const int DefaultPollIntervalMinutes = 1;
    internal const int MaxPollIntervalMinutes = 60;
    internal const double DefaultHeavyPromptHudPercent = 2;
    internal const double MinHeavyPromptHudPercent = 0.01;
    internal const double MaxHeavyPromptHudPercent = 100;
    private double _heavyPromptHudPercent = DefaultHeavyPromptHudPercent;

    public int PollIntervalMinutes { get; set; } = DefaultPollIntervalMinutes;
    public ProviderDetectionMode AntigravityProviderMode { get; set; } = ProviderDetectionMode.AutoDetect;
    public ProviderDetectionMode CodexProviderMode { get; set; } = ProviderDetectionMode.AutoDetect;
    public PrimaryQuotaSource PrimaryQuotaSource { get; set; } = PrimaryQuotaSource.Auto;
    public TrayIconStyle TrayIconStyle { get; set; } = TrayIconStyle.NumberWithWeeklyBar;
    public bool ShowCodexTrayIcon { get; set; }
    public string? CustomIconFolder { get; set; }
    public bool ShowSessionModelBackground { get; set; } = true;
    private int _sessionModelOpacity = 30;
    public int SessionModelOpacity
    {
        get => _sessionModelOpacity;
        set => _sessionModelOpacity = Math.Clamp(value, 0, 100);
    }
    public bool ShowSessionMonitorIcon { get; set; } = true;
    public SessionIconStyle SessionIconStyle { get; set; } = SessionIconStyle.ContextFireIceRing;
    public bool EnableLiveHudNotifications { get; set; } = true;
    public bool ShowCacheTtlHudCountdown { get; set; } = true;
    public bool ShowToolLoopHudNotifications { get; set; } = true;
    public bool ShowPromptCompletedHud { get; set; }
    public bool ShowHeavyPromptHud { get; set; } = true;
    public double HeavyPromptHudPercent
    {
        get => _heavyPromptHudPercent;
        set => _heavyPromptHudPercent = value is >= MinHeavyPromptHudPercent and <= MaxHeavyPromptHudPercent
            ? value : DefaultHeavyPromptHudPercent;
    }
    public bool ShowBackgroundCostHud { get; set; } = true;
    public bool ShowCacheBustHud { get; set; } = true;

    // Older settings used the countdown switch for all three cache notices.
    private bool? _showWarmCacheHud;
    private bool? _showExpiringCacheHud;
    private bool? _showExpiredCacheHud;
    public bool ShowWarmCacheHud { get => _showWarmCacheHud ?? ShowCacheTtlHudCountdown; set => _showWarmCacheHud = value; }
    public bool ShowExpiringCacheHud { get => _showExpiringCacheHud ?? ShowCacheTtlHudCountdown; set => _showExpiringCacheHud = value; }
    public bool ShowExpiredCacheHud { get => _showExpiredCacheHud ?? ShowCacheTtlHudCountdown; set => _showExpiredCacheHud = value; }
    public bool OpenOnHover { get; set; } = true;
    public bool AutostartEnabled { get; set; } = true;
    public int ChartRangeHours { get; set; } = 24;
    public int? CreditsChartRangeHours { get; set; }
    public int CodexChartRangeHours { get; set; } = 24;
    public bool ShowClaudeOnChart { get; set; } = false;
    public AppLanguage Language { get; set; } = AppLanguage.En;
    public PopupGeometry? QuotaPopupGeometry { get; set; }
    public PopupZoomSettings QuotaPopupZoom { get; set; } = new();
    public bool RestoreQuotaPopup { get; set; }
    public bool AntigravityQuotaSectionExpanded { get; set; } = true;
    public bool CodexQuotaSectionExpanded { get; set; } = true;
    public PopupGeometry? SessionPopupGeometry { get; set; }
    public PopupZoomSettings SessionPopupZoom { get; set; } = new();
    public bool RestoreSessionPopup { get; set; }
    public bool? SessionPopupAboveQuota { get; set; }
}
