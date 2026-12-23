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
    private static readonly RectangleF RadarBounds = new(1.8f, 1.8f, 28.4f, 28.4f);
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

        if (!key.HasSession && !key.HasBackgroundActivity)
        {
            DrawIdlePalm(graphics);
        }
        else if (!key.HasSession)
        {
            using var outline = new Pen(Color.FromArgb(145, 153, 165), 3f);
            graphics.DrawEllipse(outline, RadarBounds);
            DrawBackgroundRadar(graphics, key.ActivityColor, frame);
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

            if (key.ActiveCount >= 1)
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

        using var trunk = new Pen(Color.FromArgb(247, 205, 143), 4.2f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        graphics.DrawBezier(trunk, 12, 27, 11.8f, 21, 14, 14.8f, 16.5f, 11.5f);

        using var canopy = new SolidBrush(Color.FromArgb(115, 239, 177));
        DrawLeaf(new(3, 8), new(5, 0), new(15, 2), new(12, 8), new(7, 6.5f));
        DrawLeaf(new(29, 7), new(24, 0), new(17, 1), new(20, 7), new(25, 6));
        DrawLeaf(new(2, 18), new(2, 9), new(10, 5), new(10, 12), new(6, 14));
        DrawLeaf(new(30, 18), new(29, 9), new(22, 5), new(23, 12), new(27, 13));
        DrawLeaf(new(22, 22), new(25, 15), new(22, 10), new(16.5f, 16), new(20.5f, 17));

        void DrawLeaf(PointF tip, PointF outerControl1, PointF outerControl2,
            PointF innerControl1, PointF innerControl2)
        {
            var crown = new PointF(16.5f, 12);
            using var leaf = new GraphicsPath();
            leaf.AddBezier(tip, outerControl1, outerControl2, crown);
            leaf.AddBezier(crown, innerControl1, innerControl2, tip);
            leaf.CloseFigure();
            graphics.FillPath(canopy, leaf);
        }
    }

    private static void DrawContextRing(Graphics graphics, SessionIconKey key, int frame)
    {
        using var background = new SolidBrush(Background);
        graphics.FillEllipse(background, RingBounds);

        var (bright, dark) = key.Warmth switch
        {
            CacheWarmthState.Hot => (Color.FromArgb(255, 215, 104), Color.FromArgb(240, 116, 51)),
            CacheWarmthState.Warm => (Color.FromArgb(110, 245, 180), Color.FromArgb(35, 185, 125)),
            CacheWarmthState.Cooling => (Color.White, Color.FromArgb(222, 230, 242)),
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
            // Keep one visible step at tray scale until the window is actually full.
            var height = key.ContextFill == 100 ? interior.Height : Math.Clamp(interior.Height * fraction, 2f, interior.Height - 2f);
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

        if (key.ShowSnowflake)
        {
            var cooling = key.Warmth == CacheWarmthState.Cooling;
            using var symbol = new GraphicsPath();
            using var family = new FontFamily("Segoe UI Symbol");
            symbol.AddString(cooling ? "❆" : "❄", family, 0, 17, PointF.Empty, StringFormat.GenericTypographic);
            var bounds = symbol.GetBounds();
            using var offset = new Matrix();
            offset.Translate(16 - bounds.X - bounds.Width / 2, 14 - bounds.Y - bounds.Height / 2);
            symbol.Transform(offset);
            using var outline = new Pen(Background, 2) { LineJoin = LineJoin.Round };
            using var ice = new SolidBrush(cooling ? Color.White : Color.FromArgb(110, 205, 255));
            graphics.DrawPath(outline, symbol);
            graphics.FillPath(ice, symbol);
        }

        if (key.IsRunning)
        {
            DrawComet(graphics, RingBounds, key.ActivityColor, frame);
        }
        else if (key.ShowBackgroundRadar)
        {
            DrawBackgroundRadar(graphics, key.ActivityColor, frame);
        }
    }

    private static void DrawContextAndCache(Graphics graphics, SessionIconKey key, int frame)
    {
        using var background = new SolidBrush(Background);
        graphics.FillEllipse(background, RingBounds);
        using var border = key.ActiveCount >= 1
            ? new Pen(key.ContextColor, 2.5f)
            : new Pen(Color.FromArgb(102, 115, 147), 1.5f);
        graphics.DrawEllipse(border, RingBounds);
        if (key.ActiveCount == 0)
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
        else if (key.ShowBackgroundRadar)
        {
            DrawBackgroundRadar(graphics, key.ActivityColor, frame);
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

        if (key.ShowBackgroundRadar)
        {
            DrawBackgroundRadar(graphics, key.ActivityColor, frame);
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

    private static void DrawBackgroundRadar(Graphics graphics, Color color, int frame)
    {
        var angle = -180f * frame / FrameCount - 36f;
        const float sweep = 72f;
        const float coreSweep = 34f;
        var coreOffset = (sweep - coreSweep) / 2f;

        using var halo = new Pen(Color.FromArgb(220, 18, 20, 28), 4.2f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        using var radar = new Pen(Color.FromArgb(255, color), 2.8f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        using var highlight = new Pen(Color.FromArgb(235, TextColor), 1.3f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };

        for (var i = 0; i < 2; i++)
        {
            var start = angle + i * 180f;
            graphics.DrawArc(halo, RadarBounds, start, sweep);
            graphics.DrawArc(radar, RadarBounds, start, sweep);
            graphics.DrawArc(highlight, RadarBounds, start + coreOffset, coreSweep);
        }
    }
}
