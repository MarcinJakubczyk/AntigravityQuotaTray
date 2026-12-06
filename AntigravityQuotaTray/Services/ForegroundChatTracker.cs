using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows.Threading;
using AntigravityQuotaTray.Models;

namespace AntigravityQuotaTray.Services;

internal readonly record struct ForegroundChat(AiProvider Provider, string Title);

internal sealed class ForegroundChatTracker : IDisposable
{
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(750)
    };
    private readonly Action<ForegroundChat?> _changed;
    private ForegroundChat? _current;
    private bool _reading;

    public ForegroundChatTracker(Action<ForegroundChat?> changed)
    {
        _changed = changed;
        _timer.Tick += OnTick;
        _timer.Start();
    }

    public void Dispose() => _timer.Stop();

    private async void OnTick(object? sender, EventArgs e)
    {
        var window = GetForegroundWindow();
        GetWindowThreadProcessId(window, out var processId);
        // Keep the last reading while the user is looking at the tray app itself.
        if (processId == Environment.ProcessId)
            return;

        var provider = WindowProvider(processId);
        if (provider is null)
        {
            if (_current is not null && !IsSystemTray(window))
                SetCurrent(null);
            return;
        }

        if (_reading)
            return;

        _reading = true;
        try
        {
            var title = await Task.Run(() => ReadTitle(window, provider.Value));
            if (_timer.IsEnabled && GetForegroundWindow() == window)
                SetCurrent(string.IsNullOrWhiteSpace(title) ? null : new ForegroundChat(provider.Value, title));
        }
        finally
        {
            _reading = false;
        }
    }

    private void SetCurrent(ForegroundChat? chat)
    {
        if (_current == chat)
            return;

        _current = chat;
        _changed(chat);
    }

    private static AiProvider? WindowProvider(uint processId)
    {
        if (processId == 0)
            return null;

        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName.ToUpperInvariant() switch
            {
                "CHATGPT" or "CODEX" => AiProvider.Codex,
                "ANTIGRAVITY" => AiProvider.Antigravity,
                _ => null
            };
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    internal static string? ReadTitle(nint window, AiProvider provider)
    {
        try
        {
            var caption = new StringBuilder(512);
            if (provider == AiProvider.Antigravity)
                GetWindowText(window, caption, caption.Capacity);

            var root = AutomationElement.FromHandle(window);
            var documents = root.FindAll(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "RootWebArea"),
                new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
            if (provider == AiProvider.Codex)
                return documents.Count == 1 ? documents[0].Current.Name : null;

            return AntigravityChatTitle(caption.ToString(),
                documents.Cast<AutomationElement>().Select(document => document.Current.Name));
        }
        catch (Exception error) when (error is ElementNotAvailableException or COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? AntigravityChatTitle(string caption, IEnumerable<string> documentTitles)
    {
        const string appSuffix = " - Antigravity";
        const string separator = " - ";
        var ellipsisLength = caption.EndsWith("...", StringComparison.Ordinal) ? 3 : caption.EndsWith('…') ? 1 : 0;
        if (ellipsisLength == 0)
            return string.IsNullOrWhiteSpace(caption) || caption == "Antigravity" ? null : caption;

        var prefix = caption[..^ellipsisLength];
        if (string.IsNullOrWhiteSpace(prefix))
            return null;

        var titles = documentTitles.Where(title => title.EndsWith(appSuffix, StringComparison.Ordinal))
            .Select(title => title[..^appSuffix.Length])
            .Select(title =>
            {
                var workspaceSeparator = title.LastIndexOf(separator, StringComparison.Ordinal);
                return workspaceSeparator >= 0 ? title[..workspaceSeparator] : title;
            })
            .Where(title => title.StartsWith(prefix, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return titles.Length == 1 ? titles[0] : null;
    }

    private static bool IsSystemTray(nint window)
    {
        var windowClass = new StringBuilder(128);
        GetClassName(window, windowClass, windowClass.Capacity);
        return windowClass.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or
            "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland";
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, StringBuilder className, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, StringBuilder text, int maxCount);
}
