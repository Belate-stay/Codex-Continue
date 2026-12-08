using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace CodexContinue;

/// <summary>
/// Multi-conversation (1-3 slots) & queued-prompt (1-3 steps per conversation) UI synchronization.
/// Preserves Version 1.0's quiet borderless aesthetic with iOS / Windows 11 Fluent motion.
/// </summary>
public partial class MainWindow
{
    public const int MaxTasks = 3;

    public ObservableCollection<ContinueTask> TaskList { get; } = new();

    int _activeTaskIndex;
    bool _syncingTaskUi;
    bool _pendingThreadRefresh;
    int _strategyAnimRevision;
    FrameworkElement? _activeStrategyPanel;
    bool _bannerHeightAnimating;
    Storyboard? _bannerStoryboard;
    int _taskTabAnimRev;
    int _promptStepAnimRev;
    int _swappedPromptIndex = -1;
    int _swappedPromptDelta;
    FrameTicker? _taskCapsuleTicker;
    FrameTicker? _taskPillTicker;
    FrameTicker? _stepCapsuleTicker;
    FrameTicker? _stepPillTicker;

    bool IsTaskTabsAnimating => _taskCapsuleTicker != null || _taskPillTicker != null;
    bool IsPromptStepsAnimating => _stepCapsuleTicker != null || _stepPillTicker != null;

    sealed class FrameTicker
    {
        readonly Stopwatch _sw = new();
        readonly double _durationMs;
        readonly Action<double, double> _onFrame;
        readonly Action _onComplete;
        bool _active;

        public FrameTicker(double durationMs, Action<double, double> onFrame, Action onComplete)
        {
            _durationMs = Math.Max(1, durationMs);
            _onFrame = onFrame;
            _onComplete = onComplete;
        }

        public void Start()
        {
            _active = true;
            _sw.Restart();
            _onFrame(0, 0);
            CompositionTarget.Rendering += OnRender;
        }

        public void Cancel()
        {
            if (!_active) return;
            _active = false;
            CompositionTarget.Rendering -= OnRender;
            _sw.Stop();
        }

        void OnRender(object? sender, EventArgs e)
        {
            if (!_active) return;
            double elapsed = _sw.Elapsed.TotalMilliseconds;
            double u = Math.Clamp(elapsed / _durationMs, 0, 1);
            _onFrame(elapsed, u);
            if (u >= 1)
            {
                _active = false;
                CompositionTarget.Rendering -= OnRender;
                _sw.Stop();
                _onComplete();
            }
        }
    }

    sealed class TaskTabMeta(ContinueTask model, Border pill, Button tabBtn, Ellipse dot, TextBlock label, Button? closeBtn)
    {
        public ContinueTask Model { get; } = model;
        public Border Pill { get; } = pill;
        public Button TabBtn { get; } = tabBtn;
        public Ellipse Dot { get; } = dot;
        public TextBlock Label { get; } = label;
        public Button? CloseBtn { get; } = closeBtn;
        public bool? InkCovered { get; set; }
    }

    sealed class StepTabMeta(QueuedPromptItem model, Border pill, Button tabBtn, Ellipse dot, TextBlock label, Button? closeBtn)
    {
        public QueuedPromptItem Model { get; } = model;
        public Border Pill { get; } = pill;
        public Button TabBtn { get; } = tabBtn;
        public Ellipse Dot { get; } = dot;
        public TextBlock Label { get; } = label;
        public Button? CloseBtn { get; } = closeBtn;
        public bool? InkCovered { get; set; }
    }

    sealed record GhostSpec(double X, double Y, double Width, double Height, Border Visual);

    readonly List<TaskTabMeta> _taskTabMetas = new();
    readonly List<StepTabMeta> _stepTabMetas = new();

    internal ContinueTask ActiveTask
    {
        get
        {
            if (TaskList.Count == 0) TaskList.Add(new ContinueTask { QuotaContinueEnabled = true });
            _activeTaskIndex = Math.Clamp(_activeTaskIndex, 0, TaskList.Count - 1);
            return TaskList[_activeTaskIndex];
        }
    }

    internal QueuedPromptItem ActivePromptItem => ActiveTask.EnsureActivePromptItem();

    void InitTasks()
    {
        TaskList.Clear();
        var seenThreads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_settings.Tasks is { Count: > 0 } saved)
        {
            foreach (var raw in saved.Take(MaxTasks))
            {
                var task = raw.CloneForSave();
                if (!string.IsNullOrWhiteSpace(task.ThreadId) && !seenThreads.Add(task.ThreadId))
                {
                    task.ThreadId = null;
                    task.ThreadName = "";
                }
                TaskList.Add(task);
            }
        }
        if (TaskList.Count == 0)
            TaskList.Add(new ContinueTask { QuotaContinueEnabled = true, MultiPromptEnabled = false });

        _activeTaskIndex = 0;
        LoadActiveTaskToUi(animate: false);
        RebuildTaskTabs(animatePill: false);
    }

    internal void SwitchActiveTask(int index, bool animate = true)
    {
        if (index < 0 || index >= TaskList.Count || index == _activeTaskIndex) return;
        int direction = index > _activeTaskIndex ? 1 : -1;
        ConvoPick.IsDropDownOpen = false;
        _activeTaskIndex = index;
        LoadActiveTaskToUi(animate, direction);
        UpdateTaskTabSelectionVisuals(animatePill: animate);
        UpdateCommandState();
    }

    internal void AddTaskSlot()
    {
        if (_armed || TaskList.Count >= MaxTasks) return;
        bool canAnimate = IsLoaded && TaskTabsHost != null && TaskTabsHost.IsVisible && TaskTabsPanel != null
            && TaskTabsViewport != null && SystemParameters.ClientAreaAnimation;
        double oldHostW = canAnimate ? TaskTabsHost!.ActualWidth : 0;
        var (fromX, fromW, hadPill) = SnapshotPillBox(TaskTabPill);
        Dictionary<ContinueTask, double>? oldPositions = canAnimate && oldHostW > 0 ? CaptureTaskTabPositions() : null;

        var added = new ContinueTask { QuotaContinueEnabled = true, MultiPromptEnabled = false };
        TaskList.Add(added);
        ConvoPick.IsDropDownOpen = false;
        _activeTaskIndex = TaskList.Count - 1;
        LoadActiveTaskToUi(canAnimate, direction: 1);

        if (!canAnimate || oldHostW <= 0)
            RebuildTaskTabs(animatePill: false);
        else
            AnimateTaskTabsMorph(addedItem: added, deletedGhost: null, oldPositions: oldPositions, oldHostW: oldHostW, fromX: fromX, fromW: fromW, hadPill: hadPill);

        SaveTasks();
        UpdateCommandState();
    }

    internal void RemoveTaskSlot(int index)
    {
        if (_armed || TaskList.Count <= 1 || index < 0 || index >= TaskList.Count) return;
        bool canAnimate = IsLoaded && TaskTabsHost != null && TaskTabsHost.IsVisible && TaskTabsPanel != null
            && TaskTabsViewport != null && TaskTabGhostLayer != null && SystemParameters.ClientAreaAnimation && index < _taskTabMetas.Count;
        double oldHostW = canAnimate ? TaskTabsHost!.ActualWidth : 0;
        var (fromX, fromW, hadPill) = SnapshotPillBox(TaskTabPill);

        Dictionary<ContinueTask, double>? oldPositions = null;
        GhostSpec? ghostSpec = null;
        if (canAnimate && oldHostW > 0)
        {
            oldPositions = new Dictionary<ContinueTask, double>();
            for (int i = 0; i < _taskTabMetas.Count; i++)
            {
                var meta = _taskTabMetas[i];
                double x = meta.Pill.TranslatePoint(new Point(), TaskTabsViewport).X;
                if (i == index)
                    ghostSpec = CreateTaskGhostSpec(meta, x);
                else
                    oldPositions[meta.Model] = x;
            }
        }

        ConvoPick.IsDropDownOpen = false;
        int prevActive = _activeTaskIndex;
        TaskList.RemoveAt(index);
        if (_activeTaskIndex >= TaskList.Count) _activeTaskIndex = TaskList.Count - 1;
        else if (index < _activeTaskIndex) _activeTaskIndex--;

        int direction = _activeTaskIndex >= prevActive ? 1 : -1;
        LoadActiveTaskToUi(canAnimate, direction);

        if (!canAnimate || oldHostW <= 0 || ghostSpec == null)
            RebuildTaskTabs(animatePill: false);
        else
            AnimateTaskTabsMorph(addedItem: null, deletedGhost: ghostSpec, oldPositions: oldPositions, oldHostW: oldHostW, fromX: fromX, fromW: fromW, hadPill: hadPill);

        SaveTasks();
        UpdateCommandState();
    }

    void BtnAddTask_Click(object sender, RoutedEventArgs e) => AddTaskSlot();

    void ConvoPick_DropDownClosed(object? sender, EventArgs e)
    {
        if (_pendingThreadRefresh)
        {
            _pendingThreadRefresh = false;
            RefreshTargetThread();
        }
    }

    void StrategyToggle_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb) AnimateFluentToggle(cb, animate: false);
    }

    void ChkQuotaContinue_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingTaskUi || !IsInitialized) return;
        AnimateFluentToggle(ChkQuotaContinue, animate: IsLoaded);
        ActiveTask.QuotaContinueEnabled = ChkQuotaContinue.IsChecked == true;
        UpdateStrategyPanels(animate: true);
        RefreshTaskTabStatusDots();
        SaveTasks();
        UpdateCommandState();
    }

    void ChkMultiPrompt_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingTaskUi || !IsInitialized) return;
        AnimateFluentToggle(ChkMultiPrompt, animate: IsLoaded);
        bool on = ChkMultiPrompt.IsChecked == true;
        ActiveTask.MultiPromptEnabled = on;
        if (on)
        {
            ActiveTask.EnsureActivePromptItem();
            SyncPromptEditorToUi(animate: false);
            RebuildPromptSteps(animatePill: false);
        }
        UpdateStrategyPanels(animate: true);
        RefreshTaskTabStatusDots();
        SaveTasks();
        UpdateCommandState();
    }

    void RefreshTaskTabStatusDots()
    {
        for (int i = 0; i < TaskList.Count && i < _taskTabMetas.Count; i++)
            ApplyTaskTabDot(_taskTabMetas[i].Dot, TaskList[i], i == _activeTaskIndex);
    }

    void ApplyTaskTabDot(Ellipse dot, ContinueTask task, bool selected)
    {
        if (selected)
        {
            string selDotKey = (_armed && task.Completed) ? "OkBrush"
                : (_armed && task.LiveStatus == TaskLiveStatus.WaitingQuota) ? "QuotaYellowBrush"
                : "AccentTextBrush";
            dot.SetResourceReference(Shape.FillProperty, selDotKey);
            dot.Opacity = task.IsComplete ? 1.0 : 0.6;
        }
        else
        {
            string dotKey = (_armed && task.Completed) ? "OkBrush"
                : (_armed && task.LiveStatus == TaskLiveStatus.WaitingQuota) ? "QuotaYellowBrush"
                : (_armed && task.LiveStatus is TaskLiveStatus.Aborted or TaskLiveStatus.Error) ? "ErrBrush"
                : task.IsComplete ? "AccentInkBrush"
                : "TextTertiaryBrush";
            dot.SetResourceReference(Shape.FillProperty, dotKey);
            dot.Opacity = (_armed && task.LiveStatus == TaskLiveStatus.Running) ? 0.95 : 1.0;
        }
    }

    void ApplyPromptStepDot(Ellipse dot, QueuedPromptItem item, bool selected)
    {
        if (item.State == PromptItemState.Completed)
        {
            dot.SetResourceReference(Shape.FillProperty, selected ? "AccentTextBrush" : "OkBrush");
            dot.Opacity = 1.0;
        }
        else if (item.State is PromptItemState.Running or PromptItemState.Dispatched)
        {
            dot.SetResourceReference(Shape.FillProperty, selected ? "AccentTextBrush" : "AccentInkBrush");
            dot.Opacity = 1.0;
        }
        else if (item.State == PromptItemState.Failed)
        {
            dot.SetResourceReference(Shape.FillProperty, "ErrBrush");
            dot.Opacity = 1.0;
        }
        else
        {
            dot.SetResourceReference(Shape.FillProperty, selected ? "AccentTextBrush" : "TextTertiaryBrush");
            dot.Opacity = string.IsNullOrWhiteSpace(item.Text) ? 0.55 : 0.9;
        }
    }

    static DoubleAnimation Anim(double? from, double to, int ms, IEasingFunction ease, int beginMs = 0)
    {
        var a = from.HasValue
            ? new DoubleAnimation(from.Value, to, TimeSpan.FromMilliseconds(ms))
            : new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms));
        a.EasingFunction = ease;
        if (beginMs > 0) a.BeginTime = TimeSpan.FromMilliseconds(beginMs);
        Timeline.SetDesiredFrameRate(a, 240);
        return a;
    }

    static void AnimateFluentToggle(CheckBox cb, bool animate)
    {
        cb.ApplyTemplate();
        if (cb.Template.FindName("SwitchActiveTrack", cb) is not Border activeTrack) return;
        if (cb.Template.FindName("SwitchThumb", cb) is not Border thumb) return;
        var thumbOn = cb.Template.FindName("SwitchThumbOnCore", cb) as Border;
        if (thumb.RenderTransform is not TranslateTransform tt || tt.IsFrozen)
        {
            tt = new TranslateTransform();
            thumb.RenderTransform = tt;
        }
        bool on = cb.IsChecked == true;
        double targetX = on ? 16 : 0;
        double targetOp = on ? 1 : 0;
        animate &= SystemParameters.ClientAreaAnimation;
        if (!animate)
        {
            activeTrack.BeginAnimation(OpacityProperty, null);
            activeTrack.Opacity = targetOp;
            if (thumbOn != null)
            {
                thumbOn.BeginAnimation(OpacityProperty, null);
                thumbOn.Opacity = targetOp;
            }
            tt.BeginAnimation(TranslateTransform.XProperty, null);
            tt.X = targetX;
            return;
        }
        double fromOp = activeTrack.Opacity;
        double fromX = tt.X;
        activeTrack.BeginAnimation(OpacityProperty, Anim(fromOp, targetOp, 110, Motion.QuartOut));
        thumbOn?.BeginAnimation(OpacityProperty, Anim(thumbOn.Opacity, targetOp, 110, Motion.QuartOut));
        tt.BeginAnimation(TranslateTransform.XProperty, Anim(fromX, targetX, 130, Motion.QuartOut));
        cb.InvalidateVisual();
    }

    static (ScaleTransform scale, TranslateTransform translate) EnsurePanelTransforms(FrameworkElement panel)
    {
        if (panel.RenderTransform is not TransformGroup group || group.IsFrozen || group.Children.Count < 2)
        {
            group = new TransformGroup();
            group.Children.Add(new ScaleTransform(1, 1));
            group.Children.Add(new TranslateTransform());
            panel.RenderTransform = group;
        }
        var scale = (ScaleTransform)group.Children[0];
        var trans = (TranslateTransform)group.Children[1];
        if (scale.IsFrozen) { scale = new ScaleTransform(1, 1); group.Children[0] = scale; }
        if (trans.IsFrozen) { trans = new TranslateTransform(); group.Children[1] = trans; }
        return (scale, trans);
    }

    static void ResetStrategyPanelTransform(FrameworkElement panel)
    {
        var (scale, trans) = EnsurePanelTransforms(panel);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        trans.BeginAnimation(TranslateTransform.XProperty, null);
        trans.BeginAnimation(TranslateTransform.YProperty, null);
        panel.BeginAnimation(OpacityProperty, null);
        scale.ScaleX = scale.ScaleY = 1;
        trans.X = trans.Y = 0;
        panel.Clip = null;
        panel.Opacity = 1;
    }

    void StopBannerStoryboard()
    {
        if (_bannerStoryboard == null) return;
        _bannerStoryboard.Stop(this);
        _bannerStoryboard.Remove(this);
        _bannerStoryboard = null;
    }

    void SyncBannerInstant(bool show)
    {
        if (QueueBannerSlot == null || QueueNoContinueBanner == null || BannerSlide == null) return;
        StopBannerStoryboard();
        _bannerHeightAnimating = false;
        QueueBannerSlot.BeginAnimation(HeightProperty, null);
        QueueNoContinueBanner.BeginAnimation(OpacityProperty, null);
        BannerSlide.BeginAnimation(TranslateTransform.YProperty, null);
        QueueNoContinueBanner.Opacity = 1;
        BannerSlide.Y = 0;
        if (show)
        {
            QueueBannerSlot.Visibility = Visibility.Visible;
            QueueNoContinueBanner.Visibility = Visibility.Visible;
            QueueBannerSlot.Height = double.NaN;
        }
        else
        {
            QueueBannerSlot.Height = 0;
            QueueBannerSlot.Visibility = Visibility.Collapsed;
            QueueNoContinueBanner.Visibility = Visibility.Collapsed;
        }
    }

    void AnimateQueueBanner(bool show, bool animate)
    {
        if (QueueBannerSlot == null || QueueNoContinueBanner == null || BannerSlide == null) return;
        if (!animate)
        {
            SyncBannerInstant(show);
            UpdatePromptBoxHeight();
            Dispatcher.BeginInvoke(new Action(UpdatePromptBoxHeight), DispatcherPriority.Loaded);
            return;
        }

        if (show)
        {
            int rev = _strategyAnimRevision;
            bool wasHidden = QueueBannerSlot.Visibility != Visibility.Visible;
            double startSlotH = wasHidden ? 0 : (QueueBannerSlot.ActualHeight > 0 ? QueueBannerSlot.ActualHeight : 0);
            double startOp = wasHidden ? 0 : QueueNoContinueBanner.Opacity;
            double startY = wasHidden ? -6 : BannerSlide.Y;
            double fromBoxH = BoxPrompt.ActualHeight > 0 ? BoxPrompt.ActualHeight : ComputeTargetPromptBoxHeight(false);

            StopBannerStoryboard();
            QueueBannerSlot.BeginAnimation(HeightProperty, null);
            QueueNoContinueBanner.BeginAnimation(OpacityProperty, null);
            BannerSlide.BeginAnimation(TranslateTransform.YProperty, null);
            BoxPrompt.BeginAnimation(HeightProperty, null);

            QueueBannerSlot.Visibility = Visibility.Visible;
            QueueNoContinueBanner.Visibility = Visibility.Visible;
            QueueBannerSlot.Height = double.NaN;
            double measureW = PromptQueuePanel.ActualWidth > 0 ? PromptQueuePanel.ActualWidth : 500;
            QueueNoContinueBanner.Measure(new Size(measureW, 120));
            double targetSlotH = QueueNoContinueBanner.DesiredSize.Height > 1 ? QueueNoContinueBanner.DesiredSize.Height : 38;
            double toBoxH = Math.Max(92, fromBoxH - (targetSlotH - startSlotH));

            QueueBannerSlot.Height = startSlotH;
            BoxPrompt.Height = fromBoxH;
            QueueNoContinueBanner.Opacity = startOp;
            BannerSlide.Y = startY;
            _bannerHeightAnimating = true;

            var sb = new Storyboard();
            Timeline.SetDesiredFrameRate(sb, 240);

            var slotAnim = Anim(startSlotH, targetSlotH, 320, Motion.QuartOut);
            Storyboard.SetTarget(slotAnim, QueueBannerSlot);
            Storyboard.SetTargetProperty(slotAnim, new PropertyPath(HeightProperty));

            var boxAnim = Anim(fromBoxH, toBoxH, 320, Motion.QuartOut);
            Storyboard.SetTarget(boxAnim, BoxPrompt);
            Storyboard.SetTargetProperty(boxAnim, new PropertyPath(HeightProperty));

            var fadeAnim = Anim(startOp, 1, 240, Motion.SoftOut);
            Storyboard.SetTarget(fadeAnim, QueueNoContinueBanner);
            Storyboard.SetTargetProperty(fadeAnim, new PropertyPath(OpacityProperty));

            var slideAnim = Anim(startY, 0, 320, Motion.QuartOut);
            Storyboard.SetTarget(slideAnim, QueueNoContinueBanner);
            Storyboard.SetTargetProperty(slideAnim, new PropertyPath("(UIElement.RenderTransform).(TranslateTransform.Y)"));

            sb.Children.Add(slotAnim);
            sb.Children.Add(boxAnim);
            sb.Children.Add(fadeAnim);
            sb.Children.Add(slideAnim);

            sb.Completed += (_, _) =>
            {
                if (rev == _strategyAnimRevision && ReferenceEquals(_bannerStoryboard, sb)
                    && ActiveTask.MultiPromptEnabled && !ActiveTask.QuotaContinueEnabled)
                {
                    QueueBannerSlot.Height = double.NaN;
                    QueueNoContinueBanner.Opacity = 1;
                    BannerSlide.Y = 0;
                    BoxPrompt.Height = toBoxH;
                    StopBannerStoryboard();
                    _bannerHeightAnimating = false;
                }
            };

            _bannerStoryboard = sb;
            sb.Begin(this, isControllable: true);
        }
        else if (QueueBannerSlot.Visibility == Visibility.Visible)
        {
            int rev = _strategyAnimRevision;
            double startSlotH = QueueBannerSlot.ActualHeight > 0 ? QueueBannerSlot.ActualHeight : 38;
            double startOp = QueueNoContinueBanner.Opacity;
            double startY = BannerSlide.Y;
            double fromBoxH = BoxPrompt.ActualHeight > 0
                ? BoxPrompt.ActualHeight
                : ComputeTargetPromptBoxHeight(true, Math.Max(28, startSlotH - 10));
            double toBoxH = fromBoxH + startSlotH;

            StopBannerStoryboard();
            QueueBannerSlot.BeginAnimation(HeightProperty, null);
            QueueNoContinueBanner.BeginAnimation(OpacityProperty, null);
            BannerSlide.BeginAnimation(TranslateTransform.YProperty, null);
            BoxPrompt.BeginAnimation(HeightProperty, null);

            QueueBannerSlot.Height = startSlotH;
            BoxPrompt.Height = fromBoxH;
            QueueNoContinueBanner.Opacity = startOp;
            BannerSlide.Y = startY;
            _bannerHeightAnimating = true;

            var sb = new Storyboard();
            Timeline.SetDesiredFrameRate(sb, 240);

            var slotAnim = Anim(startSlotH, 0, 280, Motion.QuartOut);
            Storyboard.SetTarget(slotAnim, QueueBannerSlot);
            Storyboard.SetTargetProperty(slotAnim, new PropertyPath(HeightProperty));

            var boxAnim = Anim(fromBoxH, toBoxH, 280, Motion.QuartOut);
            Storyboard.SetTarget(boxAnim, BoxPrompt);
            Storyboard.SetTargetProperty(boxAnim, new PropertyPath(HeightProperty));

            var fadeAnim = Anim(startOp, 0, 200, Motion.GentleExit);
            Storyboard.SetTarget(fadeAnim, QueueNoContinueBanner);
            Storyboard.SetTargetProperty(fadeAnim, new PropertyPath(OpacityProperty));

            var slideAnim = Anim(startY, -6, 280, Motion.QuartOut);
            Storyboard.SetTarget(slideAnim, QueueNoContinueBanner);
            Storyboard.SetTargetProperty(slideAnim, new PropertyPath("(UIElement.RenderTransform).(TranslateTransform.Y)"));

            sb.Children.Add(slotAnim);
            sb.Children.Add(boxAnim);
            sb.Children.Add(fadeAnim);
            sb.Children.Add(slideAnim);

            sb.Completed += (_, _) =>
            {
                if (rev == _strategyAnimRevision && ReferenceEquals(_bannerStoryboard, sb)
                    && (!ActiveTask.MultiPromptEnabled || ActiveTask.QuotaContinueEnabled))
                {
                    BoxPrompt.Height = toBoxH;
                    SyncBannerInstant(show: false);
                }
            };

            _bannerStoryboard = sb;
            sb.Begin(this, isControllable: true);
        }
    }

    void EnterStrategyPanel(FrameworkElement panel, bool multiOn, bool quotaOn, int rev)
    {
        if (rev != _strategyAnimRevision) return;
        foreach (var p in new FrameworkElement[] { QuotaOnlyPanel, PromptQueuePanel, NoStrategyPanel })
        {
            if (p != panel)
            {
                ResetStrategyPanelTransform(p);
                p.Visibility = Visibility.Collapsed;
            }
        }

        if (panel == PromptQueuePanel)
            SyncBannerInstant(multiOn && !quotaOn);
        else
            SyncBannerInstant(false);

        bool alreadyVisible = panel.Visibility == Visibility.Visible;
        var (scale, trans) = EnsurePanelTransforms(panel);
        double fromOp = alreadyVisible ? panel.Opacity : 0;
        double fromY = alreadyVisible ? trans.Y : 8;

        ResetStrategyPanelTransform(panel);
        panel.Visibility = Visibility.Visible;
        panel.Opacity = fromOp;
        scale.ScaleX = scale.ScaleY = 1;
        trans.Y = fromY;
        UpdatePromptBoxHeight();
        if (panel == PromptQueuePanel)
        {
            if (IsLoaded && PromptStepsHost != null)
            {
                PromptStepsHost.UpdateLayout();
                PositionPromptStepPill(animate: false);
            }
            else
            {
                Dispatcher.BeginInvoke(new Action(() => PositionPromptStepPill(animate: false)), DispatcherPriority.Loaded);
            }
        }

        trans.BeginAnimation(TranslateTransform.YProperty, Anim(fromY, 0, 300, Motion.QuartOut));
        panel.BeginAnimation(OpacityProperty, Anim(fromOp, 1, 280, Motion.SoftOut));
    }

    void UpdateStrategyPanels(bool animate)
    {
        if (QuotaOnlyPanel == null || PromptQueuePanel == null || NoStrategyPanel == null) return;
        int rev = ++_strategyAnimRevision;
        bool quotaOn = ActiveTask.QuotaContinueEnabled;
        bool multiOn = ActiveTask.MultiPromptEnabled;

        FrameworkElement next = multiOn ? PromptQueuePanel
            : quotaOn ? QuotaOnlyPanel
            : NoStrategyPanel;

        animate &= IsLoaded && SystemParameters.ClientAreaAnimation;
        bool samePanel = _activeStrategyPanel == next;
        _activeStrategyPanel = next;

        if (!animate)
        {
            SyncBannerInstant(multiOn && !quotaOn);
            foreach (var panel in new FrameworkElement[] { QuotaOnlyPanel, PromptQueuePanel, NoStrategyPanel })
            {
                ResetStrategyPanelTransform(panel);
                panel.Visibility = panel == next ? Visibility.Visible : Visibility.Collapsed;
            }
            UpdatePromptBoxHeight();
            Dispatcher.BeginInvoke(new Action(UpdatePromptBoxHeight), DispatcherPriority.Loaded);
            return;
        }

        if (samePanel)
        {
            // Restore if an interrupted transition was fading next out; otherwise leave untouched except banner toggle.
            var (s, t) = EnsurePanelTransforms(next);
            if (next.Visibility != Visibility.Visible || next.Opacity < 0.99 || Math.Abs(s.ScaleX - 1) > 0.001 || Math.Abs(t.Y) > 0.1)
                EnterStrategyPanel(next, multiOn, quotaOn, rev);
            else if (multiOn)
            {
                bool bannerVisible = QueueBannerSlot?.Visibility == Visibility.Visible;
                if (bannerVisible != !quotaOn || _bannerHeightAnimating)
                    AnimateQueueBanner(!quotaOn, animate: true);
                else
                    UpdatePromptBoxHeight();
            }
            return;
        }

        // Strict single-visible-panel handoff: exit current cleanly before entering next (zero layer overlap).
        FrameworkElement? outgoing = null;
        foreach (var panel in new FrameworkElement[] { QuotaOnlyPanel, PromptQueuePanel, NoStrategyPanel })
        {
            if (panel == next) continue;
            if (outgoing == null && panel.Visibility == Visibility.Visible)
                outgoing = panel;
            else
            {
                ResetStrategyPanelTransform(panel);
                panel.Visibility = Visibility.Collapsed;
            }
        }

        if (outgoing == null)
        {
            EnterStrategyPanel(next, multiOn, quotaOn, rev);
            return;
        }

        var (outScale, outTrans) = EnsurePanelTransforms(outgoing);
        double fromOp = outgoing.Opacity;
        double fromY = outTrans.Y;
        outScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        outScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        outTrans.BeginAnimation(TranslateTransform.XProperty, null);
        outTrans.BeginAnimation(TranslateTransform.YProperty, null);
        outgoing.BeginAnimation(OpacityProperty, null);
        outgoing.Opacity = fromOp;
        outScale.ScaleX = outScale.ScaleY = 1;
        outTrans.Y = fromY;

        int exitMs = Math.Clamp((int)(140 * fromOp), 60, 140);
        outTrans.BeginAnimation(TranslateTransform.YProperty, Anim(fromY, -6, exitMs, Motion.GentleExit));
        var exitFade = Anim(fromOp, 0, exitMs, Motion.GentleExit);
        exitFade.Completed += (_, _) =>
        {
            if (rev != _strategyAnimRevision) return;
            outgoing.Visibility = Visibility.Collapsed;
            ResetStrategyPanelTransform(outgoing);
            EnterStrategyPanel(next, multiOn, quotaOn, rev);
        };
        outgoing.BeginAnimation(OpacityProperty, exitFade);
    }

    void FadePromptContent()
    {
        if (!IsLoaded || !SystemParameters.ClientAreaAnimation) return;
        BoxPrompt.ApplyTemplate();
        if (BoxPrompt.Template.FindName("PART_ContentHost", BoxPrompt) is UIElement contentHost)
            contentHost.BeginAnimation(OpacityProperty, Anim(0.18, 1, 220, Motion.SoftOut));
        if (AttachList != null)
        {
            foreach (UIElement child in AttachList.Children)
            {
                if (child != BtnAttach)
                    child.BeginAnimation(OpacityProperty, Anim(0.25, 1, 220, Motion.SoftOut));
            }
        }
    }

    void LoadActiveTaskToUi(bool animate, int direction = 1)
    {
        _syncingTaskUi = true;
        try
        {
            var task = ActiveTask;
            bool animateSwitches = animate && IsLoaded && SystemParameters.ClientAreaAnimation;
            ChkQuotaContinue.IsChecked = task.QuotaContinueEnabled;
            ChkMultiPrompt.IsChecked = task.MultiPromptEnabled;
            AnimateFluentToggle(ChkQuotaContinue, animate: animateSwitches);
            AnimateFluentToggle(ChkMultiPrompt, animate: animateSwitches);

            BindConvoPickerForActiveSlot();
            if (task.MultiPromptEnabled)
            {
                task.EnsureActivePromptItem();
                SyncPromptEditorToUi(animate: false);
                RebuildPromptSteps(animatePill: false);
            }
            else
            {
                ClearAttachChipsUiOnly();
            }
            UpdateStrategyPanels(animate: animate);
            CommandBodyScroll?.ScrollToTop();
            if (!animate)
                UpdatePromptBoxHeight();

            if (animate && IsLoaded && SystemParameters.ClientAreaAnimation && task.MultiPromptEnabled
                && PromptQueuePanel.Visibility == Visibility.Visible)
                FadePromptContent();
        }
        finally { _syncingTaskUi = false; }
    }

    void SyncPromptEditorToUi(bool animate, int direction = 1)
    {
        bool prevSync = _syncingTaskUi;
        _syncingTaskUi = true;
        try
        {
            var item = ActivePromptItem;
            _attachments = item.Attachments;
            if (BoxPrompt.Text != (item.Text ?? ""))
                BoxPrompt.Text = item.Text ?? "";
            UpdatePromptHint();

            ClearAttachChipsUiOnly();
            foreach (var path in item.Attachments)
                AttachList.Children.Add(BuildChip(path));

            UpdateStepOrderButtons();
            if (animate && IsLoaded && SystemParameters.ClientAreaAnimation)
                FadePromptContent();
        }
        finally { _syncingTaskUi = prevSync; }
    }

    void ClearAttachChipsUiOnly()
    {
        for (int i = AttachList.Children.Count - 1; i >= 0; i--)
            if (AttachList.Children[i] != BtnAttach) AttachList.Children.RemoveAt(i);
    }

    internal void SwitchActivePrompt(int index, bool animate = true)
    {
        var task = ActiveTask;
        if (index < 0 || index >= task.PromptQueue.Count || index == task.ActivePromptIndex) return;
        int direction = index > task.ActivePromptIndex ? 1 : -1;
        task.ActivePromptIndex = index;
        SyncPromptEditorToUi(animate, direction);
        UpdatePromptStepSelectionVisuals(animatePill: animate);
        UpdateCommandState();
    }

    internal void AddPromptStep()
    {
        var task = ActiveTask;
        if (_armed || task.PromptQueue.Count >= ContinueTask.MaxPromptItems) return;
        bool canAnimate = IsLoaded && PromptStepsHost != null && PromptStepsHost.IsVisible && PromptStepsPanel != null
            && PromptStepsViewport != null && SystemParameters.ClientAreaAnimation;
        double oldHostW = canAnimate ? PromptStepsHost!.ActualWidth : 0;
        var (fromX, fromW, hadPill) = SnapshotPillBox(PromptStepPill);
        Dictionary<QueuedPromptItem, double>? oldPositions = canAnimate && oldHostW > 0 ? CapturePromptStepPositions() : null;

        var added = new QueuedPromptItem();
        task.PromptQueue.Add(added);
        task.ActivePromptIndex = task.PromptQueue.Count - 1;
        SyncPromptEditorToUi(canAnimate, direction: 1);

        if (!canAnimate || oldHostW <= 0)
            RebuildPromptSteps(animatePill: false);
        else
            AnimatePromptStepsMorph(addedItem: added, deletedGhost: null, oldPositions: oldPositions, oldHostW: oldHostW, fromX: fromX, fromW: fromW, hadPill: hadPill);

        SaveTasks();
        UpdateCommandState();
    }

    internal void RemovePromptStep(int index)
    {
        var task = ActiveTask;
        if (_armed || task.PromptQueue.Count <= 1 || index < 0 || index >= task.PromptQueue.Count) return;
        bool canAnimate = IsLoaded && PromptStepsHost != null && PromptStepsHost.IsVisible && PromptStepsPanel != null
            && PromptStepsViewport != null && PromptStepGhostLayer != null && SystemParameters.ClientAreaAnimation && index < _stepTabMetas.Count;
        double oldHostW = canAnimate ? PromptStepsHost!.ActualWidth : 0;
        var (fromX, fromW, hadPill) = SnapshotPillBox(PromptStepPill);

        Dictionary<QueuedPromptItem, double>? oldPositions = null;
        GhostSpec? ghostSpec = null;
        if (canAnimate && oldHostW > 0)
        {
            oldPositions = new Dictionary<QueuedPromptItem, double>();
            for (int i = 0; i < _stepTabMetas.Count; i++)
            {
                var meta = _stepTabMetas[i];
                double x = meta.Pill.TranslatePoint(new Point(), PromptStepsViewport).X;
                if (i == index)
                    ghostSpec = CreateStepGhostSpec(meta, x);
                else
                    oldPositions[meta.Model] = x;
            }
        }

        int prevActive = task.ActivePromptIndex;
        task.PromptQueue.RemoveAt(index);
        if (task.ActivePromptIndex >= task.PromptQueue.Count) task.ActivePromptIndex = task.PromptQueue.Count - 1;
        else if (index < task.ActivePromptIndex) task.ActivePromptIndex--;

        SyncPromptEditorToUi(canAnimate, direction: task.ActivePromptIndex >= prevActive ? 1 : -1);

        if (!canAnimate || oldHostW <= 0 || ghostSpec == null)
            RebuildPromptSteps(animatePill: false);
        else
            AnimatePromptStepsMorph(addedItem: null, deletedGhost: ghostSpec, oldPositions: oldPositions, oldHostW: oldHostW, fromX: fromX, fromW: fromW, hadPill: hadPill);

        SaveTasks();
        UpdateCommandState();
    }

    internal void MovePromptStep(int delta)
    {
        var task = ActiveTask;
        int from = task.ActivePromptIndex;
        int to = from + delta;
        if (_armed || to < 0 || to >= task.PromptQueue.Count) return;
        (task.PromptQueue[from], task.PromptQueue[to]) = (task.PromptQueue[to], task.PromptQueue[from]);
        task.ActivePromptIndex = to;
        _swappedPromptIndex = from;
        _swappedPromptDelta = delta;
        RebuildPromptSteps(animatePill: true);
        UpdateStepOrderButtons();
        SaveTasks();
        UpdateCommandState();
    }

    void BtnAddPrompt_Click(object sender, RoutedEventArgs e) => AddPromptStep();
    void BtnMoveStepLeft_Click(object sender, RoutedEventArgs e) => MovePromptStep(-1);
    void BtnMoveStepRight_Click(object sender, RoutedEventArgs e) => MovePromptStep(1);

    void BtnResetProgress_Click(object sender, RoutedEventArgs e)
    {
        if (_armed) return;
        ActiveTask.ResetAllProgress();
        RebuildPromptSteps(animatePill: false);
        RebuildTaskTabs(animatePill: false);
        UpdateStepOrderButtons();
        UpdateCommandState();
    }

    void UpdateStepOrderButtons()
    {
        if (BtnMoveStepLeft == null || BtnMoveStepRight == null || BtnResetProgress == null) return;
        var task = ActiveTask;
        bool multi = task.MultiPromptEnabled && task.PromptQueue.Count > 1;
        BtnMoveStepLeft.Visibility = BtnMoveStepRight.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        BtnMoveStepLeft.IsEnabled = !_armed && task.ActivePromptIndex > 0;
        BtnMoveStepRight.IsEnabled = !_armed && task.ActivePromptIndex < task.PromptQueue.Count - 1;
        BtnResetProgress.Visibility = !_armed && task.HasAnyCompletedPrompt ? Visibility.Visible : Visibility.Collapsed;
        BtnMoveStepLeft.ToolTip = Loc.T("queue.moveLeft");
        BtnMoveStepRight.ToolTip = Loc.T("queue.moveRight");
        BtnResetProgress.ToolTip = Loc.T("queue.resetProgress");
    }

    void BindConvoPickerForActiveSlot()
    {
        var otherIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < TaskList.Count; i++)
        {
            if (i == _activeTaskIndex) continue;
            var tid = TaskList[i].ThreadId;
            if (!string.IsNullOrWhiteSpace(tid)) otherIds.Add(tid);
        }

        var available = _threads.Where(th => !otherIds.Contains(th.Id)).ToList();
        ConvoRow.Visibility = Visibility.Visible;
        ConvoPick.ItemsSource = available;

        string? keep = ActiveTask.ThreadId;
        int idx = string.IsNullOrWhiteSpace(keep)
            ? -1
            : available.FindIndex(t => string.Equals(t.Id, keep, StringComparison.OrdinalIgnoreCase));
        ConvoPick.SelectedIndex = idx;
    }

    static (double x, double w, bool valid) SnapshotPillBox(Border? pill)
    {
        if (pill == null) return (0, 0, false);
        var tt = pill.RenderTransform as TranslateTransform;
        double x = tt?.X ?? 0;
        double w = pill.ActualWidth > 0 ? pill.ActualWidth : pill.Width;
        return (x, w, pill.Opacity > 0.5 && !double.IsNaN(w) && w > 0);
    }

    Dictionary<ContinueTask, double> CaptureTaskTabPositions()
    {
        var map = new Dictionary<ContinueTask, double>();
        foreach (var meta in _taskTabMetas)
            map[meta.Model] = meta.Pill.TranslatePoint(new Point(), TaskTabsViewport).X;
        return map;
    }

    Dictionary<QueuedPromptItem, double> CapturePromptStepPositions()
    {
        var map = new Dictionary<QueuedPromptItem, double>();
        foreach (var meta in _stepTabMetas)
            map[meta.Model] = meta.Pill.TranslatePoint(new Point(), PromptStepsViewport).X;
        return map;
    }

    GhostSpec CreateTaskGhostSpec(TaskTabMeta meta, double x)
    {
        double w = meta.Pill.ActualWidth > 0 ? meta.Pill.ActualWidth : 64;
        double h = meta.Pill.ActualHeight > 0 ? meta.Pill.ActualHeight : 28;
        Brush dotBrush = meta.Model.IsComplete
            ? (Brush)FindResource("AccentInkBrush")
            : (Brush)FindResource("TextTertiaryBrush");
        return BuildGhostPill(meta.Label.Text, dotBrush, meta.Dot.Opacity, meta.Label.MaxWidth, meta.CloseBtn != null, x, w, h, 8.5, 6);
    }

    GhostSpec CreateStepGhostSpec(StepTabMeta meta, double x)
    {
        double w = meta.Pill.ActualWidth > 0 ? meta.Pill.ActualWidth : 60;
        double h = meta.Pill.ActualHeight > 0 ? meta.Pill.ActualHeight : 26;
        string dotKey = meta.Model.State == PromptItemState.Completed ? "OkBrush"
            : meta.Model.State is PromptItemState.Running or PromptItemState.Dispatched ? "AccentInkBrush"
            : meta.Model.State == PromptItemState.Failed ? "ErrBrush"
            : "TextTertiaryBrush";
        return BuildGhostPill(meta.Label.Text, (Brush)FindResource(dotKey), meta.Dot.Opacity, double.PositiveInfinity, meta.CloseBtn != null, x, w, h, 8, 5.5);
    }

    GhostSpec BuildGhostPill(string text, Brush dotFill, double dotOpacity, double maxLabelWidth, bool hasClose, double x, double w, double h, double closeFontSize, double dotSize)
    {
        var visual = new Border
        {
            CornerRadius = new CornerRadius(7),
            Width = w,
            Height = h,
            ClipToBounds = true,
            IsHitTestVisible = false,
            Background = Brushes.Transparent,
            RenderTransformOrigin = new Point(0.5, 0.5),
            Padding = hasClose ? new Thickness(9, 0, 5, 0) : new Thickness(10, 0, 10, 0),
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var dot = new Ellipse
        {
            Width = dotSize,
            Height = dotSize,
            Margin = new Thickness(0, 0, dotSize > 5.8 ? 6 : 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Fill = dotFill,
            Opacity = dotOpacity,
        };
        row.Children.Add(dot);

        var lbl = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = maxLabelWidth,
        };
        lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        row.Children.Add(lbl);

        if (hasClose)
        {
            var closeMark = new TextBlock
            {
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe UI"),
                FontSize = closeFontSize,
                Text = "\uE8BB",
                Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            closeMark.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
            row.Children.Add(closeMark);
        }

        visual.Child = row;
        return new GhostSpec(x, 0, w, h, visual);
    }

    void SyncAddWrapState(Border wrap, Button btn, bool isEnabled, bool hideWrap, string tooltip)
    {
        btn.IsEnabled = isEnabled;
        btn.Visibility = hideWrap ? Visibility.Collapsed : Visibility.Visible;
        wrap.Visibility = btn.Visibility;
        btn.ToolTip = tooltip;
    }

    void RunCapsuleMorph<TModel>(
        Border host,
        FrameworkElement viewport,
        StackPanel panel,
        Border activePill,
        Canvas ghostLayer,
        List<(TModel Model, Border Pill)> items,
        int activeIndex,
        bool isRightAligned,
        TModel? addedItem,
        GhostSpec? deletedGhost,
        Dictionary<TModel, double>? oldPositions,
        double oldHostW,
        double fromX,
        double fromW,
        bool hadPill,
        ref int animRev,
        Func<int> getAnimRev,
        ref FrameTicker? capsuleTicker,
        Action<FrameTicker?> setCapsuleTicker,
        ref FrameTicker? pillTicker,
        Action clearPillTicker,
        Action<int, bool> applyInk) where TModel : class
    {
        int rev = ++animRev;
        capsuleTicker?.Cancel();
        setCapsuleTicker(null);
        pillTicker?.Cancel();
        clearPillTicker();
        ghostLayer.Children.Clear();

        if (activePill.RenderTransform is not TranslateTransform pillTt || pillTt.IsFrozen)
        {
            pillTt = new TranslateTransform();
            activePill.RenderTransform = pillTt;
        }

        host.BeginAnimation(WidthProperty, null);
        activePill.BeginAnimation(WidthProperty, null);
        pillTt.BeginAnimation(TranslateTransform.XProperty, null);

        host.Width = double.NaN;
        host.UpdateLayout();
        double newHostW = host.ActualWidth;

        int n = items.Count;
        var layoutXs = new double[n];
        var itemWs = new double[n];
        var dxs = new double[n];
        var curTxs = new double[n];
        var itemTts = new TranslateTransform?[n];
        int addedIndex = -1;
        double targetX = 0, targetW = 0;

        for (int i = 0; i < n; i++)
        {
            var (model, pill) = items[i];
            double newX = pill.TranslatePoint(new Point(), viewport).X;
            double pillW = pill.ActualWidth;
            layoutXs[i] = newX;
            itemWs[i] = pillW;
            if (i == activeIndex)
            {
                targetX = newX;
                targetW = pillW;
            }

            if (addedItem != null && ReferenceEquals(model, addedItem))
            {
                addedIndex = i;
                pill.RenderTransform = Transform.Identity;
                pill.Opacity = 0;
            }
            else if (oldPositions != null && oldPositions.TryGetValue(model, out double oldX))
            {
                double dx = oldX - newX;
                if (Math.Abs(dx) > 0.25)
                {
                    dxs[i] = dx;
                    var tt = new TranslateTransform(dx, 0);
                    itemTts[i] = tt;
                    pill.RenderTransform = tt;
                }
            }
        }

        if (deletedGhost != null)
        {
            var ghost = deletedGhost.Visual;
            ghost.RenderTransform = Transform.Identity;
            ghost.Opacity = 0.90;
            Canvas.SetLeft(ghost, deletedGhost.X);
            Canvas.SetTop(ghost, deletedGhost.Y);
            ghostLayer.Children.Add(ghost);
        }

        foreach (Border b in panel.Children) b.Background = Brushes.Transparent;
        activePill.Opacity = 1;

        int durMs = deletedGhost != null ? 320 : 360;
        FrameTicker? ticker = null;
        ticker = new FrameTicker(durMs,
            onFrame: (elapsed, u) =>
            {
                double p = Motion.QuartOutValue(u);
                host.Width = oldHostW + (newHostW - oldHostW) * p;

                for (int i = 0; i < n; i++)
                {
                    if (itemTts[i] is { } tt)
                    {
                        double tx = dxs[i] * (1 - p);
                        tt.X = tx;
                        curTxs[i] = tx;
                    }
                    else
                    {
                        curTxs[i] = 0;
                    }
                }

                if (addedIndex >= 0)
                {
                    double fadeU = Math.Clamp((elapsed - 45.0) / 230.0, 0, 1);
                    items[addedIndex].Pill.Opacity = Motion.SoftOutValue(fadeU);
                }

                if (deletedGhost != null)
                {
                    double gU = Math.Clamp(elapsed / 160.0, 0, 1);
                    deletedGhost.Visual.Opacity = 0.90 * (1 - Motion.GentleExitValue(gU));
                    Canvas.SetLeft(deletedGhost.Visual,
                        isRightAligned ? deletedGhost.X + p * (newHostW - oldHostW) : deletedGhost.X);
                }

                double curPillX = hadPill ? fromX + (targetX - fromX) * p : targetX;
                double curPillW = hadPill ? fromW + (targetW - fromW) * p : targetW;
                pillTt.X = curPillX;
                activePill.Width = curPillW;

                for (int i = 0; i < n; i++)
                {
                    double itemLeft = layoutXs[i] + curTxs[i];
                    double overlap = Math.Max(0, Math.Min(curPillX + curPillW, itemLeft + itemWs[i]) - Math.Max(curPillX, itemLeft));
                    bool covered = itemWs[i] > 0 && overlap >= itemWs[i] * 0.55;
                    if (i == addedIndex) covered &= items[i].Pill.Opacity > 0.08;
                    applyInk(i, covered);
                }
            },
            onComplete: () =>
            {
                if (rev != getAnimRev()) return;
                setCapsuleTicker(null);
                ghostLayer.Children.Clear();
                foreach (var (_, pill) in items)
                {
                    pill.RenderTransform = Transform.Identity;
                    pill.Opacity = 1;
                }
                host.Width = double.NaN;
                pillTt.X = targetX;
                activePill.Width = targetW;
                activePill.Opacity = 1;
                for (int i = 0; i < n; i++) applyInk(i, i == activeIndex);
            });

        setCapsuleTicker(ticker);
        ticker.Start();
    }

    void ApplyTaskTabInkState(int index, bool covered)
    {
        if (index < 0 || index >= _taskTabMetas.Count) return;
        var meta = _taskTabMetas[index];
        if (meta.InkCovered == covered) return;
        meta.InkCovered = covered;
        meta.Label.SetResourceReference(TextBlock.ForegroundProperty, covered ? "AccentTextBrush" : "TextSecondaryBrush");
        meta.CloseBtn?.SetResourceReference(Control.ForegroundProperty, covered ? "AccentTextBrush" : "TextTertiaryBrush");
        ApplyTaskTabDot(meta.Dot, meta.Model, covered);
    }

    void ApplyPromptStepInkState(int index, bool covered)
    {
        if (index < 0 || index >= _stepTabMetas.Count) return;
        var meta = _stepTabMetas[index];
        if (meta.InkCovered == covered) return;
        meta.InkCovered = covered;
        meta.Label.SetResourceReference(TextBlock.ForegroundProperty, covered ? "AccentTextBrush" : "TextSecondaryBrush");
        meta.CloseBtn?.SetResourceReference(Control.ForegroundProperty, covered ? "AccentTextBrush" : "TextTertiaryBrush");
        ApplyPromptStepDot(meta.Dot, meta.Model, covered);
    }

    void RefreshTaskTabLabelsInPlace()
    {
        if (TaskTabsPanel == null || _taskTabMetas.Count != TaskList.Count || TaskTabsPanel.Children.Count != TaskList.Count)
        {
            RebuildTaskTabs(animatePill: false);
            return;
        }

        bool labelChanged = false;
        for (int i = 0; i < TaskList.Count; i++)
        {
            var task = TaskList[i];
            var meta = _taskTabMetas[i];
            string title = !string.IsNullOrWhiteSpace(task.ThreadName)
                ? task.ThreadName
                : Loc.T("cmd.slotDefault", i + 1);
            if (!string.Equals(meta.Label.Text, title, StringComparison.Ordinal))
            {
                meta.Label.Text = title;
                meta.TabBtn.ToolTip = title;
                labelChanged = true;
            }
            ApplyTaskTabDot(meta.Dot, task, meta.InkCovered ?? (i == _activeTaskIndex));
        }

        if (labelChanged && !IsTaskTabsAnimating && IsLoaded && TaskTabsHost != null && TaskTabsHost.IsVisible)
        {
            TaskTabsHost.UpdateLayout();
            PositionTaskTabPill(animate: false);
        }
    }

    void AnimateTaskTabsMorph(ContinueTask? addedItem, GhostSpec? deletedGhost, Dictionary<ContinueTask, double>? oldPositions, double oldHostW, double fromX, double fromW, bool hadPill)
    {
        RebuildTaskTabs(animatePill: false, skipPosition: true);
        var items = _taskTabMetas.Select(m => (m.Model, m.Pill)).ToList();
        RunCapsuleMorph(
            TaskTabsHost, TaskTabsViewport, TaskTabsPanel, TaskTabPill, TaskTabGhostLayer,
            items, _activeTaskIndex, isRightAligned: true,
            addedItem, deletedGhost, oldPositions,
            oldHostW, fromX, fromW, hadPill,
            ref _taskTabAnimRev, () => _taskTabAnimRev,
            ref _taskCapsuleTicker, t => _taskCapsuleTicker = t,
            ref _taskPillTicker, () => _taskPillTicker = null,
            ApplyTaskTabInkState);
    }

    void AnimatePromptStepsMorph(QueuedPromptItem? addedItem, GhostSpec? deletedGhost, Dictionary<QueuedPromptItem, double>? oldPositions, double oldHostW, double fromX, double fromW, bool hadPill)
    {
        RebuildPromptSteps(animatePill: false, skipPosition: true);
        var items = _stepTabMetas.Select(m => (m.Model, m.Pill)).ToList();
        RunCapsuleMorph(
            PromptStepsHost, PromptStepsViewport, PromptStepsPanel, PromptStepPill, PromptStepGhostLayer,
            items, ActiveTask.ActivePromptIndex, isRightAligned: false,
            addedItem, deletedGhost, oldPositions,
            oldHostW, fromX, fromW, hadPill,
            ref _promptStepAnimRev, () => _promptStepAnimRev,
            ref _stepCapsuleTicker, t => _stepCapsuleTicker = t,
            ref _stepPillTicker, () => _stepPillTicker = null,
            ApplyPromptStepInkState);
    }

    void UpdateTaskTabSelectionVisuals(bool animatePill)
    {
        if (TaskTabsPanel == null || _taskTabMetas.Count != TaskList.Count || TaskTabsPanel.Children.Count != TaskList.Count)
        {
            RebuildTaskTabs(animatePill);
            return;
        }

        for (int i = 0; i < _taskTabMetas.Count; i++)
        {
            var meta = _taskTabMetas[i];
            bool selected = i == _activeTaskIndex;
            meta.Pill.Tag = selected ? "active-pill" : null;
            meta.TabBtn.Tag = selected ? "selected" : null;
        }

        PositionTaskTabPill(animatePill);
    }

    void UpdatePromptStepSelectionVisuals(bool animatePill)
    {
        var task = ActiveTask;
        if (PromptStepsPanel == null || _stepTabMetas.Count != task.PromptQueue.Count || PromptStepsPanel.Children.Count != task.PromptQueue.Count)
        {
            RebuildPromptSteps(animatePill);
            return;
        }

        for (int i = 0; i < _stepTabMetas.Count; i++)
        {
            var meta = _stepTabMetas[i];
            bool selected = i == task.ActivePromptIndex;
            meta.Pill.Tag = selected ? "active-step" : null;
            meta.TabBtn.Tag = selected ? "selected" : null;
        }

        PositionPromptStepPill(animatePill);
    }

    void RebuildTaskTabs(bool animatePill = false, bool skipPosition = false)
    {
        if (TaskTabsPanel == null) return;
        if (!skipPosition)
        {
            _taskTabAnimRev++;
            _taskCapsuleTicker?.Cancel();
            _taskCapsuleTicker = null;
            _taskPillTicker?.Cancel();
            _taskPillTicker = null;
            TaskTabGhostLayer?.Children.Clear();
            if (TaskTabsHost != null)
            {
                TaskTabsHost.BeginAnimation(WidthProperty, null);
                TaskTabsHost.Width = double.NaN;
            }
        }

        TaskTabsPanel.Children.Clear();
        _taskTabMetas.Clear();
        var tabStyle = (Style)FindResource("TaskTabBtn");
        var closeStyle = (Style)FindResource("TaskCloseBtn");
        double maxLabelWidth = TaskList.Count == 1 ? 156 : TaskList.Count == 2 ? 108 : 82;

        for (int i = 0; i < TaskList.Count; i++)
        {
            int index = i;
            var task = TaskList[i];
            bool selected = i == _activeTaskIndex;
            bool paintSelected = !skipPosition && selected;
            bool hasClose = TaskList.Count > 1 && !_armed;
            string title = !string.IsNullOrWhiteSpace(task.ThreadName)
                ? task.ThreadName
                : Loc.T("cmd.slotDefault", i + 1);

            var pill = new Border
            {
                CornerRadius = new CornerRadius(7),
                Height = 28,
                Margin = new Thickness(0, 0, i < TaskList.Count - 1 ? 2 : 0, 0),
                ClipToBounds = true,
                Tag = selected ? "active-pill" : null,
            };
            if (paintSelected && (!IsLoaded || TaskTabPill.Opacity < 0.05))
                pill.SetResourceReference(Border.BackgroundProperty, "ModeSelectedBrush");
            else
                pill.Background = Brushes.Transparent;

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var tabBtn = new Button
            {
                Style = tabStyle,
                Tag = selected ? "selected" : null,
                ToolTip = title,
                Padding = hasClose ? new Thickness(9, 0, 5, 0) : new Thickness(10, 0, 10, 0),
            };
            tabBtn.Click += (_, _) => SwitchActiveTask(index);

            var inner = new StackPanel { Orientation = Orientation.Horizontal };
            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            ApplyTaskTabDot(dot, task, paintSelected);
            inner.Children.Add(dot);

            var label = new TextBlock
            {
                Text = title,
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = maxLabelWidth,
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, paintSelected ? "AccentTextBrush" : "TextSecondaryBrush");
            inner.Children.Add(label);
            tabBtn.Content = inner;
            tabBtn.ApplyTemplate();
            row.Children.Add(tabBtn);

            Button? closeBtn = null;
            if (hasClose)
            {
                closeBtn = new Button
                {
                    Style = closeStyle,
                    Margin = new Thickness(0, 0, 3, 0),
                    ToolTip = Loc.T("cmd.removeTask"),
                };
                closeBtn.SetResourceReference(Control.ForegroundProperty, paintSelected ? "AccentTextBrush" : "TextTertiaryBrush");
                closeBtn.Content = new TextBlock
                {
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe UI"),
                    FontSize = 8.5,
                    Text = "\uE8BB",
                };
                closeBtn.Click += (_, _) => RemoveTaskSlot(index);
                closeBtn.ApplyTemplate();
                row.Children.Add(closeBtn);
            }

            pill.Child = row;
            TaskTabsPanel.Children.Add(pill);
            var meta = new TaskTabMeta(task, pill, tabBtn, dot, label, closeBtn) { InkCovered = paintSelected };
            _taskTabMetas.Add(meta);
        }

        SyncAddWrapState(
            BtnAddTaskWrap, BtnAddTask,
            isEnabled: !_armed && TaskList.Count < MaxTasks,
            hideWrap: _armed && TaskList.Count >= MaxTasks,
            tooltip: Loc.T(TaskList.Count >= MaxTasks ? "cmd.addTaskMax" : "cmd.addTask"));

        if (!skipPosition)
        {
            if (IsLoaded && TaskTabsHost != null && TaskTabsHost.IsVisible)
            {
                TaskTabsHost.UpdateLayout();
                PositionTaskTabPill(animatePill);
            }
            else
            {
                Dispatcher.BeginInvoke(new Action(() => PositionTaskTabPill(animatePill)), DispatcherPriority.Loaded);
            }
        }
    }

    void PositionTaskTabPill(bool animate)
    {
        PositionCapsulePill(
            TaskTabsHost, TaskTabsViewport, TaskTabsPanel, TaskTabPill, TaskTabGhostLayer,
            "active-pill", _taskTabMetas, _activeTaskIndex, m => m.Pill,
            ApplyTaskTabInkState,
            ref _taskCapsuleTicker, () => _taskCapsuleTicker = null,
            ref _taskPillTicker, () => _taskPillTicker = null, t => _taskPillTicker = t,
            animate);
    }

    void RebuildPromptSteps(bool animatePill = false, bool skipPosition = false)
    {
        if (PromptStepsPanel == null) return;
        if (!skipPosition)
        {
            _promptStepAnimRev++;
            _stepCapsuleTicker?.Cancel();
            _stepCapsuleTicker = null;
            _stepPillTicker?.Cancel();
            _stepPillTicker = null;
            PromptStepGhostLayer?.Children.Clear();
            if (PromptStepsHost != null)
            {
                PromptStepsHost.BeginAnimation(WidthProperty, null);
                PromptStepsHost.Width = double.NaN;
            }
        }

        var task = ActiveTask;
        task.EnsureActivePromptItem();
        PromptStepsPanel.Children.Clear();
        _stepTabMetas.Clear();
        var stepStyle = (Style)FindResource("StepTabBtn");
        var closeStyle = (Style)FindResource("TaskCloseBtn");

        for (int i = 0; i < task.PromptQueue.Count; i++)
        {
            int index = i;
            var item = task.PromptQueue[i];
            bool selected = i == task.ActivePromptIndex;
            bool paintSelected = !skipPosition && selected;
            bool hasClose = task.PromptQueue.Count > 1 && !_armed;

            var pill = new Border
            {
                CornerRadius = new CornerRadius(7),
                Height = 26,
                Margin = new Thickness(0, 0, i < task.PromptQueue.Count - 1 ? 2 : 0, 0),
                ClipToBounds = true,
                Tag = selected ? "active-step" : null,
            };
            if (paintSelected && (!IsLoaded || PromptStepPill.Opacity < 0.05))
                pill.SetResourceReference(Border.BackgroundProperty, "ModeSelectedBrush");
            else
                pill.Background = Brushes.Transparent;

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var btn = new Button
            {
                Style = stepStyle,
                Tag = selected ? "selected" : null,
                Padding = hasClose ? new Thickness(9, 0, 4, 0) : new Thickness(10, 0, 10, 0),
            };
            btn.Click += (_, _) => SwitchActivePrompt(index);

            var inner = new StackPanel { Orientation = Orientation.Horizontal };
            var dot = new Ellipse
            {
                Width = 5.5,
                Height = 5.5,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            ApplyPromptStepDot(dot, item, paintSelected);
            inner.Children.Add(dot);

            string statusSuffix = item.State switch
            {
                PromptItemState.Completed => " · " + Loc.T("queue.status.done"),
                PromptItemState.Running => " · " + Loc.T("queue.status.running"),
                PromptItemState.Dispatched => " · " + Loc.T("queue.status.dispatched"),
                _ => "",
            };
            var lbl = new TextBlock
            {
                Text = Loc.T("queue.stepDefault", i + 1) + (selected || !_armed ? "" : statusSuffix),
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center,
            };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, paintSelected ? "AccentTextBrush" : "TextSecondaryBrush");
            inner.Children.Add(lbl);
            btn.Content = inner;
            btn.ApplyTemplate();
            row.Children.Add(btn);

            Button? closeBtn = null;
            if (hasClose)
            {
                closeBtn = new Button
                {
                    Style = closeStyle,
                    Width = 18,
                    Height = 18,
                    Margin = new Thickness(0, 0, 3, 0),
                    ToolTip = Loc.T("queue.removeStep"),
                };
                closeBtn.SetResourceReference(Control.ForegroundProperty, paintSelected ? "AccentTextBrush" : "TextTertiaryBrush");
                closeBtn.Content = new TextBlock
                {
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe UI"),
                    FontSize = 8,
                    Text = "\uE8BB",
                };
                closeBtn.Click += (_, _) => RemovePromptStep(index);
                closeBtn.ApplyTemplate();
                row.Children.Add(closeBtn);
            }

            pill.Child = row;
            if (i == _swappedPromptIndex && IsLoaded && SystemParameters.ClientAreaAnimation)
            {
                var shift = new TranslateTransform(_swappedPromptDelta * 20, 0);
                pill.RenderTransform = shift;
                shift.BeginAnimation(TranslateTransform.XProperty, Anim(_swappedPromptDelta * 20, 0, 300, Motion.QuartOut));
            }
            PromptStepsPanel.Children.Add(pill);
            var meta = new StepTabMeta(item, pill, btn, dot, lbl, closeBtn) { InkCovered = paintSelected };
            _stepTabMetas.Add(meta);
        }
        _swappedPromptIndex = -1;
        _swappedPromptDelta = 0;

        SyncAddWrapState(
            BtnAddPromptWrap, BtnAddPrompt,
            isEnabled: !_armed && task.PromptQueue.Count < ContinueTask.MaxPromptItems,
            hideWrap: _armed && task.PromptQueue.Count >= ContinueTask.MaxPromptItems,
            tooltip: Loc.T(task.PromptQueue.Count >= ContinueTask.MaxPromptItems ? "queue.addStepMax" : "queue.addStep"));
        UpdateStepOrderButtons();

        if (!skipPosition)
        {
            if (IsLoaded && PromptStepsHost != null && PromptStepsHost.IsVisible)
            {
                PromptStepsHost.UpdateLayout();
                PositionPromptStepPill(animatePill);
            }
            else
            {
                Dispatcher.BeginInvoke(new Action(() => PositionPromptStepPill(animatePill)), DispatcherPriority.Loaded);
            }
        }
    }

    void PositionPromptStepPill(bool animate)
    {
        PositionCapsulePill(
            PromptStepsHost, PromptStepsViewport, PromptStepsPanel, PromptStepPill, PromptStepGhostLayer,
            "active-step", _stepTabMetas, ActiveTask.ActivePromptIndex, m => m.Pill,
            ApplyPromptStepInkState,
            ref _stepCapsuleTicker, () => _stepCapsuleTicker = null,
            ref _stepPillTicker, () => _stepPillTicker = null, t => _stepPillTicker = t,
            animate);
    }

    void PositionCapsulePill<TMeta>(
        Border? host,
        FrameworkElement? viewport,
        StackPanel? panel,
        Border? pill,
        Canvas? ghostLayer,
        string activeTag,
        IReadOnlyList<TMeta> metas,
        int activeIndex,
        Func<TMeta, Border> getItemPill,
        Action<int, bool> applyInk,
        ref FrameTicker? capsuleTicker,
        Action clearCapsuleTicker,
        ref FrameTicker? pillTicker,
        Action clearPillTicker,
        Action<FrameTicker?> setPillTicker,
        bool animate)
    {
        if (panel == null || pill == null || viewport == null) return;
        if (capsuleTicker != null)
        {
            capsuleTicker.Cancel();
            clearCapsuleTicker();
            ghostLayer?.Children.Clear();
            foreach (Border b in panel.Children)
            {
                b.RenderTransform = Transform.Identity;
                b.Opacity = 1;
            }
            if (host != null)
            {
                host.Width = double.NaN;
                if (IsLoaded && host.IsVisible) host.UpdateLayout();
            }
        }

        var selectedPill = panel.Children.OfType<Border>().FirstOrDefault(b => Equals(b.Tag, activeTag));
        if (selectedPill == null) return;
        if (selectedPill.ActualWidth <= 0 && IsLoaded && host != null && host.IsVisible)
            host.UpdateLayout();
        if (selectedPill.ActualWidth <= 0) return;

        if (pill.RenderTransform is not TranslateTransform tt || tt.IsFrozen)
        {
            tt = new TranslateTransform();
            pill.RenderTransform = tt;
        }

        double fromX = tt.X;
        double fromW = pill.ActualWidth > 0 ? pill.ActualWidth : pill.Width;
        double targetX = selectedPill.TranslatePoint(new Point(), viewport).X;
        double targetW = selectedPill.ActualWidth;
        bool runAnim = animate && IsLoaded && (host?.IsVisible ?? true) && SystemParameters.ClientAreaAnimation
            && pill.Opacity > 0.5 && !double.IsNaN(fromW) && fromW > 0;

        pillTicker?.Cancel();
        clearPillTicker();
        tt.BeginAnimation(TranslateTransform.XProperty, null);
        pill.BeginAnimation(WidthProperty, null);

        foreach (Border b in panel.Children) b.Background = Brushes.Transparent;
        pill.Opacity = 1;

        if (!runAnim)
        {
            tt.X = targetX;
            pill.Width = targetW;
            for (int i = 0; i < metas.Count; i++) applyInk(i, i == activeIndex);
            return;
        }

        int n = metas.Count;
        var itemXs = new double[n];
        var itemWs = new double[n];
        for (int i = 0; i < n; i++)
        {
            var itemPill = getItemPill(metas[i]);
            itemXs[i] = itemPill.TranslatePoint(new Point(), viewport).X;
            itemWs[i] = itemPill.ActualWidth;
        }

        FrameTicker? ticker = null;
        ticker = new FrameTicker(340,
            onFrame: (_, u) =>
            {
                double p = Motion.QuartOutValue(u);
                double curX = fromX + (targetX - fromX) * p;
                double curW = fromW + (targetW - fromW) * p;
                tt.X = curX;
                pill.Width = curW;
                for (int i = 0; i < n; i++)
                {
                    double overlap = Math.Max(0, Math.Min(curX + curW, itemXs[i] + itemWs[i]) - Math.Max(curX, itemXs[i]));
                    applyInk(i, itemWs[i] > 0 && overlap >= itemWs[i] * 0.55);
                }
            },
            onComplete: () =>
            {
                clearPillTicker();
                tt.X = targetX;
                pill.Width = targetW;
                for (int i = 0; i < n; i++) applyInk(i, i == activeIndex);
            });

        setPillTicker(ticker);
        ticker.Start();
    }

    void SaveTasks()
    {
        if (!IsLoaded || _syncingTaskUi || _loading) return;
        _settings.Tasks = TaskList.Select(t => t.CloneForSave()).ToList();
        _settings.Save();
    }

    bool IsTaskRunnable(ContinueTask t)
    {
        if (!t.IsComplete) return false;
        if (_threads.Count > 0)
            return _threads.Exists(th => string.Equals(th.Id, t.ThreadId, StringComparison.OrdinalIgnoreCase));
        return ConvoPick.SelectedItem is CodexService.RunningThread sel
            && string.Equals(sel.Id, t.ThreadId, StringComparison.OrdinalIgnoreCase);
    }

    bool AllTasksValid
    {
        get
        {
            if (TaskList.Count == 0) return false;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in TaskList)
            {
                if (!IsTaskRunnable(t)) return false;
                if (!seen.Add(t.ThreadId!)) return false;
            }
            return true;
        }
    }

    string FormatArmedTargetNames()
    {
        var names = TaskList
            .Where(t => !string.IsNullOrWhiteSpace(t.ThreadId))
            .Select(t => string.IsNullOrWhiteSpace(t.ThreadName) ? t.ThreadId! : t.ThreadName)
            .ToList();
        if (names.Count == 0) return DisplayName();
        return string.Join(Loc.IsZh() ? "、" : ", ", names);
    }

    string[] ArmedTargetHighlights(string timeStr)
    {
        var list = new List<string> { timeStr };
        foreach (var t in TaskList)
        {
            if (!string.IsNullOrWhiteSpace(t.ThreadName)) list.Add(t.ThreadName);
        }
        return list.ToArray();
    }
}
