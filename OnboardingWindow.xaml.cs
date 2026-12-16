using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;
using WinRT.Interop;

namespace LlamaApp.Views
{
    /// <summary>
    /// The first-run onboarding window (see
    /// <see cref="OnboardingPresentation.ShouldShowOnboarding"/>): two pages —
    /// llama.cpp server setup and starter model selection/download — in a
    /// small centered dialog styled like <see cref="SettingsWindow"/>. Thin on
    /// purpose: every action forwards to <see cref="OnboardingViewModel"/>,
    /// which owns the flow behind <see cref="IOnboardingHost"/>; closing the
    /// window cancels whatever is in flight.
    /// </summary>
    public sealed partial class OnboardingWindow : Window
    {
        // Onboarding window size in DIPs, centered on the cursor's monitor.
        // AppWindow sizes/positions are in PHYSICAL pixels, so the DIPs are
        // scaled by that monitor's DPI before Resize/Move (same rule as
        // SettingsWindow) and clamped to the work area so small screens fit.
        private const int WindowWidthDips = 960;
        private const int WindowHeightDips = 700;

        /// <summary>The flow this window presents; injected for tests.</summary>
        public OnboardingViewModel ViewModel { get; }

        /// <summary>
        /// The production constructor used by the startup gate: the real host
        /// (LlamaManager, RuntimeInstaller, the model catalog) with every UI
        /// update marshalled onto this window's UI thread.
        /// </summary>
        public OnboardingWindow()
        {
            ViewModel = new OnboardingViewModel(
                new OnboardingHost(),
                action => DispatcherQueue.TryEnqueue(() => action()));
            Initialize();
        }

        /// <summary>Test/injection constructor: an already-built view model.</summary>
        internal OnboardingWindow(OnboardingViewModel viewModel)
        {
            ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
            Initialize();
        }

        private void Initialize()
        {
            InitializeComponent();
            Title = "Welcome to Llama";
            Configure();
            SizeAndCenterOnScreen();

            // Extend Mica/content into the titlebar area and register the
            // AppTitleBar element as the drag region (SettingsWindow chrome).
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);

            // Keep the live installer log pinned to its newest line.
            ViewModel.InstallLog.CollectionChanged += (_, _) =>
                LogScroller.ChangeView(null, LogScroller.ScrollableHeight, null);

            // Resolve brand images only on this real WinUI thread. The view
            // model and its tests never construct WinRT image objects.
            ViewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(OnboardingViewModel.Cards))
                    ResolveCardLogos();
            };
            ResolveCardLogos();

            ViewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(OnboardingViewModel.Stage))
                    UpdateBackground();
            };
            UpdateBackground();

            // Closing the window cancels whatever is in flight — the
            // ViewModel owns the cancellation source and reports the
            // interruption as paused, never as a failure.
            Closed += (_, _) => ViewModel.Cancel();

            // Page 1 starts the setup itself: the first install attempt runs
            // with RequireRuntime (see OnboardingViewModel.StartSetupAsync).
            _ = ViewModel.StartSetupAsync();
        }

        private void UpdateBackground()
        {
            // Keep the app's Mica background. Only the installer logo tile
            // changes to error red while the runtime is unresolved.
            RootGrid.Background = null;
            if (ViewModel.Stage is OnboardingStage.RuntimeRecovery
                or OnboardingStage.DownloadingRuntime
                or OnboardingStage.AwaitingRuntimeInstall)
            {
                InstallerLogoTile.Background = new SolidColorBrush(Color.FromArgb(0xFF, 0xB9, 0x1C, 0x1C));
            }
            else
            {
                InstallerLogoTile.ClearValue(Border.BackgroundProperty);
            }
        }

        private void ResolveCardLogos()
        {
            foreach (var card in ViewModel.Cards)
                card.Logo ??= ModelItem.ResolveLogoOrGeneric(card.Brand);
        }

        private void Configure()
        {
            var presenter = (OverlappedPresenter)AppWindow.Presenter;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            // Don't appear in Alt-Tab / taskbar switcher — it's a child dialog
            // of the tray app, not a standalone top-level window.
            AppWindow.IsShownInSwitchers = false;

            // Keep the border + titlebar (caption buttons) but let the Mica
            // backdrop fill the titlebar area.
            presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: true);

            // Pin the corner radius to the standard 8px "round" style.
            WindowCorners.ApplyRound8(this);
        }

        private void SizeAndCenterOnScreen()
        {
            var cursor = GetCursorPos(out var pt) ? pt : new POINT();
            var hmon = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            GetMonitorInfo(hmon, ref mi);

            int workWidth = mi.rcWork.Right - mi.rcWork.Left;
            int workHeight = mi.rcWork.Bottom - mi.rcWork.Top;

            // DIP size → physical pixels at this monitor's DPI (default 96 =
            // 100% scaling if the query fails), clamped to the work area with
            // a small margin so very small screens still fit the window.
            uint dpiX = 96, dpiY = 96;
            GetDpiForMonitor(hmon, MDT_EFFECTIVE_DPI, out dpiX, out dpiY);
            int width = Math.Min((int)Math.Round(WindowWidthDips * dpiX / 96.0), (int)(workWidth * 0.92));
            int height = Math.Min((int)Math.Round(WindowHeightDips * dpiY / 96.0), (int)(workHeight * 0.92));

            AppWindow.Resize(new SizeInt32(width, height));
            int x = mi.rcWork.Left + (workWidth - width) / 2;
            int y = mi.rcWork.Top + (workHeight - height) / 2;
            AppWindow.Move(new PointInt32(x, y));
        }

        // ---- Actions: thin forwards into the ViewModel ----

        private void PrimaryAction_Click(object sender, RoutedEventArgs e)
            => _ = ViewModel.RunPrimaryActionAsync();

        private void InstallRuntime_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: OnboardingRuntimeChoice choice })
                _ = ViewModel.InstallRuntimeAsync(choice.Option);
        }

        private void OpenDownloadPage_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: OnboardingRuntimeChoice choice })
                ViewModel.OpenDownloadPage(choice);
        }

        private void SelectCard_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: OnboardingModelCard card })
                _ = ViewModel.SelectCardAsync(card);
        }

        private void RetryModel_Click(object sender, RoutedEventArgs e)
            => _ = ViewModel.RetryModelAsync();

        private void ChooseDifferentModel_Click(object sender, RoutedEventArgs e)
            => _ = ViewModel.ChooseDifferentModelAsync();

        private void Finish_Click(object sender, RoutedEventArgs e)
            => Close();

        // ---- Win32: center on the cursor's monitor (SettingsWindow chrome) ----

        private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO mi);

        [DllImport("shcore.dll", ExactSpelling = true)]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        private const int MDT_EFFECTIVE_DPI = 0;

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out POINT lpPoint);
    }
}
