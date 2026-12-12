using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Tray;

internal static class SessionTrayIconRenderer
{
    public const int FrameCount = 12;
    private const int Size = 32;
    private static readonly RectangleF RingBounds = new(3, 3, 26, 26);
    private static readonly Color Background = Color.FromArgb(27, 29, 38);
    private static readonly Color TextColor = Color.FromArgb(246, 248, 255);
    private static readonly Color CacheHit = Color.FromArgb(102, 228, 187);
    private static readonly Color CacheMiss = Color.FromArgb(120, 108, 163);

    public static Icon Render(SessionIconKey key, int frame = 0)
    {
        using var bitmap = new Bitmap(Size, Size, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        if (!key.HasSession)
        {
            DrawIdlePalm(graphics);
        }
        else
        {
            switch (key.Style)
            {
                case SessionIconStyle.ContextNumberWithCacheBar:
                    DrawContextAndCache(graphics, key, frame);
                    break;
                case SessionIconStyle.TokenSparkBars:
                    DrawSparkBars(graphics, key, frame);
                    break;
                default:
                    DrawContextRing(graphics, key, frame);
                    break;
            }

            if (key.ActiveCount >= 2)
            {
                DrawActiveCount(graphics, key);
            }
        }

        var handle = bitmap.GetHicon();
        try
        {
            using var borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(handle);
        }
    }

    private static void DrawIdlePalm(Graphics graphics)
    {
        using var background = new SolidBrush(Background);
        graphics.FillEllipse(background, RingBounds);

        using var ring = new Pen(Color.FromArgb(78, 96, 120), 1.5f);
        graphics.DrawEllipse(ring, RingBounds);

        var interior = new RectangleF(4.2f, 4.2f, 23.6f, 23.6f);
        using var clip = new GraphicsPath();
        clip.AddEllipse(interior);
        var state = graphics.Save();
        graphics.SetClip(clip);

        using var water = new Pen(Color.FromArgb(105, 148, 178), 1.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        graphics.DrawBezier(water, 15.5f, 23.2f, 19.5f, 22.1f, 22.5f, 23.9f, 27.2f, 22.8f);

        using var sand = new SolidBrush(Color.FromArgb(182, 162, 126));
        graphics.FillEllipse(sand, 4f, 22.2f, 16f, 8f);

        graphics.Restore(state);

        using var sun = new SolidBrush(Color.FromArgb(236, 198, 122));
        graphics.FillEllipse(sun, 19.6f, 9.8f, 4.6f, 4.6f);

        using var trunk = new Pen(Color.FromArgb(166, 134, 96), 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        graphics.DrawBezier(trunk, 10.5f, 24f, 10.7f, 19.4f, 12.1f, 15.8f, 13.5f, 12.8f);

        using var frond = new Pen(Color.FromArgb(102, 212, 166), 1.9f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        graphics.DrawBezier(frond, 13.5f, 12.8f, 11.4f, 10.8f, 8.6f, 11.4f, 7.2f, 14.0f);
        graphics.DrawBezier(frond, 13.5f, 12.8f, 11.6f, 8.8f, 8.6f, 8.2f, 7.4f, 10.2f);
        graphics.DrawBezier(frond, 13.5f, 12.8f, 14.2f, 8.6f, 17.0f, 8.2f, 19.0f, 10.0f);
        graphics.DrawBezier(frond, 13.5f, 12.8f, 16.4f, 10.8f, 18.8f, 12.2f, 19.8f, 14.8f);
        graphics.DrawBezier(frond, 13.5f, 12.8f, 15.2f, 13.2f, 16.8f, 15.0f, 16.8f, 17.4f);
    }

    private static void DrawContextRing(Graphics graphics, SessionIconKey key, int frame)
    {
        using var background = new SolidBrush(Background);
        graphics.FillEllipse(background, RingBounds);

        var (bright, dark) = key.Warmth switch
        {
            CacheWarmthState.Hot => (Color.FromArgb(255, 215, 104), Color.FromArgb(240, 116, 51)),
            CacheWarmthState.Cooling => (Color.FromArgb(219, 181, 255), Color.FromArgb(130, 97, 214)),
            _ => (Color.FromArgb(186, 241, 255), Color.FromArgb(78, 162, 235))
        };
        using var gradient = new LinearGradientBrush(new RectangleF(0, 0, Size, Size), bright, dark, 65);
        using var ring = new Pen(gradient, 2.5f);
        if (key.ContextFill > 0)
        {
            var fraction = key.ContextFill / 100f;
            // Leave a dark separator even when the animated rim is at its widest.
            var interior = new RectangleF(7f, 7f, 18f, 18f);
            using var clip = new GraphicsPath();
            clip.AddEllipse(interior);
            var state = graphics.Save();
            graphics.SetClip(clip);
            using var fill = new SolidBrush(key.ContextColor);
            var height = interior.Height * fraction;
            graphics.FillRectangle(fill, interior.X, interior.Bottom - height, interior.Width, height);
            graphics.Restore(state);
        }

        if (key.IsRunning || key.CacheTtlPercent == 100)
        {
            graphics.DrawEllipse(ring, RingBounds);
        }
        else
        {
            using var track = new Pen(Color.FromArgb(65, 75, 96), ring.Width);
            graphics.DrawEllipse(track, RingBounds);
            if (key.CacheTtlPercent > 0)
            {
                graphics.DrawArc(ring, RingBounds, -90f, 3.6f * key.CacheTtlPercent);
            }
        }

        if (key.IsRunning)
        {
            DrawComet(graphics, RingBounds, key.ActivityColor, frame);
        }
        else if (key.Warmth == CacheWarmthState.Cold)
        {
            using var crystal = new SolidBrush(Color.FromArgb(229, 251, 255));
            graphics.FillPolygon(crystal, [new PointF(16, 0), new PointF(19.4f, 4), new PointF(16, 8), new PointF(12.6f, 4)]);
        }
    }

    private static void DrawContextAndCache(Graphics graphics, SessionIconKey key, int frame)
    {
        using var background = new SolidBrush(Background);
        graphics.FillEllipse(background, RingBounds);
        using var border = key.ActiveCount >= 2
            ? new Pen(key.ContextColor, 2.5f)
            : new Pen(Color.FromArgb(102, 115, 147), 1.5f);
        graphics.DrawEllipse(border, RingBounds);
        if (key.ActiveCount < 2)
        {
            DrawLabel(graphics, key.ContextLabel, key.ContextColor, new RectangleF(4, 6, 24, 14));
        }

        const float width = 18;
        using var miss = new SolidBrush(CacheMiss);
        using var hit = new SolidBrush(CacheHit);
        graphics.FillRectangle(miss, 7, 21, width, 3);
        graphics.FillRectangle(hit, 7, 21, width * key.CachePercent / 100f, 3);

        if (key.IsRunning)
        {
            DrawComet(graphics, RingBounds, key.ActivityColor, frame);
        }
    }

    private static void DrawSparkBars(Graphics graphics, SessionIconKey key, int frame)
    {
        using var background = new SolidBrush(Background);
        graphics.FillEllipse(background, 1, 1, 30, 30);

        var pulse = key.IsRunning ? (1 + Math.Cos(2 * Math.PI * frame / FrameCount)) / 2 : 1;
        using var bar = new SolidBrush(Color.FromArgb((int)(145 + 110 * pulse),
            key.IsRunning ? key.ActivityColor : CacheHit));
        using var empty = new SolidBrush(key.IsRunning
            ? Color.FromArgb((int)(75 + 65 * pulse), key.ActivityColor) : CacheMiss);
        for (var i = 0; i < 5; i++)
        {
            var height = key.SparkBars[i];
            var x = 4 + 5 * i;
            graphics.FillRectangle(height > 0 ? bar : empty, x, 23 - Math.Max(2, height), 4, Math.Max(2, height));
        }
    }

    private static void DrawLabel(Graphics graphics, string label, Color color, RectangleF bounds)
    {
        var fontSize = label.Length <= 3 ? 10f : 9f;
        using var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
        using var brush = new SolidBrush(color);
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            FormatFlags = StringFormatFlags.NoWrap
        };
        graphics.DrawString(label, font, brush, bounds, format);
    }

    private static void DrawActiveCount(Graphics graphics, SessionIconKey key)
    {
        if (key.Style == SessionIconStyle.TokenSparkBars)
        {
            using var border = new Pen(key.ContextColor, 2f);
            graphics.DrawEllipse(border, RingBounds);
        }

        var label = key.ActiveCount.ToString(CultureInfo.InvariantCulture);
        var hasCacheBar = key.Style == SessionIconStyle.ContextNumberWithCacheBar;
        var fontSize = Math.Min(hasCacheBar ? 15f : 18f, 21f / (label.Length * 0.65f));
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center
        };
        using var path = new GraphicsPath();
        path.AddString(label, FontFamily.GenericSansSerif, (int)FontStyle.Bold, fontSize,
            new RectangleF(3, hasCacheBar ? 5 : 3, 26, hasCacheBar ? 17 : 26), format);
        using var outline = new Pen(Color.Black, 3f) { LineJoin = LineJoin.Round };
        using var text = new SolidBrush(Color.White);
        graphics.DrawPath(outline, path);
        graphics.FillPath(text, path);
    }

    private static void DrawComet(Graphics graphics, RectangleF bounds, Color color, int frame)
    {
        var angle = 360f * frame / FrameCount - 90;
        using var tail = new Pen(Color.FromArgb(110, color), 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        graphics.DrawArc(tail, bounds, angle - 82, 82);
        using var core = new Pen(color, 3.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        graphics.DrawArc(core, bounds, angle - 33, 33);
        var radians = angle * Math.PI / 180;
        var x = bounds.X + bounds.Width / 2 * (1 + (float)Math.Cos(radians));
        var y = bounds.Y + bounds.Height / 2 * (1 + (float)Math.Sin(radians));
        using var head = new SolidBrush(TextColor);
        graphics.FillEllipse(head, x - 1.6f, y - 1.6f, 3.2f, 3.2f);
    }
}
