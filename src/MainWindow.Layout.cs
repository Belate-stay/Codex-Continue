using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;

namespace CodexContinue;

public partial class MainWindow
{
    internal const double DefaultMinWidth = 1140, DefaultMinHeight = 800;
    WindowState _stateBeforeMinimize = WindowState.Normal;

    void BtnMaximize_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    void UpdateWindowCaption()
    {
        bool maximized = WindowState == WindowState.Maximized;
        if (WindowState != WindowState.Minimized) _stateBeforeMinimize = WindowState;
        MaximizeGlyph.Text = maximized ? "\uE923" : "\uE922";
        BtnMaximize.ToolTip = Loc.T(maximized ? "window.restore" : "window.maximize");
        System.Windows.Automation.AutomationProperties.SetName(BtnMaximize, (string)BtnMaximize.ToolTip);
        var chrome = WindowChrome.GetWindowChrome(this);
        if (chrome != null)
        {
            if (chrome.IsFrozen) { chrome = (WindowChrome)chrome.Clone(); WindowChrome.SetWindowChrome(this, chrome); }
            chrome.ResizeBorderThickness = new Thickness(maximized ? 0 : 6);
        }
        if (maximized) Dispatcher.BeginInvoke(new Action(UpdateMaximizedInsets), DispatcherPriority.Loaded);
        else LayoutRoot.Margin = new Thickness(0);
    }

    void UpdateMaximizedInsets()
    {
        if (WindowState != WindowState.Maximized) return;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var monitor = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfo(Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST), ref monitor)) return;
        if (!Native.GetWindowRect(hwnd, out var bounds)) return;
        double scale = Math.Max(96, Native.GetDpiForWindow(hwnd)) / 96d;
        // Keep all content inside the work area while Windows retains its invisible resize frame.
        LayoutRoot.Margin = new Thickness(Math.Max(0, monitor.rcWork.Left - bounds.Left) / scale,
            Math.Max(0, monitor.rcWork.Top - bounds.Top) / scale, Math.Max(0, bounds.Right - monitor.rcWork.Right) / scale,
            Math.Max(0, bounds.Bottom - monitor.rcWork.Bottom) / scale);
    }

    void FitInitialWindowToMonitor(IntPtr hwnd)
    {
        var monitor = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfo(Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST), ref monitor)) return;
        double scale = Math.Max(96, Native.GetDpiForWindow(hwnd)) / 96d;
        double width = (monitor.rcWork.Right - monitor.rcWork.Left) / scale;
        double height = (monitor.rcWork.Bottom - monitor.rcWork.Top) / scale;
        MinWidth = Math.Min(DefaultMinWidth, width);
        MinHeight = Math.Min(DefaultMinHeight, height);
        Width = Math.Min(Math.Max(Width, MinWidth), width);
        Height = Math.Min(Math.Max(Height, MinHeight), height);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!IsInitialized) return;
        foreach (var element in new UIElement[] { SplashTitle, SplashTitleShadow, BtnStart }.Concat(LoadDots.Children.OfType<UIElement>()))
            if (element.CacheMode is BitmapCache) element.CacheMode = new BitmapCache { RenderAtScale = newDpi.DpiScaleX };
        Dispatcher.BeginInvoke(new Action(() => { UpdateMaximizedInsets(); ApplyWindowLayout(LayoutRoot.RenderSize); }), DispatcherPriority.Loaded);
    }

    void RootLayout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsInitialized && _modeButtons != null) ApplyWindowLayout(e.NewSize);
    }

    void ApplyWindowLayout(Size size)
    {
        if (size.Width <= 0 || size.Height <= 0) return;
        double width = size.Width;
        double height = size.Height;
        bool compact = width < 960;
        bool wide = width >= 1500 && height >= 860;
        bool shortWin = !compact && height < 640;

        double outerX = wide ? 26 : 20;
        double outerBottom = wide ? 20 : 16;
        double gap = wide ? 20 : 16;

        TitleBrandRow.Margin = new Thickness(outerX, 0, 0, 0);
        RunModeTrack.Margin = new Thickness(outerX, 0, 0, 0);
        ToolsTrackWrap.Margin = new Thickness(0, 0, outerX, 0);

        HeroCard.Margin = new Thickness(outerX, shortWin ? 2 : 4, outerX, 0);
        HeroCard.Padding = shortWin ? new Thickness(20, 10, 20, 12)
            : wide ? new Thickness(30, 18, 30, 20)
            : new Thickness(24, 14, 24, 16);
        QuotaTrack.Margin = new Thickness(0, shortWin ? 8 : wide ? 14 : 12, 0, 0);
        ApplyQuotaHeroFontSize();

        if (compact)
        {
            RunScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            RunPage.VerticalAlignment = VerticalAlignment.Top;
            RunPage.MinHeight = Math.Max(0, height - 102);
        }
        else
        {
            RunScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            RunPage.VerticalAlignment = VerticalAlignment.Stretch;
            RunPage.MinHeight = 0;
            RunScroll.ScrollToTop();
        }

        double statusWidth = Math.Clamp((width - outerX * 2 - gap) * 0.34, 300, 460);
        CardsRow.Margin = new Thickness(outerX, shortWin ? 10 : 12, outerX, outerBottom);
        CardsRow.MinHeight = 0;
        CardsRow.ColumnDefinitions[0].Width = compact ? new GridLength(1, GridUnitType.Star) : new GridLength(statusWidth);
        CardsRow.ColumnDefinitions[1].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        CardsRow.RowDefinitions[0].Height = compact ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        Grid.SetRow(StatusCard, compact ? 1 : 0);
        Grid.SetColumn(CommandCard, compact ? 0 : 1);
        StatusCard.MinHeight = compact ? 320 : 0;
        CommandCard.MinHeight = compact ? 420 : 0;
        StatusCard.Margin = compact ? new Thickness(0, 16, 0, 0) : new Thickness(0);
        CommandCard.Margin = compact ? new Thickness(0) : new Thickness(gap, 0, 0, 0);

        double commandInnerWidth = (compact ? width - outerX * 2 : width - outerX * 2 - gap - statusWidth) - 44;
        bool stackTabs = commandInnerWidth < 540;
        Grid.SetRow(TaskTabsHost, stackTabs ? 1 : 0);
        Grid.SetColumn(TaskTabsHost, stackTabs ? 0 : 1);
        Grid.SetColumnSpan(TaskTabsHost, stackTabs ? 2 : 1);
        TaskTabsHost.HorizontalAlignment = stackTabs ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        TaskTabsHost.Margin = stackTabs ? new Thickness(0, 10, 0, 0) : new Thickness(12, 0, 0, 0);

        // Collapse the two strategy switch tiles cleanly to 1 column at narrow command widths.
        bool stackStrategy = commandInnerWidth < 480;
        StrategyGrid.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
        StrategyGrid.ColumnDefinitions[1].Width = stackStrategy ? new GridLength(0) : new GridLength(10);
        StrategyGrid.ColumnDefinitions[2].Width = stackStrategy ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        StrategyGrid.RowDefinitions[1].Height = stackStrategy ? new GridLength(8) : new GridLength(0);
        Grid.SetRow(MultiPromptTile, stackStrategy ? 2 : 0);
        Grid.SetColumn(MultiPromptTile, stackStrategy ? 0 : 2);

        UpdatePromptBoxHeight();
        Dispatcher.BeginInvoke(new Action(() =>
        {
            PositionTaskTabPill(animate: false);
            PositionPromptStepPill(animate: false);
            UpdatePromptBoxHeight();
        }), DispatcherPriority.Loaded);

        double settingsX = wide ? 64 : compact ? 24 : 48;
        SettingsContent.Margin = new Thickness(settingsX, 12, settingsX, wide ? 64 : 52);
        LogCard.Margin = new Thickness(outerX, 4, outerX, outerBottom);

        foreach (var label in new[] { LblTheme, LblAccent, LblTransparency, LblLang, LblLogMode })
        {
            var row = (Grid)label.Parent;
            PairLayout(row, label, (FrameworkElement)row.Children[1], compact, new GridLength(160), new GridLength(1, GridUnitType.Star));
            if (!compact) ((FrameworkElement)row.Children[1]).Margin = new Thickness(0, 10, 0, 10);
        }
        LogModeHint.Margin = compact ? new Thickness(0, 6, 0, 4) : new Thickness(160, 0, 0, 4);
        var reconnectLabel = (FrameworkElement)LblReconnectFrequency.Parent;
        var reconnectGrid = (Grid)reconnectLabel.Parent;
        var reconnectRight = (FrameworkElement)reconnectGrid.Children[1];
        PairLayout(reconnectGrid, reconnectLabel, reconnectRight, compact, new GridLength(160), new GridLength(1, GridUnitType.Star));
        reconnectLabel.Margin = compact ? new Thickness(0, 6, 0, 0) : new Thickness(0, 10, 16, 0);
        reconnectRight.Margin = compact ? new Thickness(0, 8, 0, 0) : new Thickness(0);

        var frequencyLabel = (FrameworkElement)LblDetectionFrequency.Parent;
        var frequencyGrid = (Grid)frequencyLabel.Parent;
        var frequencies = (FrameworkElement)frequencyGrid.Children[1];
        PairLayout(frequencyGrid, frequencyLabel, frequencies, compact, new GridLength(160), new GridLength(1, GridUnitType.Star));
        frequencyLabel.Margin = compact ? new Thickness(0, 6, 0, 0) : new Thickness(0, 10, 16, 0);
        frequencies.Margin = compact ? new Thickness(0, 8, 0, 0) : new Thickness(0);
        double settingsInnerW = Math.Min(width, 1360 + settingsX * 2);
        ReconnectFrequencyOptions.Width = Math.Min(480, Math.Max(0, settingsInnerW - (compact ? 104 : 328)));
        foreach (var label in new[] { LblIdleFrequency, LblRunningFrequency })
        {
            var row = (Grid)label.Parent;
            var options = (FrameworkElement)row.Children[1];
            PairLayout(row, label, options, compact, new GridLength(1, GridUnitType.Star), GridLength.Auto);
            options.Width = Math.Min(480, Math.Max(0, settingsInnerW - (compact ? 104 : 328)));
            options.Margin = compact ? new Thickness(0, 8, 0, 0) : new Thickness(0);
        }

        var version = (StackPanel)ValVersion.Parent;
        var about = (Grid)version.Parent;
        if (about.RowDefinitions.Count == 0) { about.RowDefinitions.Add(new()); about.RowDefinitions.Add(new() { Height = GridLength.Auto }); }
        about.ColumnDefinitions[2].Width = compact ? new GridLength(0) : GridLength.Auto;
        version.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
        version.Margin = compact ? new Thickness(16, 0, 0, 0) : new Thickness(16, 0, 16, 0);
        ValVersion.TextAlignment = UpdateCheckStatus.TextAlignment = TextAlignment.Right;
        UpdateCheckStatus.Margin = compact ? new Thickness(0, 6, 0, 0) : new Thickness(16, 0, 0, 0);
        Grid.SetRow(BtnCheckUpdates, compact ? 1 : 0);
        Grid.SetColumn(BtnCheckUpdates, compact ? 0 : 2);
        Grid.SetColumnSpan(BtnCheckUpdates, compact ? 3 : 1);
        BtnCheckUpdates.HorizontalAlignment = HorizontalAlignment.Right;
        BtnCheckUpdates.Margin = compact ? new Thickness(0, 12, 0, 0) : new Thickness(0);

        double bodyHeight = Math.Max(0, height - 48);
        double titleSize = width < 720 ? 44 : width < 960 ? 56 : 70;
        SplashTitle.FontSize = SplashTitleShadow.FontSize = titleSize;
        SplashTitle.Margin = SplashTitleShadow.Margin = new Thickness(0, 0, 0, Math.Min(150, bodyHeight * .22));
        BtnStart.Margin = BtnLink.Margin = new Thickness(0, Math.Min(382, bodyHeight * .56), 0, 0);
        ConnectTitle.FontSize = width < 960 ? 30 : 38;
        ConnectHeading.Margin = new Thickness(0, Math.Min(190, bodyHeight * .28), 0, 0);
        LoadDotsHost.Width = LoadDotsHost.Height = Math.Clamp(bodyHeight * .24, 96, 160);
        double center = Math.Min(bodyHeight * .72, bodyHeight - 110);
        LoadDotsHost.Margin = new Thickness(0, Math.Max(0, 2 * center - bodyHeight), 0, 0);
        ConvoPick.IsDropDownOpen = false;
        UpdateNavigation(animate: false);
        UpdateSettingsCardClips();
    }

    void SettingsScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateSettingsCardClips();

    void SettingsScroll_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateSettingsCardClips();

    internal void UpdateSettingsCardClips()
    {
        if (SettingsScroll == null || SettingsPage == null || SettingsPage.Visibility != Visibility.Visible)
        {
            if (SettingsScroll != null) SettingsScroll.OpacityMask = null;
            return;
        }
        double scrollW = SettingsScroll.ViewportWidth > 0 ? SettingsScroll.ViewportWidth : SettingsScroll.ActualWidth;
        double scrollH = SettingsScroll.ViewportHeight > 0 ? SettingsScroll.ViewportHeight : SettingsScroll.ActualHeight;
        if (scrollH <= 0 || scrollW <= 0) return;

        SettingsScroll.OpacityMask = null;

        // Inset top clip plane slightly below scroll edge so the 16px rounded top corners stay unbroken without fading.
        const double clipLineY = 4.0;
        foreach (var card in new[] { GeneralSettingsCard, ConnectionSettingsCard, AdvancedSettingsCard, AboutSettingsCard })
        {
            if (card == null) continue;
            card.Clip = null;
            card.ApplyTemplate();
            var casterWrap = card.Template?.FindName("CardCasterWrap", card) as FrameworkElement;
            var caster = card.Template?.FindName("CardCaster", card) as Border;
            var face = card.Template?.FindName("CardFace", card) as Border;
            double w = card.ActualWidth, h = card.ActualHeight;
            if (w <= 0 || h <= 0)
            {
                if (face != null) face.Clip = null;
                if (casterWrap != null) { casterWrap.Visibility = Visibility.Visible; casterWrap.Opacity = 1.0; }
                if (caster != null) { caster.Margin = new Thickness(0); caster.CornerRadius = new CornerRadius(16); }
                continue;
            }
            double topY = card.TranslatePoint(new Point(0, 0), SettingsScroll).Y;
            if (topY < clipLineY)
            {
                double cut = Math.Min(h, clipLineY - topY);
                double remain = Math.Max(0, h - cut);
                if (remain <= 0.5)
                {
                    if (face != null) face.Clip = Geometry.Empty;
                    if (casterWrap != null) casterWrap.Visibility = Visibility.Collapsed;
                }
                else
                {
                    double r = Math.Min(16.0, remain * 0.5);
                    if (face != null)
                        face.Clip = new RectangleGeometry(new Rect(0, cut, w, remain), r, r);
                    if (casterWrap != null)
                    {
                        casterWrap.Visibility = Visibility.Visible;
                        casterWrap.Opacity = remain < 28.0 ? Math.Clamp(remain / 28.0, 0.0, 1.0) : 1.0;
                    }
                    if (caster != null)
                    {
                        caster.Margin = new Thickness(0, cut, 0, 0);
                        caster.CornerRadius = new CornerRadius(r, r, r, r);
                    }
                }
            }
            else
            {
                if (face != null) face.Clip = null;
                if (casterWrap != null) { casterWrap.Visibility = Visibility.Visible; casterWrap.Opacity = 1.0; }
                if (caster != null) { caster.Margin = new Thickness(0); caster.CornerRadius = new CornerRadius(16); }
            }
        }
    }

    void ApplyQuotaHeroFontSize(bool? forceOffline = null)
    {
        bool offline = forceOffline ?? (_snap.UsedPercent is null && _snap.State == QuotaState.Unknown);
        if (offline)
        {
            QuotaPct.FontSize = 36;
            QuotaPct.LineHeight = 40;
            return;
        }
        double w = LayoutRoot.RenderSize.Width > 0 ? LayoutRoot.RenderSize.Width : Width;
        double h = LayoutRoot.RenderSize.Height > 0 ? LayoutRoot.RenderSize.Height : Height;
        double heroSize = w >= 1500 && h >= 860 ? 74 : w >= 960 && h < 640 ? 54 : 66;
        QuotaPct.FontSize = heroSize;
        QuotaPct.LineHeight = heroSize - 4;
    }

    void CommandBodyScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_bannerHeightAnimating) UpdatePromptBoxHeight();
    }

    double ComputeTargetPromptBoxHeight(bool bannerVisible, double bannerHeightOverride = -1)
    {
        double w = LayoutRoot.RenderSize.Width > 0 ? LayoutRoot.RenderSize.Width : Width;
        double h = LayoutRoot.RenderSize.Height > 0 ? LayoutRoot.RenderSize.Height : Height;
        if (w < 960) return 116;

        double bodyH = CommandBodyScroll.ActualHeight > 0
            ? CommandBodyScroll.ActualHeight
            : Math.Max(220, h - 102 - (HeroCard.ActualHeight > 0 ? HeroCard.ActualHeight : 112) - 126);
        double convoH = ConvoRow.Visibility == Visibility.Visible
            ? (ConvoRow.ActualHeight > 0 ? ConvoRow.ActualHeight : 40) + 10
            : 0;
        double stratH = StrategyGrid.ActualHeight > 0 ? StrategyGrid.ActualHeight : 54;
        double bannerH = 0;
        if (bannerVisible)
        {
            double innerBannerH = bannerHeightOverride >= 0
                ? bannerHeightOverride
                : (QueueNoContinueBanner.ActualHeight > 0 ? QueueNoContinueBanner.ActualHeight : 32);
            bannerH = innerBannerH + 10;
        }
        double queueHeaderH = (QueueHeaderGrid.ActualHeight > 0 ? QueueHeaderGrid.ActualHeight : 32) + 18;
        double attachH = (AttachRowGrid.ActualHeight > 0 ? AttachRowGrid.ActualHeight : 50) + 8;
        double used = convoH + stratH + bannerH + queueHeaderH + attachH + 16;
        return Math.Max(92, Math.Floor(bodyH - used));
    }

    void UpdatePromptBoxHeight()
    {
        if (!IsInitialized || BoxPrompt == null) return;
        double target = ComputeTargetPromptBoxHeight(QueueNoContinueBanner.Visibility == Visibility.Visible);
        if (double.IsNaN(BoxPrompt.Height) || Math.Abs(BoxPrompt.Height - target) >= 1)
        {
            BoxPrompt.BeginAnimation(HeightProperty, null);
            BoxPrompt.Height = target;
        }
    }

    static void PairLayout(Grid row, FrameworkElement label, FrameworkElement choices, bool compact, GridLength labelWidth, GridLength choicesWidth)
    {
        if (row.RowDefinitions.Count == 0)
        {
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
            row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        }
        row.RowDefinitions[0].Height = compact ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        row.ColumnDefinitions[0].Width = compact ? new GridLength(1, GridUnitType.Star) : labelWidth;
        row.ColumnDefinitions[1].Width = compact ? new GridLength(0) : choicesWidth;
        Grid.SetRow(choices, compact ? 1 : 0);
        Grid.SetColumn(choices, compact ? 0 : 1);
        label.Margin = compact ? new Thickness(0, 12, 0, 0) : new Thickness(0);
        choices.Margin = compact ? new Thickness(0, 8, 0, 12) : new Thickness(0);
    }
}
