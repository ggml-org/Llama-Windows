using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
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

        private bool _closed;
        private bool _scrollPending;
        private bool _resetPage;

        internal bool IsClosed => _closed;

        internal bool SkippedModel { get; private set; }

        internal Task WhenIdleAsync() => ViewModel.WhenIdleAsync();

        /// <summary>The flow this window presents; injected for tests.</summary>
        public OnboardingViewModel ViewModel { get; }

        /// <summary>
        /// The production constructor used by the startup gate: the real host
        /// (LlamaManager, RuntimeInstaller, the model catalog) with every UI
        /// update marshalled onto this window's UI thread.
        /// </summary>
        public OnboardingWindow()
        {
            // Capture the UI queue, not the Window. Pending VM work (notably
            // EndBusy) still needs to drain in FIFO order after Closed.
            var queue = DispatcherQueue;
            ViewModel = new OnboardingViewModel(
                new OnboardingHost(),
                action => queue.TryEnqueue(() => action()));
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

            LogViewport.SizeChanged += LogViewport_SizeChanged;
            ViewModel.InstallLog.CollectionChanged += InstallLog_CollectionChanged;
            ViewModel.PropertyChanged += ViewModel_PropertyChanged;
            UpdateInstallerTile();
            Closed += OnClosed;

            // Page 1 starts the setup itself: the first install attempt runs
            // with RequireRuntime (see OnboardingViewModel.StartSetupAsync).
            _ = ViewModel.StartSetupAsync();
        }

        private void OnClosed(object sender, WindowEventArgs args)
        {
            _closed = true;
            LogViewport.SizeChanged -= LogViewport_SizeChanged;
            if (_scrollPending)
                RootGrid.LayoutUpdated -= ScrollAfterLayout;
            ViewModel.InstallLog.CollectionChanged -= InstallLog_CollectionChanged;
            ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
            Bindings.StopTracking();
            // The ItemsControl also subscribes directly to the collection.
            LogItems.ItemsSource = null;
            ViewModel.Cancel();
        }

        private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs args)
        {
            switch (args.PropertyName)
            {
                case nameof(OnboardingViewModel.Stage):
                    UpdateInstallerTile();
                    RequestScroll(resetPage: true);
                    break;
                case nameof(OnboardingViewModel.ErrorText) when ViewModel.HasError:
                    RequestScroll(resetPage: true);
                    break;
            }
        }

        private void LogViewport_SizeChanged(object sender, SizeChangedEventArgs args)
        {
            LogScroller.Width = args.NewSize.Width;
            LogScroller.Height = args.NewSize.Height;
            RequestScroll();
        }

        private void InstallLog_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
            => RequestScroll();

        // CollectionChanged precedes layout. Coalesce each burst of lines and
        // any stage/viewport changes, then use the newly arranged scroll range.
        private void RequestScroll(bool resetPage = false)
        {
            _resetPage |= resetPage;
            if (_scrollPending) return;
            _scrollPending = true;
            RootGrid.LayoutUpdated += ScrollAfterLayout;
        }

        private void ScrollAfterLayout(object? sender, object args)
        {
            if (_closed) return;
            RootGrid.LayoutUpdated -= ScrollAfterLayout;
            _scrollPending = false;
            if (_resetPage)
            {
                BodyScroller.ChangeView(null, 0, null, disableAnimation: true);
                if (ViewModel.HasError)
                    ErrorScroller.ChangeView(null, 0, null, disableAnimation: true);
            }
            if (ViewModel.ShowServerPage && ViewModel.ShowInstallLog)
                LogScroller.ChangeView(_resetPage ? 0 : null, LogScroller.ScrollableHeight, null, disableAnimation: true);
            _resetPage = false;
        }

        private void UpdateInstallerTile()
        {
            // Preserve the Mica surface; only the installer tile turns red.
            if (ViewModel.Stage is OnboardingStage.RuntimeRecovery
                or OnboardingStage.DownloadingRuntime
                or OnboardingStage.AwaitingRuntimeInstall)
            {
                InstallerLogoTile.Background = (Brush)RootGrid.Resources["RuntimeTileBrush"];
            }
            else
            {
                InstallerLogoTile.ClearValue(Border.BackgroundProperty);
            }
        }

        private void ResolveCardLogo(object sender, object args)
        {
            if (!_closed && sender is Image { Tag: OnboardingModelCard card } image)
                image.Source = ModelItem.ResolveLogoOrGeneric(
                    card.Brand, card.FamilyName, image.ActualTheme == ElementTheme.Dark);
        }

        private void Configure()
        {
            var presenter = (OverlappedPresenter)AppWindow.Presenter;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            // Users must be able to return from a vendor installer or browser.
            AppWindow.IsShownInSwitchers = true;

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
        {
            if (!_closed)
                _ = ViewModel.RunPrimaryActionAsync();
        }

        private void InstallRuntime_Click(object sender, RoutedEventArgs e)
        {
            if (!_closed && sender is FrameworkElement { Tag: OnboardingRuntimeChoice choice })
                _ = ViewModel.InstallRuntimeAsync(choice.Option);
        }

        private void OpenDownloadPage_Click(object sender, RoutedEventArgs e)
        {
            if (!_closed && sender is FrameworkElement { Tag: OnboardingRuntimeChoice choice })
                ViewModel.OpenDownloadPage(choice);
        }

        private void SelectCard_Click(object sender, RoutedEventArgs e)
        {
            if (!_closed && sender is FrameworkElement { Tag: OnboardingModelCard card })
                _ = ViewModel.SelectCardAsync(card);
        }

        private void RetryModel_Click(object sender, RoutedEventArgs e)
        {
            if (!_closed)
                _ = ViewModel.RetryModelAsync();
        }

        private void ChooseDifferentModel_Click(object sender, RoutedEventArgs e)
        {
            if (!_closed)
                _ = ViewModel.ChooseDifferentModelAsync();
        }

        private void SkipModel_Click(object sender, RoutedEventArgs e)
        {
            // Recheck the live stage and busy guard, not the last rendered visibility.
            if (_closed || !ViewModel.ShowSkipModel) return;
            SkippedModel = true;
            Close();
        }

        private void Finish_Click(object sender, RoutedEventArgs e)
        {
            if (!_closed && ViewModel.ShowCompletion)
                Close();
        }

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
