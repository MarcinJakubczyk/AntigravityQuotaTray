using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows.Threading;

namespace AntigravityQuotaTray.Services;

internal sealed class ForegroundCodexChat : IDisposable
{
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(750)
    };
    private readonly Action<string?> _changed;
    private string? _title;
    private bool _reading;

    public ForegroundCodexChat(Action<string?> changed)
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

        if (!IsCodexWindow(processId))
        {
            if (_title is not null && !IsSystemTray(window))
                SetTitle(null);
            return;
        }

        if (_reading)
            return;

        _reading = true;
        try
        {
            var title = await Task.Run(() => ReadTitle(window));
            if (_timer.IsEnabled && GetForegroundWindow() == window)
                SetTitle(title);
        }
        finally
        {
            _reading = false;
        }
    }

    private void SetTitle(string? title)
    {
        if (_title == title)
            return;

        _title = title;
        _changed(title);
    }

    private static bool IsCodexWindow(uint processId)
    {
        if (processId == 0)
            return false;

        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase) ||
                   process.ProcessName.Equals("Codex", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static string? ReadTitle(nint window)
    {
        try
        {
            var root = AutomationElement.FromHandle(window);
            var documents = root.FindAll(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "RootWebArea"),
                new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
            return documents.Count == 1 ? documents[0].Current.Name : null;
        }
        catch (Exception error) when (error is ElementNotAvailableException or COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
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
}
