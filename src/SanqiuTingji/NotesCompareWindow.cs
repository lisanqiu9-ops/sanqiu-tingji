using SanqiuTingji.Localization;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shell;
using System.Windows.Threading;

namespace SanqiuTingji.App;

/// Standalone resizable Liquid Glass side-by-side comparison window for meeting notes versions.
public sealed class NotesCompareWindow : Window
{
    private readonly AppModel model;
    private readonly Action<string>? onAdopted;
    private readonly Border shellBorder;
    private readonly TextBlock titleMeetingText;
    private readonly Button maxBtn;

    private readonly Border leftHeadCard;
    private readonly Border rightHeadCard;
    private readonly ComboBox leftPicker;
    private readonly ComboBox rightPicker;
    private readonly ContentControl leftActionHost;
    private readonly ContentControl rightActionHost;
    private readonly TextBlock leftMetaText;
    private readonly TextBlock rightMetaText;
    private readonly Border leftStaleTag;
    private readonly Border rightStaleTag;
    private readonly WrapPanel leftMetricsPanel;
    private readonly WrapPanel rightMetricsPanel;

    private readonly WrapPanel anchorButtonsPanel;
    private readonly CheckBox syncScrollCheck;
    private readonly ScrollViewer leftScroll;
    private readonly ScrollViewer rightScroll;
    private readonly ContentControl leftNotesHost;
    private readonly ContentControl rightNotesHost;
    private readonly Border toastBanner;
    private readonly TextBlock toastText;
    private readonly DispatcherTimer toastTimer;

    private readonly Dictionary<string, FrameworkElement> leftAnchors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FrameworkElement> rightAnchors = new(StringComparer.Ordinal);
    private readonly List<(string Key, Button Button)> anchorButtons = [];

    private NotesVersionState versionState = NotesVersionState.Empty;
    private string? leftVersionId;
    private string? rightVersionId;
    private string activeAnchorKey = "overview";
    private bool fillingPickers;
    private bool suppressSync;
    private DispatcherTimer? scrollAnimTimer;

    public string SessionId { get; }

    public NotesCompareWindow(AppModel model, string sessionId, string? initialLeftId = null, string? initialRightId = null, Action<string>? onAdopted = null)
    {
        this.model = model;
        this.onAdopted = onAdopted;
        SessionId = sessionId;
        leftVersionId = initialLeftId;
        rightVersionId = initialRightId;

        var work = SystemParameters.WorkArea;
        Title = $"{Brand.Name} · 纪要版本对比";
        Width = Math.Min(1280, Math.Max(900, work.Width - 80));
        Height = Math.Min(800, Math.Max(620, work.Height - 70));
        MinWidth = Math.Min(880, work.Width - 40);
        MinHeight = Math.Min(560, work.Height - 40);
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Theme.GlassWindowFallback;
        Foreground = Theme.Ink;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        Icon = Icons.Mark(64, false);

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 46,
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(16),
            ResizeBorderThickness = new Thickness(6),
            UseAeroCaptionButtons = false,
        });
        Native.ApplyLiquidGlass(this, dark: false);

        // Root layered shell
        var overlayGrid = new Grid();
        var mainGrid = new Grid();
        mainGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Custom glass title bar
        mainGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Dual version head cards
        mainGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Section anchor strip
        mainGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Dual notes scrolls
        mainGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Footer

        // 1. Glass Title Bar
        var titleBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x16, 0x16, 0x28, 0x4C)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 9, 10, 9),
        };
        var titleDock = new DockPanel { LastChildFill = true };
        var captionBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var minBtn = new Button { Content = "—", Style = (Style)FindResource("CaptionBtn"), ToolTip = "最小化" };
        minBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        maxBtn = new Button { Content = "▢", Style = (Style)FindResource("CaptionBtn"), ToolTip = "最大化 / 还原" };
        maxBtn.Click += (_, _) => ToggleMaximize();
        var closeCapBtn = new Button { Content = "✕", Style = (Style)FindResource("CaptionCloseBtn"), ToolTip = "关闭（ESC）" };
        closeCapBtn.Click += (_, _) => Close();
        captionBtns.Children.Add(minBtn);
        captionBtns.Children.Add(maxBtn);
        captionBtns.Children.Add(closeCapBtn);
        DockPanel.SetDock(captionBtns, Dock.Right);
        titleDock.Children.Add(captionBtns);

        var titleLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleLeft.Children.Add(new Image
        {
            Source = Icons.Mark(64, false),
            Width = 22,
            Height = 22,
            Margin = new Thickness(0, 0, 9, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        titleLeft.Children.Add(new TextBlock
        {
            Text = "纪要版本对比",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Theme.Ink,
            VerticalAlignment = VerticalAlignment.Center,
        });
        titleLeft.Children.Add(new TextBlock
        {
            Text = "  ·  ",
            FontSize = 13,
            Foreground = Theme.Grey2,
            VerticalAlignment = VerticalAlignment.Center,
        });
        titleMeetingText = new TextBlock
        {
            FontSize = 13,
            Foreground = Theme.Grey,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 680,
        };
        titleLeft.Children.Add(titleMeetingText);
        titleDock.Children.Add(titleLeft);
        titleBar.Child = titleDock;
        Grid.SetRow(titleBar, 0);
        mainGrid.Children.Add(titleBar);

        // 2. Dual Version Head Strip
        var headsContainer = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x14, 0x16, 0x28, 0x4C)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 12, 18, 11),
        };
        var headsGrid = new Grid();
        headsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        headsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        (leftHeadCard, leftPicker, leftActionHost, leftMetaText, leftStaleTag, leftMetricsPanel) = BuildColumnHead(isLeft: true);
        (rightHeadCard, rightPicker, rightActionHost, rightMetaText, rightStaleTag, rightMetricsPanel) = BuildColumnHead(isLeft: false);

        Grid.SetColumn(leftHeadCard, 0);
        headsGrid.Children.Add(leftHeadCard);

        var swapBtn = new Button
        {
            Content = "⇄",
            Style = (Style)FindResource("GlassCircleBtn"),
            ToolTip = "左右互换版本",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        swapBtn.Click += (_, _) =>
        {
            (leftVersionId, rightVersionId) = (rightVersionId, leftVersionId);
            RenderComparison(animate: true);
        };
        Grid.SetColumn(swapBtn, 1);
        headsGrid.Children.Add(swapBtn);

        Grid.SetColumn(rightHeadCard, 2);
        headsGrid.Children.Add(rightHeadCard);

        headsContainer.Child = headsGrid;
        Grid.SetRow(headsContainer, 1);
        mainGrid.Children.Add(headsContainer);

        // 3. Structural Anchor Alignment Bar
        var anchorStrip = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xAC, 0xF4, 0xF7, 0xFD)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x14, 0x16, 0x28, 0x4C)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 7, 18, 7),
        };
        var anchorDock = new DockPanel { LastChildFill = true };
        syncScrollCheck = new CheckBox
        {
            Content = "双栏联动滚动",
            Style = (Style)FindResource("Switch"),
            IsChecked = true,
            FontSize = 12,
            Foreground = Theme.Grey,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        DockPanel.SetDock(syncScrollCheck, Dock.Right);
        anchorDock.Children.Add(syncScrollCheck);

        anchorButtonsPanel = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        anchorDock.Children.Add(anchorButtonsPanel);
        anchorStrip.Child = anchorDock;
        Grid.SetRow(anchorStrip, 2);
        mainGrid.Children.Add(anchorStrip);

        // 4. Dual Side-by-Side Scrolling Notes Body
        var bodyGrid = new Grid();
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        leftNotesHost = new ContentControl { Margin = new Thickness(18, 14, 14, 24) };
        rightNotesHost = new ContentControl { Margin = new Thickness(14, 14, 18, 24) };

        leftScroll = new ScrollViewer
        {
            Content = leftNotesHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FocusVisualStyle = null,
        };
        rightScroll = new ScrollViewer
        {
            Content = rightNotesHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FocusVisualStyle = null,
        };
        leftScroll.ScrollChanged += (_, e) => SyncScrollPair(leftScroll, rightScroll, e);
        rightScroll.ScrollChanged += (_, e) => SyncScrollPair(rightScroll, leftScroll, e);

        Grid.SetColumn(leftScroll, 0);
        bodyGrid.Children.Add(leftScroll);

        var divider = new Border { Background = new SolidColorBrush(Color.FromArgb(0x18, 0x16, 0x28, 0x4C)) };
        Grid.SetColumn(divider, 1);
        bodyGrid.Children.Add(divider);

        Grid.SetColumn(rightScroll, 2);
        bodyGrid.Children.Add(rightScroll);

        Grid.SetRow(bodyGrid, 3);
        mainGrid.Children.Add(bodyGrid);

        // 5. Minimal Liquid Glass Footer
        var footer = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xBE, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x14, 0x16, 0x28, 0x4C)),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(18, 8, 18, 8),
        };
        var footDock = new DockPanel();
        var closeBtn = new Button
        {
            Content = "关闭窗口",
            Style = (Style)FindResource("Btn"),
            FontSize = 12,
            Padding = new Thickness(14, 5, 14, 5),
        };
        closeBtn.Click += (_, _) => Close();
        DockPanel.SetDock(closeBtn, Dock.Right);
        footDock.Children.Add(closeBtn);

        footDock.Children.Add(new TextBlock
        {
            Text = "按结构模块并排阅读 · 切换「当前采用版」不会删除任何历史版本（按 ESC 关闭）",
            FontSize = 12,
            Foreground = Theme.Grey2,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        footer.Child = footDock;
        Grid.SetRow(footer, 4);
        mainGrid.Children.Add(footer);

        // Floating glass toast inside compare window
        toastText = new TextBlock
        {
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
        };
        toastBanner = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xEA, 0x14, 0x18, 0x24)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(16, 8, 16, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 54),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = toastText,
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Opacity = 0.25, Color = Colors.Black },
        };
        toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2200) };
        toastTimer.Tick += (_, _) =>
        {
            toastTimer.Stop();
            Motion.FadeOut(toastBanner, 180);
        };

        overlayGrid.Children.Add(mainGrid);
        overlayGrid.Children.Add(toastBanner);

        shellBorder = new Border
        {
            Background = (Brush)FindResource("GlassCanvasBg"),
            BorderBrush = (Brush)FindResource("GlassRim"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            ClipToBounds = true,
            Child = overlayGrid,
        };
        Content = shellBorder;

        StateChanged += (_, _) => UpdateMaximizeChrome();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        };

        void OnStoreOrNotesChanged() => Dispatcher.BeginInvoke(RefreshFromStore);
        model.Store.Changed += OnStoreOrNotesChanged;
        model.NotesChanged += OnStoreOrNotesChanged;
        Closed += (_, _) =>
        {
            model.Store.Changed -= OnStoreOrNotesChanged;
            model.NotesChanged -= OnStoreOrNotesChanged;
            scrollAnimTimer?.Stop();
            toastTimer.Stop();
        };

        RefreshFromStore();
    }

    public void SelectVersions(string? leftId, string? rightId)
    {
        if (!string.IsNullOrEmpty(leftId)) leftVersionId = leftId;
        if (!string.IsNullOrEmpty(rightId)) rightVersionId = rightId;
        RefreshFromStore();
    }

    public void RefreshFromStore()
    {
        var session = model.Store.Get(SessionId);
        if (session == null) { Close(); return; }
        titleMeetingText.Text = session.DisplayTitle;
        versionState = model.Store.GetNotesVersions(SessionId, model.MyTemplates);
        if (versionState.Versions.Count < 2)
        {
            Close();
            return;
        }

        // Normalize selected version IDs cleanly.
        if (versionState.Find(leftVersionId) == null)
            leftVersionId = versionState.ActiveVersionId ?? versionState.Versions[0].Id;
        if (versionState.Find(rightVersionId) == null || rightVersionId == leftVersionId)
            rightVersionId = versionState.Versions.LastOrDefault(v => v.Id != leftVersionId)?.Id
                             ?? versionState.Versions[0].Id;

        RenderComparison(animate: false);
    }

    private (Border Card, ComboBox Picker, ContentControl ActionHost, TextBlock Meta, Border Stale, WrapPanel Metrics) BuildColumnHead(bool isLeft)
    {
        var stack = new StackPanel();
        var row1 = new DockPanel { LastChildFill = true };
        var actionHost = new ContentControl
        {
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(actionHost, Dock.Right);
        row1.Children.Add(actionHost);

        var picker = new ComboBox
        {
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            MaxDropDownHeight = 360,
            VerticalAlignment = VerticalAlignment.Center,
            FocusVisualStyle = null,
        };
        picker.SelectionChanged += (_, _) =>
        {
            if (fillingPickers || picker.SelectedItem is not ComboBoxItem { Tag: string vid }) return;
            if (isLeft)
            {
                if (vid == rightVersionId && versionState.Versions.Count >= 2) rightVersionId = leftVersionId;
                leftVersionId = vid;
            }
            else
            {
                if (vid == leftVersionId && versionState.Versions.Count >= 2) leftVersionId = rightVersionId;
                rightVersionId = vid;
            }
            RenderComparison(animate: true);
        };
        row1.Children.Add(picker);
        stack.Children.Add(row1);

        var metaRow = new WrapPanel { Margin = new Thickness(0, 7, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var meta = new TextBlock
        {
            FontSize = 11.5,
            Foreground = Theme.Grey,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var stale = new Border();
        stale.Margin = new Thickness(7, 0, 0, 0);
        stale.Visibility = Visibility.Collapsed;
        metaRow.Children.Add(meta);
        metaRow.Children.Add(stale);
        stack.Children.Add(metaRow);

        var metrics = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
        stack.Children.Add(metrics);

        var card = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE2, 0xFF, 0xFF, 0xFF)),
            BorderBrush = (Brush)FindResource("GlassRim"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 11, 14, 11),
            Child = stack,
            Effect = new DropShadowEffect
            {
                BlurRadius = 14,
                ShadowDepth = 2.5,
                Direction = 270,
                Opacity = 0.05,
                Color = Color.FromRgb(0x0E, 0x1D, 0x3B),
            },
        };
        return (card, picker, actionHost, meta, stale, metrics);
    }

    private void RenderComparison(bool animate)
    {
        var snap = model.Store.Snapshot(SessionId);
        if (snap == null) return;
        var left = versionState.Find(leftVersionId) ?? versionState.Versions[0];
        var right = versionState.Find(rightVersionId) ?? versionState.Versions[^1];
        var activeId = versionState.ActiveVersionId;
        var busy = model.NotesRunFor(SessionId) != null || model.Notes.GeneratingId == SessionId;
        var source = new NoteSourceCheck(snap);

        // Pickers
        fillingPickers = true;
        PopulatePicker(leftPicker, left.Id, activeId);
        PopulatePicker(rightPicker, right.Id, activeId);
        fillingPickers = false;

        // Headers & metrics
        var leftWords = left.ApproxWordCount();
        var rightWords = right.ApproxWordCount();
        ApplyColumnHead(leftHeadCard, leftActionHost, leftMetaText, leftStaleTag, leftMetricsPanel,
            left, right, leftWords, rightWords, left.Id == activeId, isLeft: true, busy, source);
        ApplyColumnHead(rightHeadCard, rightActionHost, rightMetaText, rightStaleTag, rightMetricsPanel,
            right, left, rightWords, leftWords, right.Id == activeId, isLeft: false, busy, source);

        // Render each side cleanly in its own template order without injecting fake empty placeholder cards.
        var names = SpeakerLabels.Names(snap);
        leftAnchors.Clear();
        rightAnchors.Clear();
        leftNotesHost.Content = NotesRenderer.Build(
            left.Notes, snap.StartedAt, fontSize: 13.5, cards: true, names: names,
            localizeHeadings: IsBuiltInTemplate(left.TemplateId),
            onSectionBuilt: (key, el) => leftAnchors[key] = el);
        rightNotesHost.Content = NotesRenderer.Build(
            right.Notes, snap.StartedAt, fontSize: 13.5, cards: true, names: names,
            localizeHeadings: IsBuiltInTemplate(right.TemplateId),
            onSectionBuilt: (key, el) => rightAnchors[key] = el);

        // Anchor bar lists only sections shared by both versions (full titles, no mid-word truncation).
        var (sharedAnchors, leftOnly, rightOnly) = CollectSharedAnchors(left.Notes, right.Notes);
        RebuildAnchorStrip(sharedAnchors, leftOnly, rightOnly, left.ShortTemplateName(), right.ShortTemplateName());
        if (animate)
        {
            Motion.FadeIn(leftNotesHost, 150);
            Motion.FadeIn(rightNotesHost, 150);
        }
    }

    private void PopulatePicker(ComboBox picker, string selectedId, string? activeId)
    {
        picker.Items.Clear();
        foreach (var v in versionState.Versions)
        {
            var suffix = v.Id == activeId ? "（当前采用）" : "";
            var item = new ComboBoxItem
            {
                Content = $"{v.DisplayTitle(shortName: true)} · {v.ShortEngineLabel()}{suffix}",
                Tag = v.Id,
                ToolTip = BuildVersionTooltip(v, v.Id == activeId),
            };
            picker.Items.Add(item);
            if (v.Id == selectedId) picker.SelectedItem = item;
        }
    }

    private void ApplyColumnHead(
        Border card, ContentControl actionHost, TextBlock metaText, Border staleTag, WrapPanel metricsPanel,
        NoteVersion self, NoteVersion other, int selfWords, int otherWords,
        bool isActive, bool isLeft, bool busy, NoteSourceCheck source)
    {
        if (isActive)
        {
            card.Background = CreateActiveHeadBrush();
            card.BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0x28, 0xCD, 0x41));
            actionHost.Content = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0x22, 0x28, 0xCD, 0x41)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x4E, 0x28, 0xCD, 0x41)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(11, 5, 11, 5),
                Child = new TextBlock
                {
                    Text = "✓ 当前采用",
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x17, 0x7A, 0x28)),
                },
            };
        }
        else
        {
            card.Background = new SolidColorBrush(Color.FromArgb(0xE2, 0xFF, 0xFF, 0xFF));
            card.BorderBrush = (Brush)FindResource("GlassRim");
            var adoptBtn = new Button
            {
                Content = isLeft ? "采用左版" : "采用右版",
                Style = (Style)FindResource("PrimaryBtn"),
                FontSize = 12,
                Padding = new Thickness(13, 5.5, 13, 5.5),
                IsEnabled = !busy,
                ToolTip = busy ? "正在生成新纪要，请稍后再切换采用版" : "将此版本设为当前采用版（不会删除其他版本）",
            };
            adoptBtn.Click += (_, _) => Adopt(self);
            actionHost.Content = adoptBtn;
        }

        var parts = new List<string>
        {
            string.IsNullOrWhiteSpace(self.TemplateName) ? "会议纪要" : self.TemplateName,
            string.IsNullOrWhiteSpace(self.EngineLabel) ? self.ShortEngineLabel() : self.EngineLabel,
            self.CreatedAt.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture),
        };
        var dur = self.FormatDuration();
        if (dur.Length > 0) parts.Add(self.SourceKind == NoteVersionSource.Workshop ? dur : $"耗时 {dur}");
        metaText.Text = string.Join(" · ", parts);
        var status = self.GetSourceStatus(source);
        staleTag.Child = status == NoteSourceStatus.Current ? null : BuildSourceBadge(status);
        staleTag.Visibility = staleTag.Child == null ? Visibility.Collapsed : Visibility.Visible;

        metricsPanel.Children.Clear();
        metricsPanel.Children.Add(BuildMetricPill($"议题 {self.Notes.Topics.Count}", self.Notes.Topics.Count > other.Notes.Topics.Count));
        var selfConcl = CountPart(self.Notes, "conclusions", self.Notes.Conclusions.Count);
        var otherConcl = CountPart(other.Notes, "conclusions", other.Notes.Conclusions.Count);
        metricsPanel.Children.Add(BuildMetricPill($"结论 {selfConcl}", selfConcl > otherConcl));
        var selfTodo = CountPart(self.Notes, "todos", self.Notes.Todos.Count);
        var otherTodo = CountPart(other.Notes, "todos", other.Notes.Todos.Count);
        metricsPanel.Children.Add(BuildMetricPill($"待办 {selfTodo}", selfTodo > otherTodo));
        metricsPanel.Children.Add(BuildMetricPill($"术语 {self.Notes.Terms.Count}", self.Notes.Terms.Count > other.Notes.Terms.Count));
        metricsPanel.Children.Add(BuildMetricPill($"约 {selfWords:N0} 字", selfWords > otherWords));
    }

    private void Adopt(NoteVersion target)
    {
        var ok = model.Store.TryAdoptNotesVersion(
            SessionId,
            target.Id,
            syncTemplate: true,
            knownTemplates: model.Templates,
            defaultTemplateId: model.Settings.DefaultTemplateId);
        if (!ok)
        {
            ShowInlineToast("切换采用版失败，请检查磁盘写入权限");
            return;
        }
        if (model.Notes.ShownId == SessionId) model.Notes.Show(SessionId);
        onAdopted?.Invoke(target.Id);
        ShowInlineToast($"已将 {target.DisplayTitle(shortName: true)} 设为当前采用版");
        RefreshFromStore();
    }

    private void RebuildAnchorStrip(
        List<(string Key, string Label, string? Tooltip)> sharedAnchors,
        List<string> leftOnly,
        List<string> rightOnly,
        string leftTemplateName,
        string rightTemplateName)
    {
        anchorButtonsPanel.Children.Clear();
        anchorButtons.Clear();
        anchorButtonsPanel.Children.Add(new TextBlock
        {
            Text = "共有模块对齐：",
            FontSize = 11.5,
            Foreground = Theme.Grey2,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
        });

        if (!sharedAnchors.Any(s => s.Key == activeAnchorKey))
            activeAnchorKey = sharedAnchors.FirstOrDefault().Key ?? "overview";

        foreach (var (key, label, tip) in sharedAnchors)
        {
            var k = key;
            var btn = new Button
            {
                Content = label,
                Style = (Style)FindResource("GlassChipBtn"),
                FontSize = 11.8,
                Padding = new Thickness(11, 3.5, 11, 3.5),
                Margin = new Thickness(0, 0, 6, 0),
                Background = new SolidColorBrush(Color.FromArgb(0xDC, 0xFF, 0xFF, 0xFF)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x1A, 0x16, 0x28, 0x4C)),
                Tag = k == activeAnchorKey ? "anchor-active" : null,
                ToolTip = tip,
            };
            btn.Click += (_, _) => JumpBothToSection(k);
            anchorButtonsPanel.Children.Add(btn);
            anchorButtons.Add((k, btn));
        }

        if (leftOnly.Count > 0 || rightOnly.Count > 0)
        {
            var tipLines = new List<string>();
            if (leftOnly.Count > 0)
                tipLines.Add($"左版（{leftTemplateName}）独有：{string.Join("、", leftOnly)}");
            if (rightOnly.Count > 0)
                tipLines.Add($"右版（{rightTemplateName}）独有：{string.Join("、", rightOnly)}");
            anchorButtonsPanel.Children.Add(new TextBlock
            {
                Text = "· 其余栏目按各自模板顺序展示",
                FontSize = 11.2,
                Foreground = Theme.Grey2,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0),
                ToolTip = string.Join("\n", tipLines),
            });
        }
    }

    private void JumpBothToSection(string key)
    {
        activeAnchorKey = key;
        foreach (var (k, btn) in anchorButtons)
            btn.Tag = k == key ? "anchor-active" : null;

        var leftTarget = MeasureTargetOffset(leftScroll, leftAnchors.GetValueOrDefault(key));
        var rightTarget = MeasureTargetOffset(rightScroll, rightAnchors.GetValueOrDefault(key));

        AnimateScrollBoth(leftTarget, rightTarget);
        if (leftAnchors.GetValueOrDefault(key) is Border lb) FlashCard(lb);
        if (rightAnchors.GetValueOrDefault(key) is Border rb) FlashCard(rb);
    }

    private static double? MeasureTargetOffset(ScrollViewer scroll, FrameworkElement? target)
    {
        if (target == null || !target.IsLoaded || scroll.Content is not Visual root) return null;
        try
        {
            var pt = target.TransformToAncestor(root).Transform(new Point(0, 0));
            return Math.Clamp(pt.Y, 0, scroll.ScrollableHeight);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private void AnimateScrollBoth(double? leftTarget, double? rightTarget)
    {
        scrollAnimTimer?.Stop();
        if (!Motion.Enabled)
        {
            suppressSync = true;
            if (leftTarget is { } lt) leftScroll.ScrollToVerticalOffset(lt);
            if (rightTarget is { } rt) rightScroll.ScrollToVerticalOffset(rt);
            suppressSync = false;
            return;
        }

        var l0 = leftScroll.VerticalOffset;
        var r0 = rightScroll.VerticalOffset;
        var l1 = leftTarget ?? l0;
        var r1 = rightTarget ?? r0;
        var start = Environment.TickCount64;
        const double durationMs = 230.0;

        suppressSync = true;
        scrollAnimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        scrollAnimTimer.Tick += (_, _) =>
        {
            var p = Math.Clamp((Environment.TickCount64 - start) / durationMs, 0, 1);
            var eased = 1 - Math.Pow(1 - p, 3);
            if (leftTarget.HasValue) leftScroll.ScrollToVerticalOffset(l0 + (l1 - l0) * eased);
            if (rightTarget.HasValue) rightScroll.ScrollToVerticalOffset(r0 + (r1 - r0) * eased);
            if (p >= 1)
            {
                scrollAnimTimer?.Stop();
                Dispatcher.BeginInvoke(() => suppressSync = false, DispatcherPriority.Background);
            }
        };
        scrollAnimTimer.Start();
    }

    private sealed class FlashState(Brush? brush, Thickness thickness, DispatcherTimer timer)
    {
        public Brush? Brush { get; } = brush;
        public Thickness Thickness { get; } = thickness;
        public DispatcherTimer Timer { get; } = timer;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Border, FlashState> ActiveFlashes = new();

    private static void FlashCard(Border card)
    {
        if (!Motion.Enabled) return;
        Brush? originalBrush;
        Thickness originalThickness;
        if (ActiveFlashes.TryGetValue(card, out var prev))
        {
            prev.Timer.Stop();
            originalBrush = prev.Brush;
            originalThickness = prev.Thickness;
            ActiveFlashes.Remove(card);
        }
        else
        {
            originalBrush = card.BorderBrush;
            originalThickness = card.BorderThickness;
        }
        card.BorderBrush = new SolidColorBrush(Color.FromArgb(0xB8, 0x00, 0x7A, 0xFF));
        card.BorderThickness = new Thickness(1.5);
        var restore = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(620) };
        ActiveFlashes.Add(card, new FlashState(originalBrush, originalThickness, restore));
        restore.Tick += (_, _) =>
        {
            restore.Stop();
            card.BorderBrush = originalBrush;
            card.BorderThickness = originalThickness;
            ActiveFlashes.Remove(card);
        };
        restore.Start();
    }

    private void SyncScrollPair(ScrollViewer source, ScrollViewer target, ScrollChangedEventArgs e)
    {
        if (suppressSync || syncScrollCheck.IsChecked != true || Math.Abs(e.VerticalChange) < 0.1) return;
        if (source.ScrollableHeight <= 0 || target.ScrollableHeight <= 0) return;
        suppressSync = true;
        var ratio = source.VerticalOffset / source.ScrollableHeight;
        target.ScrollToVerticalOffset(ratio * target.ScrollableHeight);
        Dispatcher.BeginInvoke(() => suppressSync = false, DispatcherPriority.Send);
    }

    private void ShowInlineToast(string message)
    {
        toastText.Text = message;
        toastBanner.Visibility = Visibility.Visible;
        Motion.PopIn(toastBanner, offsetY: 8, fromScale: 0.96, ms: 180);
        toastTimer.Stop();
        toastTimer.Start();
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void UpdateMaximizeChrome()
    {
        var max = WindowState == WindowState.Maximized;
        shellBorder.Margin = max ? new Thickness(7) : new Thickness(0);
        shellBorder.CornerRadius = max ? new CornerRadius(0) : new CornerRadius(16);
        maxBtn.Content = max ? "❐" : "▢";
    }

    private static (List<(string Key, string Label, string? Tooltip)> Shared, List<string> LeftOnly, List<string> RightOnly)
        CollectSharedAnchors(MeetingNotes left, MeetingNotes right)
    {
        var shared = new List<(string Key, string Label, string? Tooltip)>();
        var leftOnly = new List<string>();
        var rightOnly = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddShared(string key, string label, string? tip = null)
        {
            if (seen.Add(key)) shared.Add((key, label, tip));
        }

        AddShared("overview", "概要");
        if (left.Topics.Count > 0 && right.Topics.Count > 0) AddShared("topics", "议题");
        else if (left.Topics.Count > 0) leftOnly.Add("议题");
        else if (right.Topics.Count > 0) rightOnly.Add("议题");

        static string PartKey(NoteSection p) => "part:" + (string.IsNullOrWhiteSpace(p.Key) ? p.Title : p.Key);

        var leftParts = left.Parts().Where(p => p.Items.Count > 0).ToList();
        var rightParts = right.Parts().Where(p => p.Items.Count > 0).ToList();
        var rightByKey = new Dictionary<string, NoteSection>(StringComparer.Ordinal);
        foreach (var rp in rightParts) rightByKey.TryAdd(PartKey(rp), rp);
        var matchedRightKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var lp in leftParts)
        {
            var key = PartKey(lp);
            if (rightByKey.TryGetValue(key, out var rp))
            {
                matchedRightKeys.Add(key);
                var label = lp.Key switch
                {
                    "conclusions" => "结论",
                    "todos" => "待办",
                    _ => lp.Title.Trim(),
                };
                var tip = !string.Equals(lp.Title, rp.Title, StringComparison.Ordinal)
                    ? $"左版：{lp.Title} · 右版：{rp.Title}"
                    : (label != lp.Title ? lp.Title : null);
                AddShared(key, label, tip);
            }
            else
            {
                leftOnly.Add(lp.Title.Trim());
            }
        }
        foreach (var rp in rightParts)
        {
            var key = PartKey(rp);
            if (!matchedRightKeys.Contains(key))
                rightOnly.Add(rp.Title.Trim());
        }

        if (left.Terms.Count > 0 && right.Terms.Count > 0) AddShared("terms", "人名与术语");
        else if (left.Terms.Count > 0) leftOnly.Add("人名与术语");
        else if (right.Terms.Count > 0) rightOnly.Add("人名与术语");

        return (shared, leftOnly, rightOnly);
    }

    private static int CountPart(MeetingNotes notes, string key, int fallback)
    {
        var matched = notes.Parts().FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
        return matched != null ? matched.Items.Count : fallback;
    }

    private bool IsBuiltInTemplate(string? templateId) =>
        string.IsNullOrWhiteSpace(templateId) || NoteTemplates.BuiltIn.Any(t => t.Id == templateId);

    private static Border BuildMetricPill(string text, bool highlight) => new()
    {
        Background = highlight
            ? Theme.PrimarySoft
            : new SolidColorBrush(Color.FromArgb(0x0E, 0x16, 0x28, 0x4C)),
        BorderBrush = highlight
            ? new SolidColorBrush(Color.FromArgb(0x28, 0x00, 0x7A, 0xFF))
            : Brushes.Transparent,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(999),
        Padding = new Thickness(8, 2, 8, 2),
        Margin = new Thickness(0, 0, 6, 3),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = highlight ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = highlight ? Theme.Primary : Theme.Grey,
        },
    };

    internal static Border BuildSourceBadge(NoteSourceStatus status) => UiText.Bind(new Border()
    {
        Background = new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0x95, 0x00)),
        BorderBrush = new SolidColorBrush(Color.FromArgb(0x4C, 0xFF, 0x95, 0x00)),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(999),
        Padding = new Thickness(7, 1, 7, 1),
        Child = UiText.Bind(new TextBlock
        {
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xA8, 0x5B, 0x00)),
        }, ("Text", () => L.T(status == NoteSourceStatus.Unknown ? "来源未核实" : "原文或手记已变更"))),
    }, ("ToolTip", () => L.T(status == NoteSourceStatus.Unknown
        ? "此版本缺少生成时的来源记录，无法核实手记编号。"
        : "生成此版本后，逐字稿或手记有变更。可重新生成纪要。")));

    internal static string BuildVersionTooltip(NoteVersion v, bool isActive)
    {
        var dur = v.FormatDuration();
        var durText = dur.Length == 0 ? "" : v.SourceKind == NoteVersionSource.Workshop ? $"（{dur}）" : $"（耗时 {dur}）";
        var engine = string.IsNullOrWhiteSpace(v.EngineLabel) ? v.ShortEngineLabel() : v.EngineLabel;
        var concl = CountPart(v.Notes, "conclusions", v.Notes.Conclusions.Count);
        var todo = CountPart(v.Notes, "todos", v.Notes.Todos.Count);
        var memoPart = v.UserNoteCount is > 0 ? $" · 融合 {v.UserNoteCount} 条手记" : "";
        return $"{v.DisplayTitle(shortName: false)}\n来源：{engine}\n时间：{v.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}{durText}\n统计：{v.Notes.Topics.Count} 议题 · {concl} 结论 · {todo} 待办 · 约 {v.ApproxWordCount():N0} 字{memoPart}"
               + (isActive ? "\n状态：当前采用版" : "");
    }

    private static Brush CreateActiveHeadBrush()
    {
        var b = new LinearGradientBrush(
            Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0xDE, 0xEC, 0xFA, 0xEE),
            new Point(0, 0),
            new Point(1, 1));
        b.Freeze();
        return b;
    }
}
