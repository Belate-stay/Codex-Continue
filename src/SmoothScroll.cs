using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace CodexContinue;

/// <summary>
/// Attached nonlinear smooth scrolling behavior for all ScrollViewers and FlowDocumentScrollViewers.
/// Uses frame-rate-independent fast-start exponential deceleration matching Windows 11 / iOS inertia curves.
/// </summary>
public static class SmoothScroll
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(SmoothScroll),
        new PropertyMetadata(false, OnIsEnabledChanged));

    static readonly DependencyProperty ControllerProperty = DependencyProperty.RegisterAttached(
        "Controller",
        typeof(ScrollController),
        typeof(SmoothScroll),
        new PropertyMetadata(null));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ScrollViewer sv)
        {
            Attach(sv, (bool)e.NewValue);
        }
        else if (d is FlowDocumentScrollViewer docViewer)
        {
            if ((bool)e.NewValue)
            {
                docViewer.Loaded += DocViewer_Loaded;
                if (docViewer.IsLoaded && FindVisualScrollViewer(docViewer) is { } inner)
                    Attach(inner, true);
            }
            else
            {
                docViewer.Loaded -= DocViewer_Loaded;
                if (FindVisualScrollViewer(docViewer) is { } inner)
                    Attach(inner, false);
            }
        }
    }

    static void DocViewer_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FlowDocumentScrollViewer docViewer && FindVisualScrollViewer(docViewer) is { } inner)
            Attach(inner, GetIsEnabled(docViewer));
    }

    static ScrollViewer? FindVisualScrollViewer(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv) return sv;
            if (FindVisualScrollViewer(child) is { } found) return found;
        }
        return null;
    }

    static void Attach(ScrollViewer sv, bool enable)
    {
        if (sv.GetValue(ControllerProperty) is ScrollController existing)
        {
            if (enable) return;
            existing.Detach();
            sv.ClearValue(ControllerProperty);
            return;
        }
        if (enable)
        {
            var ctrl = new ScrollController(sv);
            sv.SetValue(ControllerProperty, ctrl);
        }
    }

    internal static void StopMotion(ScrollViewer sv)
    {
        if (sv.GetValue(ControllerProperty) is ScrollController ctrl)
            ctrl.SyncToCurrent();
    }

    sealed class ScrollController
    {
        readonly ScrollViewer _sv;
        readonly Stopwatch _clock = new();
        double _current;
        double _target;
        double _lastApplied;
        double _prevSec;
        bool _active;

        public ScrollController(ScrollViewer sv)
        {
            _sv = sv;
            _sv.PreviewMouseWheel += OnPreviewMouseWheel;
            _sv.ScrollChanged += OnScrollChanged;
            _sv.Unloaded += OnUnloaded;
        }

        public void Detach()
        {
            Stop();
            _sv.PreviewMouseWheel -= OnPreviewMouseWheel;
            _sv.ScrollChanged -= OnScrollChanged;
            _sv.Unloaded -= OnUnloaded;
        }

        public void SyncToCurrent()
        {
            Stop();
            _current = _target = _lastApplied = _sv.VerticalOffset;
        }

        void OnUnloaded(object sender, RoutedEventArgs e) => Stop();

        void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (!_active) return;
            // Respect external scroll actions (thumb drag, ScrollToEnd, PageDown, keyboard).
            if (Math.Abs(e.VerticalOffset - _lastApplied) > 1.5)
                SyncToCurrent();
        }

        bool HasInnerScrollableHandler(DependencyObject? cur, int wheelDelta)
        {
            while (cur != null && cur != _sv)
            {
                if (cur is ScrollViewer inner && inner.IsVisible && inner.ScrollableHeight > 0.5)
                {
                    bool canScrollDir = wheelDelta < 0
                        ? inner.VerticalOffset < inner.ScrollableHeight - 0.5
                        : inner.VerticalOffset > 0.5;
                    if (canScrollDir) return true;
                }
                cur = cur is Visual or System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(cur)
                    : LogicalTreeHelper.GetParent(cur);
            }
            return false;
        }

        void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (!_sv.IsVisible || _sv.ScrollableHeight <= 0 || e.Delta == 0) return;
            if (!SystemParameters.ClientAreaAnimation) return;
            if (HasInnerScrollableHandler(e.OriginalSource as DependencyObject, e.Delta)) return;

            e.Handled = true;
            bool isTextBoxHost = _sv.TemplatedParent is TextBoxBase;
            bool usePixelUnits = !_sv.CanContentScroll || isTextBoxHost;
            double stepSize = isTextBoxHost ? 68.0 : (_sv.CanContentScroll ? 3.0 : 96.0);
            double delta = -(e.Delta / 120.0) * stepSize;

            if (!_active)
            {
                _current = _lastApplied = _sv.VerticalOffset;
                _target = _current;
            }
            else if (Math.Sign(delta) != Math.Sign(_target - _current) && Math.Abs(_target - _current) > 0.5)
            {
                // Reverse direction cleanly from live position without fighting lingering momentum.
                _target = _current;
            }

            _target = Math.Clamp(_target + delta, 0, _sv.ScrollableHeight);
            if (!_active)
            {
                _active = true;
                _prevSec = 0;
                _clock.Restart();
                CompositionTarget.Rendering += OnRendering;
            }
        }

        void OnRendering(object? sender, EventArgs e)
        {
            if (!_active) return;
            double nowSec = _clock.Elapsed.TotalSeconds;
            double dt = Math.Clamp(nowSec - _prevSec, 1.0 / 240.0, 0.05);
            _prevSec = nowSec;

            // Nonlinear fast-start, silky ease-out decay.
            double factor = 1.0 - Math.Exp(-dt * 14.0);
            _current += (_target - _current) * factor;

            bool isTextBoxHost = _sv.TemplatedParent is TextBoxBase;
            bool usePixelUnits = !_sv.CanContentScroll || isTextBoxHost;
            double threshold = usePixelUnits ? 0.35 : 0.02;
            if (Math.Abs(_target - _current) <= threshold)
            {
                _current = _lastApplied = _target;
                _sv.ScrollToVerticalOffset(_target);
                Stop();
                return;
            }

            _lastApplied = _current;
            _sv.ScrollToVerticalOffset(_current);
        }

        void Stop()
        {
            if (!_active) return;
            _active = false;
            CompositionTarget.Rendering -= OnRendering;
            _clock.Stop();
        }
    }
}
