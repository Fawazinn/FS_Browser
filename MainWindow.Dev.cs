using FSBrowser.Services;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.Web.WebView2.Core;
using WinRT.Interop;

namespace FSBrowser;

/// <summary>Link context-menu additions and docking of the DevTools window beside the browser.</summary>
public sealed partial class MainWindow
{
    // ------------------------------------------------------------------ context menu: open in new tab

    private void AttachContextMenu(CoreWebView2 core)
    {
        core.ContextMenuRequested += (_, args) =>
        {
            if (!args.ContextMenuTarget.HasLinkUri)
            {
                return;
            }

            string link = args.ContextMenuTarget.LinkUri;
            if (!NavigationHelper.IsAllowedUrl(link))
            {
                return;
            }

            // The engine's own "Open link in new window" would open a window; offer a tab instead.
            for (int i = args.MenuItems.Count - 1; i >= 0; i--)
            {
                if (args.MenuItems[i].Name is "openLinkInNewWindow" or "openLinkInNewTab")
                {
                    args.MenuItems.RemoveAt(i);
                }
            }

            CoreWebView2ContextMenuItem item = core.Environment.CreateContextMenuItem(
                "Open link in new tab", null, CoreWebView2ContextMenuItemKind.Command);
            item.CustomItemSelected += (_, _) =>
                DispatcherQueue.TryEnqueue(async () => await CreateAndSelectTabAsync(link));
            args.MenuItems.Insert(0, item);
        };
    }

    // ------------------------------------------------------------------ DevTools docking (split screen)

    private const double DevToolsShare = 0.38;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _devToolsTimer;
    private IntPtr _devToolsHwnd;
    private Windows.Graphics.RectInt32? _boundsBeforeDock;

    private void InitDevToolsDock()
    {
#if DEBUG
        _devToolsTimer = DispatcherQueue.CreateTimer();
        _devToolsTimer.Interval = TimeSpan.FromMilliseconds(400);
        _devToolsTimer.Tick += (_, _) => PollDevTools();
        _devToolsTimer.Start();
#endif
    }

    private void PollDevTools()
    {
        if (_devToolsHwnd != IntPtr.Zero)
        {
            if (!IsWindow(_devToolsHwnd) || !IsWindowVisible(_devToolsHwnd))
            {
                _devToolsHwnd = IntPtr.Zero;
                RestoreAfterDock();
            }

            return;
        }

        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h))
            {
                return true;
            }

            var sb = new StringBuilder(256);
            GetWindowText(h, sb, sb.Capacity);
            if (sb.ToString().StartsWith("DevTools", StringComparison.OrdinalIgnoreCase) &&
                GetWindowThreadProcessId(h, out uint pid) != 0 && IsOurWebViewProcess(pid))
            {
                found = h;
                return false;
            }

            return true;
        }, IntPtr.Zero);

        if (found != IntPtr.Zero)
        {
            DockDevTools(found);
        }
    }

    private static bool IsOurWebViewProcess(uint pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            return p.ProcessName.Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void DockDevTools(IntPtr devHwnd)
    {
        IntPtr appHwnd = WindowNative.GetWindowHandle(this);
        AppWindow appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(appHwnd));
        DisplayArea area = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Nearest);
        Windows.Graphics.RectInt32 work = area.WorkArea;

        if (appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized } op)
        {
            op.Restore();
        }

        _boundsBeforeDock = new Windows.Graphics.RectInt32(
            appWindow.Position.X, appWindow.Position.Y, appWindow.Size.Width, appWindow.Size.Height);

        int devWidth = (int)(work.Width * DevToolsShare);
        appWindow.MoveAndResize(new Windows.Graphics.RectInt32(work.X, work.Y, work.Width - devWidth, work.Height));
        SetWindowPos(devHwnd, IntPtr.Zero, work.X + work.Width - devWidth, work.Y, devWidth, work.Height,
            SWP_NOZORDER | SWP_SHOWWINDOW);
        _devToolsHwnd = devHwnd;
    }

    private void RestoreAfterDock()
    {
        if (_boundsBeforeDock is { } b)
        {
            IntPtr appHwnd = WindowNative.GetWindowHandle(this);
            AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(appHwnd)).MoveAndResize(b);
            _boundsBeforeDock = null;
        }
    }

    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
