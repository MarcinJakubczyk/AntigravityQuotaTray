using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.Services;

namespace AntigravityQuotaTray.Tray;

public static class TrayIconRenderer
{
    private const int IconSize = 32;
    private static readonly Color CodexFiveHour = Color.FromArgb(47, 213, 255);
    private static readonly Color CodexWeekly = Color.FromArgb(100, 137, 255);
    private static readonly Color CodexFiveHourTrack = Color.FromArgb(28, 67, 86);
    private static readonly Color CodexWeeklyTrack = Color.FromArgb(34, 45, 86);
    private static readonly Color AntigravityRing = Color.FromArgb(48, 212, 131);
    private static readonly Color CodexRing = Color.FromArgb(130, 145, 255);
    private static readonly Color RingTrack = Color.FromArgb(57, 64, 75);
    private static readonly Color ModerateTrack = Color.FromArgb(118, 84, 37);
    private static readonly Color LowTrack = Color.FromArgb(130, 54, 62);
    private static readonly Color ExhaustedTrack = Color.FromArgb(142, 52, 58);
    private static readonly Color InnerTrack = Color.FromArgb(39, 39, 46);

    public static Icon RenderGeminiIcon(QuotaSnapshot? snapshot, TrayIconStyle style) =>
        RenderIcon(snapshot, style, PrimaryQuotaSource.AntigravityGemini);

    public static Icon RenderIcon(QuotaSnapshot? snapshot, TrayIconStyle style, PrimaryQuotaSource source)
    {
        var resolvedSource = snapshot?.ResolvePrimarySource(source) ?? source;
        var (fiveHour, weekly) = snapshot?.GetBuckets(resolvedSource) ?? default;
        var codex = resolvedSource == PrimaryQuotaSource.OpenAiCodex;
        var fiveHourColor = codex ? CodexFiveHour : GetStatusColor(fiveHour?.Status ?? QuotaStatus.Unknown);
        var weeklyColor = codex ? CodexWeekly : GetStatusColor(weekly?.Status ?? QuotaStatus.Unknown);
        using var bitmap = new Bitmap(IconSize, IconSize, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        DrawBackdrop(g);

        switch (style)
        {
            case TrayIconStyle.DualBars:
                DrawDualBars(g, fiveHour, weekly, fiveHourColor, weeklyColor, codex);
                break;
            case TrayIconStyle.RingGauge:
                DrawRingGauge(g, fiveHour, weekly, resolvedSource);
                break;
            case TrayIconStyle.NumberWithWeeklyBar:
            default:
                DrawNumberWithWeeklyBar(g, fiveHour, weekly, fiveHourColor, weeklyColor, codex);
                break;
        }

        var hIcon = bitmap.GetHicon();
        try
        {
            using var tempIcon = Icon.FromHandle(hIcon);
            return (Icon)tempIcon.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }

    public static string BuildTooltipText(
        QuotaSnapshot? snapshot, AppLanguage language = AppLanguage.En, PrimaryQuotaSource source = PrimaryQuotaSource.Auto)
    {
        var (fiveHour, weekly) = snapshot?.GetBuckets(source) ?? default;
        var resolvedSource = snapshot?.ResolvePrimarySource(source) ?? source;
        var strings = AppStrings.For(language);
        string raw;
        if (snapshot is null)
        {
            raw = strings.TooltipLoading;
        }
        else if (fiveHour is null && weekly is null)
        {
            raw = resolvedSource != PrimaryQuotaSource.OpenAiCodex &&
                  !string.IsNullOrWhiteSpace(snapshot.ErrorMessage)
                ? strings.TooltipReadError
                : strings.TooltipNoData;
        }
        else
        {
            var p5 = fiveHour is not null ? $"{fiveHour.RemainingPercent}%" : "--";
            var pw = weekly is not null ? $"{weekly.RemainingPercent}%" : "--";
            var name = resolvedSource switch
            {
                PrimaryQuotaSource.AntigravityClaude => "Claude & GPT",
                PrimaryQuotaSource.OpenAiCodex => "OpenAI Codex",
                _ => "Gemini"
            };
            raw = (fiveHour, weekly) switch
            {
                (_, { Status: not QuotaStatus.Unknown, RemainingPercent: 0 }) when name == "Gemini" =>
                    language == AppLanguage.Pl ? $"Gemini · tydzień wyczerpany · 5h: {p5}" : $"Gemini · weekly limit exhausted · 5h: {p5}",
                (null, _) => $"{name} · {strings.Analytics.Weekly} {pw}",
                (_, null) => string.Format(CultureInfo.InvariantCulture, strings.TooltipSummaryFormat, name, p5, pw),
                _ => string.Format(CultureInfo.InvariantCulture, strings.TooltipSummaryFormat, name, p5, pw)
            };
        }

        if (resolvedSource == PrimaryQuotaSource.OpenAiCodex && fiveHour is null && weekly is null)
        {
            raw = $"OpenAI Codex · {raw}";
        }

        return raw.Length <= 63 ? raw : raw[..63];
    }

    private static void DrawBackdrop(Graphics g)
    {
        using var path = CreateRoundedRect(new RectangleF(0.25f, 0.25f, IconSize - 0.5f, IconSize - 0.5f), 5f);
        using var bgBrush = new SolidBrush(Color.FromArgb(255, 24, 24, 27));
        using var borderPen = new Pen(Color.FromArgb(220, 63, 63, 70), 1f);
        g.FillPath(bgBrush, path);
        g.DrawPath(borderPen, path);
    }

    private static void DrawNumberWithWeeklyBar(Graphics g, QuotaBucket? g5, QuotaBucket? gw,
        Color fiveHourColor, Color weeklyColor, bool codex)
    {
        var text = g5 is not null ? g5.RemainingPercent.ToString(CultureInfo.InvariantCulture) : "--";
        var fontSize = text.Length >= 3 ? 12.5f : 16.5f;

        using var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
        using var textBrush = new SolidBrush(fiveHourColor);
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };

        var textRect = new RectangleF(0f, 0.5f, IconSize, 22f);
        g.DrawString(text, font, textBrush, textRect, format);

        var barRect = new RectangleF(2.5f, 23.5f, IconSize - 5f, 5.5f);
        DrawHorizontalBar(g, barRect, gw, weeklyColor, codex ? CodexWeeklyTrack : InnerTrack);
    }

    private static void DrawDualBars(Graphics g, QuotaBucket? g5, QuotaBucket? gw,
        Color fiveHourColor, Color weeklyColor, bool codex)
    {
        var topRect = new RectangleF(2.5f, 5.5f, IconSize - 5f, 8.5f);
        var bottomRect = new RectangleF(2.5f, 18f, IconSize - 5f, 8.5f);

        DrawHorizontalBar(g, topRect, g5, fiveHourColor, codex ? CodexFiveHourTrack : InnerTrack);
        DrawHorizontalBar(g, bottomRect, gw, weeklyColor, codex ? CodexWeeklyTrack : InnerTrack);
    }

    private static void DrawRingGauge(Graphics g, QuotaBucket? fiveHour, QuotaBucket? weekly, PrimaryQuotaSource source)
    {
        var codex = source == PrimaryQuotaSource.OpenAiCodex;
        var providerColor = codex ? CodexRing : AntigravityRing;
        var dual = fiveHour is not null && weekly is not null;
        DrawQuotaRing(g, weekly ?? fiveHour, providerColor, 4f, 4.5f);
        if (weekly is not null && fiveHour is not null)
        {
            var weeklyBlocksGemini = source == PrimaryQuotaSource.AntigravityGemini &&
                weekly is { Status: not QuotaStatus.Unknown, RemainingPercent: 0 };
            var innerColor = weekly.Status is QuotaStatus.Moderate or QuotaStatus.Low
                ? (codex ? Color.FromArgb(99, 111, 190) : Color.FromArgb(53, 156, 116))
                : providerColor;
            DrawQuotaRing(g, weeklyBlocksGemini ? null : fiveHour, innerColor, 9.5f, 2.5f);
        }

        const float center = IconSize / 2f;
        using var core = new SolidBrush(providerColor);
        if (codex)
        {
            var radius = dual ? 4f : 6.5f;
            g.FillPolygon(core, new PointF[]
            {
                new(center, center - radius), new(center + radius, center),
                new(center, center + radius), new(center - radius, center)
            });
        }
        else
        {
            var radius = dual ? 3.5f : 5.5f;
            g.FillEllipse(core, center - radius, center - radius, radius * 2, radius * 2);
        }
    }

    private static void DrawQuotaRing(Graphics g, QuotaBucket? bucket, Color providerColor, float inset, float width)
    {
        var bounds = new RectangleF(inset, inset, IconSize - 2 * inset, IconSize - 2 * inset);
        var trackColor = bucket switch
        {
            { Status: not QuotaStatus.Unknown, RemainingPercent: 0 } => ExhaustedTrack,
            { Status: QuotaStatus.Low } => LowTrack,
            { Status: QuotaStatus.Moderate } => ModerateTrack,
            _ => RingTrack
        };
        using var track = new Pen(trackColor, width);
        g.DrawEllipse(track, bounds);
        if (bucket is not { Status: not QuotaStatus.Unknown, RemainingPercent: > 0 })
        {
            return;
        }

        var color = bucket.Status == QuotaStatus.Ok ? providerColor : GetStatusColor(bucket.Status);
        using var arc = new Pen(color, width) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawArc(arc, bounds, -90f, 360f * bucket.RemainingPercent / 100f);
    }

    private static void DrawHorizontalBar(Graphics g, RectangleF rect, QuotaBucket? bucket, Color color, Color track)
    {
        var radius = Math.Min(2.5f, rect.Height / 2f);
        using var trackPath = CreateRoundedRect(rect, radius);
        using var trackBrush = new SolidBrush(track);
        g.FillPath(trackBrush, trackPath);

        if (bucket is null || bucket.Status == QuotaStatus.Unknown || bucket.RemainingPercent <= 0)
        {
            return;
        }

        var clamped = Math.Clamp(bucket.RemainingPercent, 0, 100);
        var fillWidth = Math.Max(rect.Height, rect.Width * (clamped / 100f));
        var fillRect = new RectangleF(rect.X, rect.Y, Math.Min(rect.Width, fillWidth), rect.Height);

        using var fillPath = CreateRoundedRect(fillRect, radius);
        using var fillBrush = new SolidBrush(color);
        g.FillPath(fillBrush, fillPath);
    }

    private static Color GetStatusColor(QuotaStatus status) => status switch
    {
        QuotaStatus.Ok => Color.FromArgb(255, 34, 197, 94),
        QuotaStatus.Moderate => Color.FromArgb(255, 245, 158, 11),
        QuotaStatus.Low => Color.FromArgb(255, 239, 68, 68),
        _ => Color.FromArgb(255, 148, 163, 184)
    };

    private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        var diameter = radius * 2f;
        if (diameter <= 0 || diameter > bounds.Width || diameter > bounds.Height)
        {
            path.AddRectangle(bounds);
            return path;
        }

        var arc = new RectangleF(bounds.Location, new SizeF(diameter, diameter));
        path.AddArc(arc, 180, 90);
        arc.X = bounds.Right - diameter;
        path.AddArc(arc, 270, 90);
        arc.Y = bounds.Bottom - diameter;
        path.AddArc(arc, 0, 90);
        arc.X = bounds.Left;
        path.AddArc(arc, 90, 90);
        path.CloseFigure();
        return path;
    }
}
