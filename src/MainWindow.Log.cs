using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace CodexContinue;

/// <summary>
/// Beta 1.4.0 structured Run Log:
/// - Fine ClearType Noto Sans CJK body + fixed-width Cascadia Mono timestamps
/// - Uniform semantic badge colors: Green (normal) / Red (failure/exhausted) on timeline, Blue (normal) / Red (error) on pinned Task
/// - Far-right "All" filter with nonlinear sliding pill capsule mirroring ModePill
/// </summary>
public partial class MainWindow
{
    internal enum LogCategory { Connect, Disconnect, Detect, Run, Send, Shutdown, Task }

    internal sealed class LogSpanRecord
    {
        public int Start { get; set; }
        public int Length { get; set; }
        public string BrushKey { get; set; } = "ErrBrush";
    }

    internal sealed class LogEntryRecord
    {
        public DateTime Timestamp { get; set; }
        public string[] Categories { get; set; } = Array.Empty<string>();
        public bool[]? BadgeErrors { get; set; }
        public string Message { get; set; } = "";
        public string? Detail { get; set; }
        public string[]? RedHighlights { get; set; }
        public string[]? AccentHighlights { get; set; }
        public LogSpanRecord[]? Spans { get; set; }
    }

    internal readonly record struct LogTemplateArg(string Text, string? BrushKey);

    internal static string? LogFilePathOverride { get; set; }
    static string LogFilePath => LogFilePathOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CodexContinue",
        "logs.json");

    const int MaxLogEntries = 500;
    readonly List<LogEntryRecord> _logEntries = new();
    string _logFilter = "all";
    DoubleAnimation? _logFilterSlide;
    bool _updatingLogFilters;

    bool IsPersistentLogMode => string.Equals(_settings.LogMode, "persistent", StringComparison.OrdinalIgnoreCase);

    internal static string FormatPromptPreview(string? text)
    {
        string clean = string.Join(" ", (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (clean.Length == 0) clean = CodexService.BuiltInContinuePrompt();
        var info = new StringInfo(clean);
        return info.LengthInTextElements > 8
            ? info.SubstringByTextElements(0, 8) + "...."
            : clean;
    }

    void AddLogEntry(string message, IReadOnlyList<string> blueParts) =>
        WriteLog(LogCategory.Detect, message, null, blueParts as string[] ?? blueParts.ToArray());

    internal void WriteLog(LogCategory category, string message, string? detail = null, params string[] highlights) =>
        WriteLogCore(new[] { category }, new[] { category == LogCategory.Disconnect }, message, detail, redHighlights: null, accentHighlights: highlights, spans: null);

    internal void WriteLogStatus(LogCategory category, bool isError, string message, string? detail = null, params string[] highlights) =>
        WriteLogCore(new[] { category }, new[] { isError }, message, detail, redHighlights: null, accentHighlights: highlights, spans: null);

    internal void WriteLogMulti(
        LogCategory[] categories,
        string message,
        string? detail = null,
        string[]? redHighlights = null,
        string[]? accentHighlights = null,
        LogSpanRecord[]? spans = null) =>
        WriteLogCore(categories, null, message, detail, redHighlights, accentHighlights, spans);

    internal void WriteLogBadges(
        LogCategory[] categories,
        bool[] badgeErrors,
        string message,
        string? detail = null,
        string[]? redHighlights = null,
        string[]? accentHighlights = null) =>
        WriteLogCore(categories, badgeErrors, message, detail, redHighlights, accentHighlights, null);

    void WriteLogCore(
        LogCategory[] categories,
        bool[]? badgeErrors,
        string message,
        string? detail,
        string[]? redHighlights,
        string[]? accentHighlights,
        LogSpanRecord[]? spans)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() =>
                WriteLogCore(categories, badgeErrors, message, detail, redHighlights, accentHighlights, spans)));
            return;
        }
        if (LogList == null) return;
        if (categories == null || categories.Length == 0) categories = new[] { LogCategory.Detect };

        var resolvedErrors = badgeErrors != null && badgeErrors.Length == categories.Length
            ? badgeErrors
            : categories.Select(c => c == LogCategory.Disconnect).ToArray();

        var record = new LogEntryRecord
        {
            Timestamp = _clock(),
            Categories = categories.Select(c => c.ToString()).ToArray(),
            BadgeErrors = resolvedErrors,
            Message = message,
            Detail = detail,
            RedHighlights = redHighlights is { Length: > 0 } ? redHighlights : null,
            AccentHighlights = accentHighlights is { Length: > 0 } ? accentHighlights : null,
            Spans = spans is { Length: > 0 } ? spans : null,
        };

        AppendLogRecord(record, animate: true);
        if (IsPersistentLogMode) SavePersistedLogs();
    }

    internal void WriteLogTemplate(
        LogCategory[] categories,
        string template,
        string? detail = null,
        params LogTemplateArg[] args)
    {
        var (text, spans) = FormatTemplateWithSpans(template, args);
        WriteLogCore(categories, categories.Select(_ => false).ToArray(), text, detail, null, null, spans);
    }

    static (string Text, LogSpanRecord[] Spans) FormatTemplateWithSpans(string template, params LogTemplateArg[] args)
    {
        var sb = new System.Text.StringBuilder();
        var spans = new List<LogSpanRecord>();
        int i = 0;
        while (i < template.Length)
        {
            if (template[i] == '{')
            {
                int close = template.IndexOf('}', i + 1);
                if (close > i + 1 && int.TryParse(template.Substring(i + 1, close - i - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx)
                    && idx >= 0 && idx < args.Length)
                {
                    var arg = args[idx];
                    int start = sb.Length;
                    string val = arg.Text ?? "";
                    sb.Append(val);
                    if (!string.IsNullOrEmpty(arg.BrushKey) && val.Length > 0)
                        spans.Add(new LogSpanRecord { Start = start, Length = val.Length, BrushKey = arg.BrushKey });
                    i = close + 1;
                    continue;
                }
            }
            sb.Append(template[i]);
            i++;
        }
        return (sb.ToString(), spans.ToArray());
    }

    void AppendLogRecord(LogEntryRecord record, bool animate)
    {
        _logEntries.Add(record);
        while (_logEntries.Count > MaxLogEntries)
            _logEntries.RemoveAt(0);

        var row = BuildLogRow(record);
        LogList.Children.Add(row);
        while (LogList.Children.Count > MaxLogEntries)
            LogList.Children.RemoveAt(0);

        UpdateLogChrome();
        if (animate && IsUiLoaded && SystemParameters.ClientAreaAnimation && row.Visibility == Visibility.Visible)
            Motion.SlideFadeIn(row, Motion.Normal, 4);
        LogScroll.ScrollToEnd();
    }

    Border BuildLogRow(LogEntryRecord record)
    {
        var cats = ParseCategories(record.Categories);
        var errors = record.BadgeErrors;
        var row = new Border
        {
            Tag = cats,
            Padding = new Thickness(0, 10, 0, 10),
        };

        var stack = new StackPanel();
        var grid = new Grid();
        double stampWidth = IsPersistentLogMode ? 156 : 72;
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(stampWidth) }); // fixed timestamp col
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 1..n semantic pills
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // message

        string fmt = IsPersistentLogMode ? "yyyy-MM-dd HH:mm:ss" : "HH:mm:ss";
        var stamp = new TextBlock
        {
            Text = record.Timestamp.ToString(fmt, CultureInfo.InvariantCulture),
            FontFamily = (FontFamily)FindResource("MonoTimeFont"),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 0, 10, 0),
        };
        TextOptions.SetTextFormattingMode(stamp, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(stamp, TextRenderingMode.ClearType);
        stamp.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
        grid.Children.Add(stamp);

        var pillPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        };
        for (int i = 0; i < cats.Length; i++)
        {
            bool isErr = errors != null && i < errors.Length
                ? errors[i]
                : cats[i] == LogCategory.Disconnect;
            pillPanel.Children.Add(BuildCategoryBadge(cats[i], isErr, rightMargin: 4));
        }
        Grid.SetColumn(pillPanel, 1);
        grid.Children.Add(pillPanel);

        var tb = BuildMessageBlock(record.Message, record.RedHighlights, record.AccentHighlights, record.Spans);
        Grid.SetColumn(tb, 2);
        grid.Children.Add(tb);
        stack.Children.Add(grid);

        if (!string.IsNullOrWhiteSpace(record.Detail))
        {
            var det = new TextBlock
            {
                Text = record.Detail.Trim(),
                FontFamily = (FontFamily)FindResource("LogFont"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            TextOptions.SetTextFormattingMode(det, TextFormattingMode.Ideal);
            TextOptions.SetTextRenderingMode(det, TextRenderingMode.ClearType);
            det.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            stack.Children.Add(det);
        }

        var divider = new System.Windows.Shapes.Rectangle
        {
            Height = 1,
            Margin = new Thickness(0, 9, 0, 0),
        };
        divider.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "HairlineBrush");
        stack.Children.Add(divider);

        row.Child = stack;
        row.Visibility = MatchesLogFilter(cats) ? Visibility.Visible : Visibility.Collapsed;
        return row;
    }

    Border BuildCategoryBadge(LogCategory cat, bool isError, double rightMargin = 4)
    {
        string catKey = CategoryTextKey(cat);
        string bgKey, fgKey;
        if (cat == LogCategory.Task)
        {
            bgKey = isError ? "ErrBgBrush" : "TaskBlueBgBrush";
            fgKey = isError ? "ErrBrush" : "TaskBlueBrush";
        }
        else
        {
            bgKey = isError ? "ErrBgBrush" : "OkBgBrush";
            fgKey = isError ? "ErrBrush" : "OkBrush";
        }

        var badge = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 2.5, 7, 2.5),
            Margin = new Thickness(0, 0, rightMargin, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        badge.SetResourceReference(Border.BackgroundProperty, bgKey);
        var badgeText = new TextBlock
        {
            Text = Loc.T(catKey),
            FontFamily = (FontFamily)FindResource("LogFont"),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        TextOptions.SetTextFormattingMode(badgeText, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(badgeText, TextRenderingMode.ClearType);
        badgeText.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
        badge.Child = badgeText;
        return badge;
    }

    static string CategoryTextKey(LogCategory cat) => cat switch
    {
        LogCategory.Connect => "log.cat.connect",
        LogCategory.Disconnect => "log.cat.disconnect",
        LogCategory.Detect => "log.cat.detect",
        LogCategory.Run => "log.cat.run",
        LogCategory.Send => "log.cat.send",
        LogCategory.Shutdown => "log.cat.shutdown",
        LogCategory.Task => "log.cat.task",
        _ => "log.cat.detect",
    };

    TextBlock BuildMessageBlock(
        string message,
        string[]? redHighlights,
        string[]? accentHighlights,
        LogSpanRecord[]? explicitSpans = null)
    {
        var tb = new TextBlock
        {
            FontFamily = (FontFamily)FindResource("LogFont"),
            FontSize = 13,
            LineHeight = 21,
            FontWeight = FontWeights.Normal,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        TextOptions.SetTextFormattingMode(tb, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(tb, TextRenderingMode.ClearType);

        Run MakeRun(string text, string brushKey, bool emphasize = false)
        {
            var r = new Run(text);
            r.SetResourceReference(Run.ForegroundProperty, brushKey);
            if (emphasize) r.FontWeight = FontWeights.SemiBold;
            return r;
        }

        if (explicitSpans is { Length: > 0 })
        {
            int pos = 0;
            foreach (var sp in explicitSpans.OrderBy(s => s.Start))
            {
                if (sp.Start < pos || sp.Start >= message.Length || sp.Length <= 0) continue;
                int len = Math.Min(sp.Length, message.Length - sp.Start);
                if (sp.Start > pos) tb.Inlines.Add(MakeRun(message[pos..sp.Start], "TextPrimaryBrush"));
                tb.Inlines.Add(MakeRun(message.Substring(sp.Start, len), sp.BrushKey, emphasize: true));
                pos = sp.Start + len;
            }
            if (pos < message.Length) tb.Inlines.Add(MakeRun(message[pos..], "TextPrimaryBrush"));
            return tb;
        }

        var tokens = new List<(string token, string brushKey)>();
        if (redHighlights != null)
            foreach (var p in redHighlights)
                if (!string.IsNullOrEmpty(p)) tokens.Add((p, "ErrBrush"));
        if (accentHighlights != null)
            foreach (var p in accentHighlights)
                if (!string.IsNullOrEmpty(p)) tokens.Add((p, "LogAccentBrush"));

        string rest = message;
        while (rest.Length > 0)
        {
            int bestIdx = -1, bestLen = 0;
            string bestBrush = "LogAccentBrush";
            foreach (var (part, brushKey) in tokens)
            {
                int i = rest.IndexOf(part, StringComparison.Ordinal);
                if (i >= 0 && (bestIdx < 0 || i < bestIdx || (i == bestIdx && part.Length > bestLen)))
                {
                    bestIdx = i;
                    bestLen = part.Length;
                    bestBrush = brushKey;
                }
            }
            if (bestIdx < 0)
            {
                tb.Inlines.Add(MakeRun(rest, "TextPrimaryBrush"));
                break;
            }
            if (bestIdx > 0) tb.Inlines.Add(MakeRun(rest[..bestIdx], "TextPrimaryBrush"));
            tb.Inlines.Add(MakeRun(rest.Substring(bestIdx, bestLen), bestBrush, emphasize: bestBrush == "ErrBrush"));
            rest = rest[(bestIdx + bestLen)..];
        }
        return tb;
    }

    static LogCategory[] ParseCategories(string[]? names)
    {
        if (names == null || names.Length == 0) return new[] { LogCategory.Detect };
        var list = new List<LogCategory>(names.Length);
        foreach (var n in names)
            if (Enum.TryParse<LogCategory>(n, ignoreCase: true, out var cat)) list.Add(cat);
        return list.Count > 0 ? list.ToArray() : new[] { LogCategory.Detect };
    }

    internal void LoadPersistedLogs()
    {
        if (LogList == null) return;
        _logEntries.Clear();
        LogList.Children.Clear();
        if (IsPersistentLogMode)
        {
            try
            {
                string path = LogFilePath;
                if (File.Exists(path))
                {
                    var loaded = JsonSerializer.Deserialize<List<LogEntryRecord>>(File.ReadAllText(path));
                    if (loaded != null)
                    {
                        foreach (var item in loaded.TakeLast(MaxLogEntries))
                            _logEntries.Add(item);
                    }
                }
            }
            catch { }
        }
        RebuildLogRowsFromEntries();
    }

    internal void SavePersistedLogs()
    {
        if (!IsPersistentLogMode) return;
        try
        {
            string path = LogFilePath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_logEntries, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    internal void DeletePersistedLogs()
    {
        try
        {
            string path = LogFilePath;
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    internal void RebuildLogRowsFromEntries()
    {
        if (LogList == null) return;
        LogList.Children.Clear();
        foreach (var rec in _logEntries)
            LogList.Children.Add(BuildLogRow(rec));
        UpdateLogChrome();
        LogScroll?.ScrollToEnd();
    }

    bool MatchesLogFilter(LogCategory[] cats) => _logFilter switch
    {
        "conn" => cats.Any(c => c is LogCategory.Connect or LogCategory.Detect),
        "run" => cats.Any(c => c is LogCategory.Run or LogCategory.Send),
        "alert" => cats.Any(c => c is LogCategory.Disconnect or LogCategory.Shutdown),
        _ => true,
    };

    void ApplyLogFilter(bool animate = false)
    {
        if (LogList == null) return;
        foreach (UIElement child in LogList.Children)
        {
            if (child is Border b && b.Tag is LogCategory[] cats)
                b.Visibility = MatchesLogFilter(cats) ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateLogChrome();
        if (animate && IsUiLoaded && SystemParameters.ClientAreaAnimation)
            Motion.SlideFadeIn(LogList, Motion.Normal, 4);
    }

    void UpdateLogChrome()
    {
        if (LogList == null || LogEmptyHint == null || LogCountText == null) return;
        int visibleCount = 0;
        foreach (UIElement child in LogList.Children)
            if (child.Visibility == Visibility.Visible) visibleCount++;
        LogEmptyHint.Visibility = visibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        LogCountText.Text = Loc.T("log.count", visibleCount);
    }

    void LogFilterTrack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_updatingLogFilters && _logFilterSlide == null)
            MoveLogFilterPill(animate: false);
    }

    void LogFilter_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        if (sender is RadioButton rb && rb.Tag is string tag)
        {
            _logFilter = tag;
            MoveLogFilterPill(animate: IsUiLoaded && LogPage.Visibility == Visibility.Visible);
            ApplyLogFilter(animate: true);
        }
    }

    internal void MoveLogFilterPill(bool animate)
    {
        if (LogFilterHost == null || LogFilterPill == null || LogFilterButtons == null) return;
        RadioButton? target = null;
        foreach (var child in LogFilterButtons.Children)
            if (child is RadioButton rb && (string)rb.Tag == _logFilter) { target = rb; break; }
        target ??= LogFilterAll;
        if (target == null) return;

        _updatingLogFilters = true;
        LogFilterHost.UpdateLayout();
        _updatingLogFilters = false;

        if (target.ActualWidth <= 0) return;

        var transform = (TranslateTransform)LogFilterPill.RenderTransform;
        double fromX = transform.X;
        double fromWidth = double.IsNaN(LogFilterPill.Width) || LogFilterPill.Width <= 0 ? target.ActualWidth : LogFilterPill.Width;
        double x = target.TranslatePoint(new Point(), LogFilterHost).X;
        animate &= SystemParameters.ClientAreaAnimation;

        _logFilterSlide = null;
        CompositionTarget.Rendering -= LogFilterPill_Rendering;
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        LogFilterPill.BeginAnimation(WidthProperty, null);

        transform.X = animate ? fromX : x;
        LogFilterPill.Width = animate ? fromWidth : target.ActualWidth;
        if (animate)
        {
            var slide = new DoubleAnimation(fromX, x, TimeSpan.FromMilliseconds(340)) { EasingFunction = Motion.QuartOut };
            Timeline.SetDesiredFrameRate(slide, 240);
            var wAnim = new DoubleAnimation(fromWidth, target.ActualWidth, slide.Duration) { EasingFunction = Motion.QuartOut };
            Timeline.SetDesiredFrameRate(wAnim, 240);
            _logFilterSlide = slide;
            slide.Completed += (_, _) =>
            {
                if (ReferenceEquals(_logFilterSlide, slide)) MoveLogFilterPill(animate: false);
            };
            transform.BeginAnimation(TranslateTransform.XProperty, slide);
            LogFilterPill.BeginAnimation(WidthProperty, wAnim);
            CompositionTarget.Rendering += LogFilterPill_Rendering;
        }
        UpdateLogFilterInk();
    }

    void LogFilterPill_Rendering(object? sender, EventArgs e) => UpdateLogFilterInk();

    void UpdateLogFilterInk()
    {
        if (LogFilterButtons == null || LogFilterHost == null || LogFilterPill == null || double.IsNaN(LogFilterPill.Width)) return;
        double left = ((TranslateTransform)LogFilterPill.RenderTransform).X;
        double right = left + LogFilterPill.Width;
        foreach (var child in LogFilterButtons.Children)
        {
            if (child is not RadioButton rb || rb.ActualWidth <= 0) continue;
            double x = rb.TranslatePoint(new Point(), LogFilterHost).X;
            double mid = x + rb.ActualWidth / 2;
            bool covered = mid >= left && mid <= right;
            rb.SetResourceReference(ForegroundProperty, covered ? "AccentTextBrush" : "TextSecondaryBrush");
        }
    }

    void BtnClearLog_Click(object sender, RoutedEventArgs e)
    {
        ShowHint(
            Loc.T(IsPersistentLogMode ? "log.clearConfirmBodyPersistent" : "log.clearConfirmBody"),
            confirm: ClearAllLogs,
            title: Loc.T("log.clearConfirmTitle"));
    }

    void ClearAllLogs()
    {
        _logEntries.Clear();
        LogList.Children.Clear();
        if (IsPersistentLogMode) DeletePersistedLogs();
        UpdateLogChrome();
    }

    internal void RefreshPinnedTaskBar()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(RefreshPinnedTaskBar));
            return;
        }
        if (PinnedTasksCard == null || PinnedTasksList == null) return;
        PinnedTasksList.Children.Clear();

        if (!_armed)
        {
            PinnedTasksCard.Visibility = Visibility.Collapsed;
            return;
        }

        DateTime now = _clock();
        bool quotaExhausted = _snap.State != QuotaState.Unknown && _snap.IsExhausted(now);
        DateTime? etaTime = _snap.ResetAt ?? _target ?? _exhaustedAt?.AddHours(5);
        string? eta = etaTime.HasValue ? FormatResetEta(etaTime.Value, now) : null;
        bool hasConnOrQuotaIssue = _isDisconnected || _conn is ConnState.Offline or ConnState.NoNetwork || _snap.State == QuotaState.Unknown;

        foreach (var task in TaskList)
        {
            if (task.Completed) continue;

            string? promptText = null;
            int idx = task.NextUnsentIndex;
            if (idx >= 0)
            {
                promptText = task.PromptQueue[idx].Text;
            }
            else if (task.HasBuiltinContinuePending && !task.SentThisCycle && task.DispatchedKind != DispatchKind.Continue)
            {
                promptText = CodexService.BuiltInContinuePrompt();
            }

            if (string.IsNullOrWhiteSpace(promptText)) continue;

            string preview = FormatPromptPreview(promptText);
            string convoName = !string.IsNullOrWhiteSpace(task.ThreadName)
                ? task.ThreadName
                : (string.IsNullOrWhiteSpace(task.ThreadId) ? Loc.T("status.none") : task.ThreadId!);
            string resumeText = Loc.T(task.QuotaContinueEnabled ? "log.resume.on" : "log.resume.off");

            string template;
            LogTemplateArg[] args;
            if (!quotaExhausted)
            {
                template = Loc.T("log.task.pending");
                args = new[]
                {
                    new LogTemplateArg(preview, "ErrBrush"),
                    new LogTemplateArg(convoName, "ErrBrush"),
                    new LogTemplateArg(resumeText, "ErrBrush"),
                };
            }
            else if (!string.IsNullOrWhiteSpace(eta))
            {
                template = Loc.T("log.task.pendingQuotaEta");
                args = new[]
                {
                    new LogTemplateArg(eta!, "LogAccentBrush"),
                    new LogTemplateArg(preview, "ErrBrush"),
                    new LogTemplateArg(convoName, "ErrBrush"),
                    new LogTemplateArg(resumeText, "ErrBrush"),
                };
            }
            else
            {
                template = Loc.T("log.task.pendingQuotaWait");
                args = new[]
                {
                    new LogTemplateArg(preview, "ErrBrush"),
                    new LogTemplateArg(convoName, "ErrBrush"),
                    new LogTemplateArg(resumeText, "ErrBrush"),
                };
            }

            var (msgText, spans) = FormatTemplateWithSpans(template, args);
            var rowGrid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var badge = BuildCategoryBadge(LogCategory.Task, isError: hasConnOrQuotaIssue, rightMargin: 10);
            rowGrid.Children.Add(badge);

            var tb = BuildMessageBlock(msgText, null, null, spans);
            Grid.SetColumn(tb, 1);
            rowGrid.Children.Add(tb);
            PinnedTasksList.Children.Add(rowGrid);
        }

        PinnedTasksCard.Visibility = PinnedTasksList.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
