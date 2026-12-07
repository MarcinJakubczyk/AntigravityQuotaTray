using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using AntigravityQuotaTray.Models;
using AntigravityQuotaTray.UI;

namespace AntigravityQuotaTray.Services;

internal readonly record struct AppWindow(nint Handle, uint ProcessId, string Title, bool IsMinimized);

internal static class SessionAppActivator
{
    private const int SwRestore = 9;
    private const uint GwOwner = 4;
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080L;
    private const uint AsfwAny = unchecked((uint)-1);

    public static void Activate(SessionKey key, string? sessionTitle = null) =>
        Activate(key, sessionTitle, FindAntigravityWindows, BringWindowToForeground, LaunchUri, SelectAntigravityConversationAsync);

    internal static void Activate(
        SessionKey key,
        string? sessionTitle,
        Func<IReadOnlyList<AppWindow>> findAntigravityWindows,
        Func<AppWindow, bool> bringToForeground,
        Action<string> launchUri,
        Action<AppWindow, string>? selectConversation = null)
    {
        if (key.Provider == AiProvider.Antigravity &&
            SelectWindow(findAntigravityWindows(), sessionTitle) is { } target &&
            bringToForeground(target))
        {
            var cleaned = SessionLogBuilder.CleanTitle(sessionTitle);
            if (!string.IsNullOrWhiteSpace(cleaned) && !TitleMatches(target.Title, cleaned))
                selectConversation?.Invoke(target, cleaned);
            return;
        }

        AllowSetForegroundWindow(AsfwAny);
        launchUri(key.AppTarget);
    }

    internal static AppWindow? SelectWindow(IReadOnlyList<AppWindow> windows, string? sessionTitle)
    {
        if (windows.Count == 0)
            return null;

        var cleaned = SessionLogBuilder.CleanTitle(sessionTitle);
        if (!string.IsNullOrWhiteSpace(cleaned))
        {
            foreach (var window in windows)
            {
                if (TitleMatches(window.Title, cleaned))
                    return window;
            }
        }

        return windows[0];
    }

    internal static bool TitleMatches(string windowTitle, string sessionTitle)
    {
        var candidate = windowTitle.Trim();
        if (string.IsNullOrEmpty(candidate))
            return false;

        const string appSuffix = " - Antigravity";
        if (candidate.EndsWith(appSuffix, StringComparison.OrdinalIgnoreCase))
            candidate = candidate[..^appSuffix.Length].TrimEnd();

        if (string.Equals(candidate, sessionTitle, StringComparison.OrdinalIgnoreCase))
            return true;

        var ellipsisLength = candidate.EndsWith("...", StringComparison.Ordinal) ? 3
            : candidate.EndsWith('…') ? 1 : 0;
        if (ellipsisLength > 0)
        {
            var prefix = candidate[..^ellipsisLength];
            if (!string.IsNullOrWhiteSpace(prefix) &&
                sessionTitle.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<AppWindow> FindAntigravityWindows()
    {
        var pids = new HashSet<uint>();
        foreach (var process in Process.GetProcessesByName("Antigravity"))
        {
            try
            {
                pids.Add((uint)process.Id);
            }
            finally
            {
                process.Dispose();
            }
        }

        if (pids.Count == 0)
            return [];

        var windows = new List<AppWindow>();
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (!pids.Contains(pid) || !IsWindowVisible(hwnd) || GetWindow(hwnd, GwOwner) != 0)
                return true;

            if ((GetWindowLongPtr(hwnd, GwlExStyle) & WsExToolWindow) != 0)
                return true;

            var title = ReadWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title))
                return true;

            windows.Add(new AppWindow(hwnd, pid, title, IsIconic(hwnd)));
            return true;
        }, 0);

        return windows;
    }

    private static bool BringWindowToForeground(AppWindow target)
    {
        if (target.Handle == 0 || !IsWindow(target.Handle))
            return false;

        if (target.IsMinimized || IsIconic(target.Handle))
            ShowWindow(target.Handle, SwRestore);

        AllowSetForegroundWindow(target.ProcessId);
        BringWindowToTop(target.Handle);
        if (SetForegroundWindow(target.Handle) && GetForegroundWindow() == target.Handle)
            return true;

        var foreground = GetForegroundWindow();
        var foregroundThread = foreground != 0 ? GetWindowThreadProcessId(foreground, out _) : 0;
        var currentThread = GetCurrentThreadId();
        var targetThread = GetWindowThreadProcessId(target.Handle, out _);
        var attachedForeground = foregroundThread != 0 && foregroundThread != currentThread &&
            AttachThreadInput(currentThread, foregroundThread, true);
        var attachedTarget = targetThread != 0 && targetThread != currentThread && targetThread != foregroundThread &&
            AttachThreadInput(currentThread, targetThread, true);
        try
        {
            if (IsIconic(target.Handle))
                ShowWindow(target.Handle, SwRestore);
            BringWindowToTop(target.Handle);
            SetForegroundWindow(target.Handle);
        }
        finally
        {
            if (attachedTarget)
                AttachThreadInput(currentThread, targetThread, false);
            if (attachedForeground)
                AttachThreadInput(currentThread, foregroundThread, false);
        }

        return true;
    }

    private static void LaunchUri(string uri)
    {
        using var process = Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
    }

    internal static int SidebarNameMatchRank(string? elementName, string sessionTitle)
    {
        var candidate = elementName?.Trim();
        if (string.IsNullOrEmpty(candidate))
            return 0;

        if (string.Equals(candidate, sessionTitle, StringComparison.OrdinalIgnoreCase))
            return 2;

        if (candidate.StartsWith(sessionTitle, StringComparison.OrdinalIgnoreCase) &&
            candidate.Length > sessionTitle.Length &&
            candidate[sessionTitle.Length] is ' ' or '\r' or '\n' or '\t' or ',' or '·' or '•' or '-' or '—' or '(')
        {
            return 1;
        }

        var ellipsisLength = candidate.EndsWith("...", StringComparison.Ordinal) ? 3
            : candidate.EndsWith('…') ? 1 : 0;
        if (ellipsisLength > 0)
        {
            var prefix = candidate[..^ellipsisLength];
            if (prefix.Length >= 4 && sessionTitle.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return 1;
        }

        return 0;
    }

    private static void SelectAntigravityConversationAsync(AppWindow target, string sessionTitle) =>
        _ = Task.Run(() => TrySelectAntigravityConversation(target.Handle, sessionTitle));

    private static void TrySelectAntigravityConversation(nint hwnd, string sessionTitle)
    {
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            var windowRect = root.Current.BoundingRectangle;
            if (windowRect.IsEmpty || windowRect.Width <= 0)
                return;

            var documents = root.FindAll(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "RootWebArea"),
                new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
            if (documents.Count == 0)
                return;

            var sidebarRightLimit = windowRect.Left + Math.Max(420, windowRect.Width * 0.45);
            var interactiveCondition = new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));

            AutomationElement? best = null;
            var bestRank = 0;

            foreach (AutomationElement document in documents)
            {
                var controls = document.FindAll(TreeScope.Descendants, interactiveCondition);
                foreach (AutomationElement control in controls)
                {
                    if (!IsInSidebar(control, windowRect, sidebarRightLimit))
                        continue;

                    var rank = SidebarNameMatchRank(control.Current.Name, sessionTitle);
                    if (rank > bestRank)
                    {
                        best = control;
                        bestRank = rank;
                        if (bestRank == 2)
                            break;
                    }
                }

                if (bestRank == 2)
                    break;
            }

            if (best is null)
            {
                var textCondition = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text);
                foreach (AutomationElement document in documents)
                {
                    var texts = document.FindAll(TreeScope.Descendants, textCondition);
                    foreach (AutomationElement text in texts)
                    {
                        if (!IsInSidebar(text, windowRect, sidebarRightLimit))
                            continue;

                        var rank = SidebarNameMatchRank(text.Current.Name, sessionTitle);
                        if (rank > bestRank && FindInvokableAncestor(text) is { } ancestor)
                        {
                            best = ancestor;
                            bestRank = rank;
                            if (bestRank == 2)
                                break;
                        }
                    }

                    if (bestRank == 2)
                        break;
                }
            }

            if (best is not null)
                InvokeElement(best);
        }
        catch (Exception error) when (error is ElementNotAvailableException or COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Window activation already succeeded; sidebar switching is best-effort.
        }
    }

    private static bool IsInSidebar(AutomationElement element, Rect windowRect, double sidebarRightLimit)
    {
        if (!element.Current.IsEnabled)
            return false;

        var rect = element.Current.BoundingRectangle;
        return !rect.IsEmpty && rect.Width > 0 && rect.Height > 0 &&
            rect.Left >= windowRect.Left - 8 && rect.Right <= sidebarRightLimit;
    }

    private static AutomationElement? FindInvokableAncestor(AutomationElement element)
    {
        var current = element;
        for (var depth = 0; depth < 4; depth++)
        {
            current = TreeWalker.ControlViewWalker.GetParent(current);
            if (current is null)
                return null;

            if (current.TryGetCurrentPattern(InvokePattern.Pattern, out _) ||
                current.TryGetCurrentPattern(SelectionItemPattern.Pattern, out _))
            {
                return current;
            }
        }

        return null;
    }

    private static void InvokeElement(AutomationElement element)
    {
        if (element.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var scrollObj) &&
            scrollObj is ScrollItemPattern scroll)
        {
            try { scroll.ScrollIntoView(); } catch (InvalidOperationException) { }
        }

        if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var invokeObj) &&
            invokeObj is InvokePattern invoke)
        {
            invoke.Invoke();
            return;
        }

        if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selectObj) &&
            selectObj is SelectionItemPattern select)
        {
            select.Select();
        }
    }

    private static string ReadWindowTitle(nint hwnd)
    {
        var buffer = new StringBuilder(512);
        var length = GetWindowText(hwnd, buffer, buffer.Capacity);
        return length > 0 ? buffer.ToString(0, length) : string.Empty;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hwnd, uint command);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hwnd, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hwnd, int cmdShow);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
