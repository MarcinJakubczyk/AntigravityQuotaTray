using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.UI;

internal sealed class SessionIconLibrary
{
    private static readonly DrawingImage Codex = Glyph(AiProvider.Codex);
    private static readonly DrawingImage Antigravity = Glyph(AiProvider.Antigravity);
    private readonly Dictionary<string, (long Stamp, ImageBrush? Image)> _cache = new();
    internal string Folder { get; private set; } = Path.Combine(AppContext.BaseDirectory, "ModelOverrides");

    internal void Configure(string? path)
    {
        var folder = string.IsNullOrWhiteSpace(path) ? Path.Combine(AppContext.BaseDirectory, "ModelOverrides") : path;
        if (Folder == folder) return;
        Folder = folder;
        _cache.Clear();
    }

    internal bool Refresh()
    {
        var stale = _cache.Where(entry => Stamp(entry.Key) != entry.Value.Stamp).Select(entry => entry.Key).ToList();
        foreach (var name in stale)
            _cache.Remove(name);
        return stale.Count > 0;
    }

    private long Stamp(string name)
    {
        try { return File.GetLastWriteTimeUtc(Path.Combine(Folder, name + ".png")).Ticks; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return 0; }
    }

    private ImageBrush? Get(string name)
    {
        if (!_cache.TryGetValue(name, out var entry))
        {
            var stamp = Stamp(name);
            var source = ReadOverride(Path.Combine(Folder, name + ".png"));
            var image = source == null ? null : new ImageBrush(source);
            image?.Freeze();
            _cache[name] = entry = (stamp, image);
        }
        return entry.Image;
    }

    internal string SourceLabel(bool custom, bool polish) => custom
        ? (polish ? "Własna ikona" : "Custom icon")
        : (polish ? "Wbudowana ikona" : "Built-in icon");

    internal ImageBrush? Model(string family) => family is "carbon" or "hydrogen" or "neon" or "argon"
        or "astra" or "sol" or "terra" or "luna" or "opus" or "sonnet" or "haiku" or "flash" or "pro"
        ? Get(family) : null;

    internal static string ProviderName(AiProvider provider) => provider == AiProvider.Codex ? "codex" : "antigravity";

    internal ImageSource Provider(AiProvider provider) => Get(ProviderName(provider))?.ImageSource
        ?? (provider == AiProvider.Codex ? Codex : Antigravity);

    private static DrawingImage Glyph(AiProvider provider)
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            void Ribbon(string path, uint start, uint end)
            {
                static Color Rgb(uint rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
                dc.DrawGeometry(new LinearGradientBrush(Rgb(start), Rgb(end), 90), null, Geometry.Parse(path));
            }

            if (provider == AiProvider.Antigravity)
            {
                dc.DrawRoundedRectangle(Brushes.White, null, new Rect(0, 0, 32, 32), 7, 7);
                Ribbon("M 13,8 Q 16,1 19,8 L 28,26 Q 22,27 20,23 L 13,8 Z", 0xFF9348, 0xD12E86);
                Ribbon("M 4,26 L 13,7 Q 16,1 19,8 L 11,23 Q 9,27 4,26 Z", 0x523ACF, 0x177DDC);
                Ribbon("M 6,25 Q 11,17 25,15 Q 18,21 6,25 Z", 0x00AF99, 0x0B74B9);
            }
            else
            {
                dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 32, 32));
                Ribbon("M 29,3 L 11,3 Q 9,3 8,5 L 2,16 L 9,28 Q 10,29 12,29 L 29,29 L 24,23 L 13,23 L 9,16 L 13,9 L 24,9 Z",
                    0xB6F4FF, 0x5485FF);
                Ribbon("M 2,16 L 9,16 L 13,23 L 9,28 Z", 0x5CCAFF, 0x3671D9);
                Ribbon("M 13,23 L 24,23 L 29,29 L 11,29 Q 10,29 9,28 Z", 0x9CEAFF, 0x6AB5FF);
            }
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, out IntPtr large, IntPtr small, uint count);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    internal void Import(string exe, string folder, AiProvider provider, bool overwrite)
    {
        if (!string.Equals(Path.GetExtension(exe), ".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        var count = ExtractIconEx(exe, 0, out var icon, IntPtr.Zero, 1);
        try
        {
            if (count != 1 || icon == IntPtr.Zero)
                throw new InvalidDataException();
            var source = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            var name = ProviderName(provider);
            var target = Path.Combine(folder, name + ".png");
            var temporary = Path.Combine(folder, Path.GetRandomFileName());
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew))
                    encoder.Save(stream);
                File.Move(temporary, target, overwrite);
                _cache.Remove(name);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
        finally
        {
            if (icon != IntPtr.Zero) DestroyIcon(icon);
        }
    }

    internal static BitmapSource? ReadOverride(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            using var stream = File.OpenRead(path);
            var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            frame.Freeze();
            return frame;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
            or NotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

}
