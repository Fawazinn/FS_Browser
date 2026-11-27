using System.Runtime.InteropServices;
using FSBrowser.Models;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;

namespace FSBrowser;

/// <summary>
/// Low-power behaviour: follow Windows Energy Saver, deep-sleep while minimized,
/// Windows efficiency mode (EcoQoS) and periodic crash-safe autosave.
/// </summary>
public sealed partial class MainWindow
{
    private bool _energySaver;
    private bool _isMinimized;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _autosaveTimer;

    /// <summary>Animations run only when Windows allows them and Energy Saver is off.</summary>
    private bool MotionOn => _uiSettings.AnimationsEnabled && !_energySaver;

    private void InitLowPower()
    {
        try
        {
            _energySaver = Windows.System.Power.PowerManager.EnergySaverStatus == Windows.System.Power.EnergySaverStatus.On;
            Windows.System.Power.PowerManager.EnergySaverStatusChanged += (_, _) =>
                DispatcherQueue.TryEnqueue(() =>
                {
                    _energySaver = Windows.System.Power.PowerManager.EnergySaverStatus == Windows.System.Power.EnergySaverStatus.On;
                    if (_energySaver)
                    {
                        SetSweep(false);
                    }

                    EnforceAwakeLimit();
                });
        }
        catch
        {
            // Power APIs unavailable (e.g. some VMs): keep normal behaviour.
        }

        AppWindow.Changed += (window, args) =>
        {
            if (!args.DidPresenterChange && !args.DidSizeChange)
            {
                return;
            }

            bool minimized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
            if (minimized == _isMinimized)
            {
                return;
            }

            _isMinimized = minimized;
            if (minimized)
            {
                _ = EnterDeepSleepAsync();
            }
            else
            {
                ExitDeepSleep();
            }
        };

        // Crash-safe: history, session and window position every 3 minutes (only writes when changed).
        _autosaveTimer = DispatcherQueue.CreateTimer();
        _autosaveTimer.Interval = TimeSpan.FromMinutes(3);
        _autosaveTimer.Tick += (_, _) => SaveSession();
        _autosaveTimer.Start();
    }

    /// <summary>Minimized: suspend every tab that is not playing sound or downloading, and enable efficiency mode.</summary>
    private async Task EnterDeepSleepAsync()
    {
        SetEfficiencyMode(true);

        foreach (BrowserTab tab in _tabs.ToList())
        {
            CoreWebView2? core = tab.WebView?.CoreWebView2;
            if (core is null || tab.IsSleeping || core.IsDocumentPlayingAudio ||
                AllDownloads.Any(d => d.IsInProgress && d.OwnerTabId == tab.Id))
            {
                continue;
            }

            // A WebView can only be suspended while hidden.
            tab.WebView!.Visibility = Visibility.Collapsed;
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            try
            {
                await core.TrySuspendAsync();
            }
            catch
            {
                // Suspend is an optimization only.
            }

            if (!_isMinimized)
            {
                break; // restored while we were working
            }
        }
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _sleepSweepTimer;

    /// <summary>Checks once a minute for background tabs whose grace period has ended.</summary>
    private void StartSleepSweep()
    {
        _sleepSweepTimer = DispatcherQueue.CreateTimer();
        _sleepSweepTimer.Interval = TimeSpan.FromMinutes(1);
        _sleepSweepTimer.Tick += (_, _) => EnforceAwakeLimit();
        _sleepSweepTimer.Start();
    }

    private void ExitDeepSleep()
    {
        SetEfficiencyMode(false);
        if (_activeTab?.WebView is not null)
        {
            CancelSuspendAndResume(_activeTab);
            _activeTab.WebView.Visibility = Visibility.Visible;
        }
    }

    // ---- Windows efficiency mode (EcoQoS) for this process ----

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    private const int ProcessPowerThrottling = 4;
    private const uint ThrottleExecutionSpeed = 0x1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess, int processInformationClass, ref ProcessPowerThrottlingState info, uint size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    private static void SetEfficiencyMode(bool on)
    {
        try
        {
            var state = new ProcessPowerThrottlingState
            {
                Version = 1,
                ControlMask = ThrottleExecutionSpeed,
                StateMask = on ? ThrottleExecutionSpeed : 0
            };
            SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state,
                (uint)Marshal.SizeOf<ProcessPowerThrottlingState>());
        }
        catch
        {
            // Older Windows: no EcoQoS.
        }
    }
}
