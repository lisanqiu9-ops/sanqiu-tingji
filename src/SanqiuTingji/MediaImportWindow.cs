using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using SanqiuTingji.Localization;
using SanqiuTingji.Speech;

namespace SanqiuTingji.App;

/// Lightweight non-blocking intake dialog: pick or drop one/more local media files,
/// or paste a video link, optionally toggle speaker diarization, then hand off to
/// the background MediaImportQueue and close immediately so the main window stays free.
public sealed class MediaImportWindow : Window
{
    private readonly AppModel model;
    private readonly TextBox link = new();
    private readonly CheckBox speakersCheck = new();
    private readonly CheckBox autoNotesCheck = new();
    private readonly ComboBox groupBox = new();
    private readonly ComboBox templateBox = new();
    private readonly ComboBox cookieModeBox = new();
    private readonly ComboBox cookieBrowserBox = new();
    private readonly TextBox cookieFileBox = new() { IsReadOnly = true, FontSize = 12.5 };
    private string cookieFilePath = "";
    private readonly StackPanel cookieBody = new() { Visibility = Visibility.Collapsed };
    private readonly StackPanel cookieFilePanel = new() { Visibility = Visibility.Collapsed };
    private readonly StackPanel cookieBrowserPanel = new() { Visibility = Visibility.Collapsed };
    private readonly TextBlock cookieNoneNote = new();
    private readonly TextBlock cookieBrowserNote = new();
    private readonly Border cookieStatusBadge = new();
    private readonly TextBlock cookieStatusText = new();
    private readonly TextBlock cookieChevron = new();
    private bool fillingCookieUi;
    private bool cookieExpanded;
    private readonly TextBlock hintNote = new()
    {
        TextWrapping = TextWrapping.Wrap,
        Foreground = Theme.Warn,
        FontSize = 12,
        Margin = new(2, 10, 0, 0),
        Visibility = Visibility.Collapsed,
    };
    private readonly Button fileBtn = new() { Padding = new(22, 8, 22, 8), HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Button downloadBtn = new() { Padding = new(16, 7, 16, 7), Margin = new(8, 0, 0, 0), IsEnabled = false };
    private readonly Button closeBtn = new() { Padding = new(18, 6, 18, 6), HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 14, 0, 0) };
    private readonly Border drop = new();
    private readonly System.Windows.Shapes.Rectangle outline = new()
    {
        Stroke = Theme.Line,
        StrokeThickness = 1.5,
        StrokeDashArray = [4, 3],
        RadiusX = 12,
        RadiusY = 12,
        IsHitTestVisible = false,
    };

    public MediaImportWindow(AppModel model)
    {
        this.model = model;
        Width = 540;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = (Brush)FindResource("Ground");
        Foreground = Theme.Ink;
        Icon = Icons.Mark(64, false);
        AllowDrop = true;
        Native.ApplyLiquidGlass(this, dark: false);
        UiText.Set(this, "Title", () => $"{Brand.Name} · 导入音视频");

        var panel = new StackPanel { Margin = new(24, 22, 24, 20) };
        var heading = new TextBlock { FontSize = 20, FontWeight = FontWeights.SemiBold };
        UiText.Set(heading, "Text", () => L.T("导入音视频"));
        panel.Children.Add(heading);
        var sub = new TextBlock { Style = (Style)FindResource("Helper"), TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 16) };
        sub.Text = "投放后自动转入后台识别，不挡主窗口，支持一次选择或拖入多个文件";
        panel.Children.Add(sub);

        // Whole-window drop target visually anchored on the dashed card.
        var inside = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        inside.Children.Add(new TextBlock
        {
            Text = "\uE8B5",
            FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 28,
            Foreground = Theme.Primary,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new(0, 0, 0, 12),
        });
        fileBtn.Style = (Style)FindResource("PrimaryBtn");
        fileBtn.Content = "选择本地文件（可多选）";
        inside.Children.Add(fileBtn);
        var dropHint = new TextBlock
        {
            FontSize = 12,
            Foreground = Theme.Grey2,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            Margin = new(0, 10, 0, 0),
            Text = "直接拖入此窗口任意位置即可 · 支持 WAV、MP3、M4A、MP4、FLAC 等",
        };
        inside.Children.Add(dropHint);
        drop.Child = inside;
        drop.Background = System.Windows.Media.Brushes.White;
        drop.CornerRadius = new CornerRadius(12);
        drop.Padding = new Thickness(20, 24, 20, 22);

        var target = new Grid();
        target.Children.Add(drop);
        target.Children.Add(outline);
        panel.Children.Add(target);

        // Speed/accuracy option: speaker diarization toggle.
        speakersCheck.IsChecked = model.Settings.SpeakerVoices;
        speakersCheck.Margin = new Thickness(2, 14, 0, 0);
        speakersCheck.Content = "同时区分发言人（单人录音或赶时间可取消，识别提速约 2～3 倍）";
        speakersCheck.FontSize = 12.5;
        speakersCheck.Foreground = Theme.Ink;
        panel.Children.Add(speakersCheck);

        var hasAi = model.ActiveCliReady || model.ActiveCloudReady;
        autoNotesCheck.IsChecked = false;
        autoNotesCheck.IsEnabled = hasAi;
        autoNotesCheck.Margin = new Thickness(2, 8, 0, 0);
        autoNotesCheck.Content = hasAi
            ? "转写完成后自动按下方模板生成纪要"
            : "转写完成后自动生成纪要（需先在设置中配置 AI 引擎）";
        autoNotesCheck.FontSize = 12;
        autoNotesCheck.Foreground = hasAi ? Theme.Ink : Theme.Grey2;
        panel.Children.Add(autoNotesCheck);

        var selectors = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        selectors.ColumnDefinitions.Add(new ColumnDefinition());
        selectors.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        selectors.ColumnDefinitions.Add(new ColumnDefinition());

        groupBox.Items.Add(new ComboBoxItem { Content = L.T("未分组"), Tag = "" });
        foreach (var g in model.Store.Groups) groupBox.Items.Add(new ComboBoxItem { Content = g.Name, Tag = g.Id });
        groupBox.SelectedIndex = 0;
        var gStack = new StackPanel();
        gStack.Children.Add(new TextBlock { Text = "导入到分组", FontSize = 11.5, Foreground = Theme.Grey, Margin = new Thickness(2, 0, 0, 4) });
        gStack.Children.Add(groupBox);
        Grid.SetColumn(gStack, 0);
        selectors.Children.Add(gStack);

        ComboBoxItem? defTpl = null;
        foreach (var t in model.Templates)
        {
            var lbl = t.Id == model.Settings.DefaultTemplateId
                ? L.F("{0}（默认）", t.BuiltIn ? L.T(t.Name) : t.Name)
                : t.BuiltIn ? L.T(t.Name) : t.Name;
            var item = new ComboBoxItem { Content = lbl, Tag = t.Id };
            templateBox.Items.Add(item);
            if (t.Id == model.Settings.DefaultTemplateId) defTpl = item;
        }
        templateBox.SelectedItem = defTpl ?? (templateBox.Items.Count > 0 ? templateBox.Items[0] : null);
        var tStack = new StackPanel();
        tStack.Children.Add(new TextBlock { Text = "默认纪要模板", FontSize = 11.5, Foreground = Theme.Grey, Margin = new Thickness(2, 0, 0, 4) });
        tStack.Children.Add(templateBox);
        Grid.SetColumn(tStack, 2);
        selectors.Children.Add(tStack);
        panel.Children.Add(selectors);

        // Or paste a video link.
        var or = new Grid { Margin = new(0, 16, 0, 10) };
        or.ColumnDefinitions.Add(new ColumnDefinition());
        or.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        or.ColumnDefinitions.Add(new ColumnDefinition());
        var orText = new TextBlock { FontSize = 12, Foreground = Theme.Grey2, Margin = new(10, 0, 10, 0), Text = "或粘贴视频链接" };
        Grid.SetColumn(orText, 1);
        foreach (var col in new[] { 0, 2 })
        {
            var line = new Border { Height = 1, Background = Theme.Line, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(line, col);
            or.Children.Add(line);
        }
        or.Children.Add(orText);
        panel.Children.Add(or);

        var linkRow = new DockPanel();
        downloadBtn.Style = (Style)FindResource("Btn");
        downloadBtn.Content = "加入后台识别";
        DockPanel.SetDock(downloadBtn, Dock.Right);
        linkRow.Children.Add(downloadBtn);
        link.Style = (Style)FindResource("Field");
        link.Tag = "支持 B 站 / YouTube / 抖音链接或带标题的分享文案";
        link.TextChanged += (_, _) =>
        {
            downloadBtn.IsEnabled = link.Text.Trim().Length > 0;
            if (hintNote.Visibility == Visibility.Visible) hintNote.Visibility = Visibility.Collapsed;
        };
        link.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && downloadBtn.IsEnabled) SubmitLink();
        };
        linkRow.Children.Add(link);
        panel.Children.Add(linkRow);

        panel.Children.Add(BuildCookieSection());

        panel.Children.Add(hintNote);

        closeBtn.Style = (Style)FindResource("Btn");
        closeBtn.Content = "关闭";
        closeBtn.Click += (_, _) => Close();
        panel.Children.Add(closeBtn);

        Content = new Border
        {
            Background = (System.Windows.Media.Brush)FindResource("SecondaryGlassBg"),
            Child = panel,
        };

        // Window-level preview drag events so dragging anywhere on the window works reliably.
        PreviewDragEnter += (_, e) => HandleDragHover(e, true);
        PreviewDragOver += (_, e) => HandleDragHover(e, true);
        PreviewDragLeave += (_, _) => Light(false);
        PreviewDrop += (_, e) => HandleDrop(e);

        fileBtn.Click += (_, _) =>
        {
            var picker = new OpenFileDialog
            {
                Multiselect = true,
                Filter = L.T("音视频文件") + "|" + string.Join(";", MediaImportQueue.SupportedExtensions.Select(k => "*" + k)) + "|" + L.T("所有文件") + "|*.*",
            };
            if (picker.ShowDialog(this) == true && picker.FileNames.Length > 0)
                SubmitFiles(picker.FileNames);
        };
        downloadBtn.Click += (_, _) => SubmitLink();
    }

    private void Light(bool on)
    {
        drop.Background = on ? Theme.PrimarySoft : System.Windows.Media.Brushes.White;
        outline.Stroke = on ? Theme.Primary : Theme.Line;
    }

    private static List<string> ExtractDroppedFiles(DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files)
            return MediaImportQueue.FilterSupportedFiles(files);
        return [];
    }

    private void HandleDragHover(DragEventArgs e, bool on)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var valid = ExtractDroppedFiles(e);
        e.Effects = valid.Count > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        Light(on && valid.Count > 0);
        if (valid.Count == 0)
        {
            hintNote.Text = "不支持该文件格式，请拖入 WAV / MP3 / M4A / MP4 / FLAC / MKV 等音视频文件。";
            hintNote.Visibility = Visibility.Visible;
        }
        else
        {
            hintNote.Visibility = Visibility.Collapsed;
        }
    }

    private void HandleDrop(DragEventArgs e)
    {
        Light(false);
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Handled = true;
        var valid = ExtractDroppedFiles(e);
        if (valid.Count == 0)
        {
            hintNote.Text = "未识别到可导入的音视频文件（支持 WAV、MP3、M4A、MP4、FLAC、MOV、MKV 等）。";
            hintNote.Visibility = Visibility.Visible;
            return;
        }
        SubmitFiles(valid);
    }

    private Border BuildCookieSection()
    {
        var header = new Grid { Cursor = Cursors.Hand, Background = Brushes.Transparent };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new TextBlock
        {
            Text = "\uE72E",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13,
            Foreground = Theme.Primary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
        };
        Grid.SetColumn(icon, 0);
        header.Children.Add(icon);

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = "站点 Cookie",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Theme.Ink,
            VerticalAlignment = VerticalAlignment.Center,
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = "YouTube / 抖音等需验证链接",
            FontSize = 11.5,
            Foreground = Theme.Grey2,
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        Grid.SetColumn(titleStack, 1);
        header.Children.Add(titleStack);

        cookieStatusText.FontSize = 11;
        cookieStatusText.FontWeight = FontWeights.Medium;
        cookieStatusBadge.CornerRadius = new CornerRadius(9);
        cookieStatusBadge.Padding = new Thickness(8, 2, 8, 2);
        cookieStatusBadge.VerticalAlignment = VerticalAlignment.Center;
        cookieStatusBadge.Child = cookieStatusText;
        Grid.SetColumn(cookieStatusBadge, 2);
        header.Children.Add(cookieStatusBadge);

        cookieChevron.Text = "\uE70D";
        cookieChevron.FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        cookieChevron.FontSize = 10;
        cookieChevron.Foreground = Theme.Grey;
        cookieChevron.VerticalAlignment = VerticalAlignment.Center;
        cookieChevron.Margin = new Thickness(8, 1, 0, 0);
        Grid.SetColumn(cookieChevron, 3);
        header.Children.Add(cookieChevron);

        header.MouseLeftButtonUp += (_, _) => SetCookieExpanded(!cookieExpanded);

        // Collapsible body
        cookieBody.Children.Add(new Border
        {
            Height = 1,
            Background = Theme.Line,
            Margin = new Thickness(0, 9, 0, 10),
        });

        cookieModeBox.Items.Add(new ComboBoxItem { Content = "不使用（默认，B 站公开视频直连）", Tag = VideoCookieSource.None });
        cookieModeBox.Items.Add(new ComboBoxItem { Content = "cookies.txt 文件（推荐，支持 YouTube / 抖音 / B 站大会员）", Tag = VideoCookieSource.File });
        cookieModeBox.Items.Add(new ComboBoxItem { Content = "从本机浏览器读取（推荐 Firefox）", Tag = VideoCookieSource.Browser });
        cookieModeBox.SelectionChanged += (_, _) =>
        {
            if (fillingCookieUi) return;
            SaveCookieSettings();
            RefreshCookieUi();
            if (hintNote.Visibility == Visibility.Visible) hintNote.Visibility = Visibility.Collapsed;
        };
        cookieBody.Children.Add(cookieModeBox);

        cookieNoneNote.FontSize = 11.5;
        cookieNoneNote.Foreground = Theme.Grey;
        cookieNoneNote.TextWrapping = TextWrapping.Wrap;
        cookieNoneNote.Margin = new Thickness(2, 7, 2, 0);
        cookieNoneNote.Text = "B 站公开视频无需 Cookie；若导入 YouTube（代理验证）或抖音链接受限，可切换为「cookies.txt 文件」。";
        cookieBody.Children.Add(cookieNoneNote);

        // cookies.txt file picker row
        var fileRow = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var clearCookieBtn = new Button
        {
            Style = (Style)FindResource("GhostBtn"),
            Content = "清除",
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(4, 0, 0, 0),
        };
        clearCookieBtn.Click += (_, _) =>
        {
            cookieFilePath = "";
            SaveCookieSettings();
            RefreshCookieUi();
        };
        DockPanel.SetDock(clearCookieBtn, Dock.Right);
        fileRow.Children.Add(clearCookieBtn);

        var browseCookieBtn = new Button
        {
            Style = (Style)FindResource("Btn"),
            Content = "选择文件…",
            FontSize = 12.5,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(6, 0, 0, 0),
        };
        browseCookieBtn.Click += (_, _) =>
        {
            var picker = new OpenFileDialog
            {
                Title = "选择 Netscape 格式的 cookies.txt",
                Filter = "Cookie 文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
                CheckFileExists = true,
            };
            if (!string.IsNullOrWhiteSpace(cookieFilePath))
            {
                var dir = Path.GetDirectoryName(cookieFilePath);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                    picker.InitialDirectory = dir;
            }
            if (picker.ShowDialog(this) == true)
            {
                cookieFilePath = picker.FileName;
                SaveCookieSettings();
                RefreshCookieUi();
                if (hintNote.Visibility == Visibility.Visible) hintNote.Visibility = Visibility.Collapsed;
            }
        };
        DockPanel.SetDock(browseCookieBtn, Dock.Right);
        fileRow.Children.Add(browseCookieBtn);

        cookieFileBox.Style = (Style)FindResource("Field");
        cookieFileBox.Tag = "请选择 Netscape 格式的 cookies.txt 文件";
        fileRow.Children.Add(cookieFileBox);
        cookieFilePanel.Children.Add(fileRow);

        cookieFilePanel.Children.Add(new TextBlock
        {
            FontSize = 11.5,
            Foreground = Theme.Grey,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(2, 6, 2, 0),
            Text = "建议用 Edge/Chrome 扩展「Get cookies.txt LOCALLY」在已登录页面导出一次；仅本机传给 yt-dlp，不上传、不写日志，也不修改原文件。",
        });
        cookieBody.Children.Add(cookieFilePanel);

        // Browser selector row
        cookieBrowserBox.Margin = new Thickness(0, 8, 0, 0);
        cookieBrowserBox.Items.Add(new ComboBoxItem { Content = "Firefox（Windows 推荐，无加密锁库问题）", Tag = "firefox" });
        cookieBrowserBox.Items.Add(new ComboBoxItem { Content = "Microsoft Edge（可能受 Win11 加密/锁库限制）", Tag = "edge" });
        cookieBrowserBox.Items.Add(new ComboBoxItem { Content = "Google Chrome（可能受 Win11 加密/锁库限制）", Tag = "chrome" });
        cookieBrowserBox.Items.Add(new ComboBoxItem { Content = "Brave（可能受 Win11 加密/锁库限制）", Tag = "brave" });
        cookieBrowserBox.SelectionChanged += (_, _) =>
        {
            if (fillingCookieUi) return;
            SaveCookieSettings();
            RefreshCookieUi();
        };
        cookieBrowserPanel.Children.Add(cookieBrowserBox);

        cookieBrowserNote.FontSize = 11.5;
        cookieBrowserNote.TextWrapping = TextWrapping.Wrap;
        cookieBrowserNote.Margin = new Thickness(2, 6, 2, 0);
        cookieBrowserPanel.Children.Add(cookieBrowserNote);
        cookieBody.Children.Add(cookieBrowserPanel);

        // Populate initial state from saved settings
        fillingCookieUi = true;
        SelectCookieMode(model.Settings.VideoCookieMode);
        cookieFilePath = model.Settings.VideoCookieFile?.Trim() ?? "";
        SelectCookieBrowser(model.Settings.VideoCookieBrowser);
        fillingCookieUi = false;

        var missingConfiguredFile = model.Settings.VideoCookieMode == VideoCookieSource.File
            && (string.IsNullOrWhiteSpace(model.Settings.VideoCookieFile) || !File.Exists(model.Settings.VideoCookieFile));
        SetCookieExpanded(missingConfiguredFile);
        RefreshCookieUi();

        var inner = new StackPanel();
        inner.Children.Add(header);
        inner.Children.Add(cookieBody);

        return new Border
        {
            Background = Theme.GlassCard,
            BorderBrush = Theme.GlassRim,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 10, 0, 0),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 12,
                ShadowDepth = 2,
                Direction = 270,
                Opacity = 0.05,
                Color = Color.FromRgb(0x0E, 0x1D, 0x3B),
            },
            Child = inner,
        };
    }

    internal void SetCookieExpanded(bool expanded)
    {
        cookieExpanded = expanded;
        cookieBody.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        cookieChevron.Text = expanded ? "\uE70E" : "\uE70D";
    }

    private void SelectCookieMode(VideoCookieSource mode)
    {
        foreach (ComboBoxItem item in cookieModeBox.Items)
        {
            if (item.Tag is VideoCookieSource m && m == mode)
            {
                cookieModeBox.SelectedItem = item;
                return;
            }
        }
        if (cookieModeBox.Items.Count > 0) cookieModeBox.SelectedIndex = 0;
    }

    private void SelectCookieBrowser(string? browser)
    {
        var norm = VideoDownload.NormalizeBrowserName(browser) ?? "firefox";
        foreach (ComboBoxItem item in cookieBrowserBox.Items)
        {
            if (item.Tag is string tag && tag.Equals(norm, StringComparison.OrdinalIgnoreCase))
            {
                cookieBrowserBox.SelectedItem = item;
                return;
            }
        }
        if (cookieBrowserBox.Items.Count > 0) cookieBrowserBox.SelectedIndex = 0;
    }

    private VideoCookieSource SelectedCookieMode =>
        (cookieModeBox.SelectedItem as ComboBoxItem)?.Tag is VideoCookieSource m ? m : VideoCookieSource.None;

    private string SelectedCookieBrowser =>
        (cookieBrowserBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "firefox";

    private VideoDownloadOptions CurrentDownloadOptions() => new(
        CookieMode: SelectedCookieMode,
        CookieFile: string.IsNullOrWhiteSpace(cookieFilePath) ? null : cookieFilePath.Trim(),
        CookieBrowser: SelectedCookieBrowser);

    private void SaveCookieSettings()
    {
        model.Settings.VideoCookieMode = SelectedCookieMode;
        model.Settings.VideoCookieFile = string.IsNullOrWhiteSpace(cookieFilePath) ? null : cookieFilePath.Trim();
        model.Settings.VideoCookieBrowser = SelectedCookieBrowser;
        model.Settings.Save();
    }

    private static string FormatCompactPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        if (path.Length <= 34) return path;
        var file = Path.GetFileName(path);
        var dir = Path.GetFileName(Path.GetDirectoryName(path) ?? "");
        return string.IsNullOrEmpty(dir) ? $"…\\{file}" : $"…\\{dir}\\{file}";
    }

    private void RefreshCookieUi()
    {
        var mode = SelectedCookieMode;
        cookieNoneNote.Visibility = mode == VideoCookieSource.None ? Visibility.Visible : Visibility.Collapsed;
        cookieFilePanel.Visibility = mode == VideoCookieSource.File ? Visibility.Visible : Visibility.Collapsed;
        cookieBrowserPanel.Visibility = mode == VideoCookieSource.Browser ? Visibility.Visible : Visibility.Collapsed;

        var filePath = cookieFilePath.Trim();
        cookieFileBox.Text = FormatCompactPath(filePath);
        cookieFileBox.ToolTip = string.IsNullOrEmpty(filePath) ? null : filePath;

        if (mode == VideoCookieSource.None)
        {
            cookieStatusBadge.Background = new SolidColorBrush(Color.FromArgb(0x14, 0x16, 0x28, 0x4C));
            cookieStatusText.Foreground = Theme.Grey;
            cookieStatusText.Text = "未启用";
            cookieStatusBadge.ToolTip = null;
        }
        else if (mode == VideoCookieSource.File)
        {
            if (string.IsNullOrEmpty(filePath))
            {
                cookieStatusBadge.Background = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0x95, 0x00));
                cookieStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xB5, 0x67, 0x00));
                cookieStatusText.Text = "未选择文件";
                cookieStatusBadge.ToolTip = null;
            }
            else if (!File.Exists(filePath))
            {
                cookieStatusBadge.Background = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0x95, 0x00));
                cookieStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xB5, 0x67, 0x00));
                cookieStatusText.Text = "文件不存在";
                cookieStatusBadge.ToolTip = filePath;
            }
            else
            {
                var fileName = Path.GetFileName(filePath);
                if (fileName.Length > 18) fileName = fileName[..16] + "…";
                cookieStatusBadge.Background = new SolidColorBrush(Color.FromArgb(0x1E, 0x28, 0xCD, 0x41));
                cookieStatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x1B, 0x7E, 0x32));
                cookieStatusText.Text = $"● {fileName}";
                cookieStatusBadge.ToolTip = filePath;
            }
        }
        else
        {
            var browser = SelectedCookieBrowser;
            var label = browser switch
            {
                "firefox" => "Firefox",
                "edge" => "Edge",
                "chrome" => "Chrome",
                "brave" => "Brave",
                _ => browser,
            };
            cookieStatusBadge.Background = Theme.PrimarySoft;
            cookieStatusText.Foreground = Theme.Primary;
            cookieStatusText.Text = $"● {label}";
            cookieStatusBadge.ToolTip = $"将通过 yt-dlp 读取 {label} 站点 Cookie";

            if (browser == "firefox")
            {
                cookieBrowserNote.Foreground = Theme.Grey;
                cookieBrowserNote.Text = "直接读取 Firefox 的站点会话，无需手动导出文件。";
            }
            else
            {
                cookieBrowserNote.Foreground = new SolidColorBrush(Color.FromRgb(0xB5, 0x67, 0x00));
                cookieBrowserNote.Text = "提示：Windows 版 Edge/Chrome 127+ 启用了应用绑定加密且运行时锁库，直接读取可能报 DPAPI 失败；如报错请改用「cookies.txt 文件」或 Firefox。";
            }
        }
    }

    private MediaImportOptions BuildOptions()
    {
        var gid = (groupBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (string.IsNullOrWhiteSpace(gid)) gid = null;
        var tid = (templateBox.SelectedItem as ComboBoxItem)?.Tag as string ?? model.Settings.DefaultTemplateId;
        return new MediaImportOptions(
            DistinguishVoices: speakersCheck.IsChecked == true,
            GroupId: gid,
            TemplateId: tid,
            AutoGenerateNotes: autoNotesCheck.IsEnabled && autoNotesCheck.IsChecked == true,
            DownloadOptions: CurrentDownloadOptions());
    }

    private void SubmitFiles(IEnumerable<string> paths)
    {
        var added = model.Imports.EnqueueFiles(paths, BuildOptions());
        if (added == 0)
        {
            hintNote.Text = "所选文件不在支持的音视频格式范围内。";
            hintNote.Visibility = Visibility.Visible;
            return;
        }
        DialogResult = true;
        Close();
    }

    private void SubmitLink()
    {
        if (!VideoDownload.TryExtractWebUrl(link.Text, out var cleanUrl))
        {
            hintNote.Text = "未识别到有效的 http(s) 视频链接。请粘贴 B 站 / YouTube / 抖音网页链接或带标题的分享文案。";
            hintNote.Visibility = Visibility.Visible;
            link.Focus();
            link.SelectAll();
            return;
        }

        var downloadOptions = CurrentDownloadOptions();
        if (downloadOptions.CookieMode == VideoCookieSource.File
            && (string.IsNullOrWhiteSpace(downloadOptions.CookieFile) || !File.Exists(downloadOptions.CookieFile)))
        {
            SetCookieExpanded(true);
            RefreshCookieUi();
            hintNote.Text = "已启用 cookies.txt 模式但尚未选择有效文件，请先选择 cookies.txt 或切换为「不使用」。";
            hintNote.Visibility = Visibility.Visible;
            return;
        }

        if (!model.Imports.EnqueueLink(cleanUrl, BuildOptions()))
        {
            hintNote.Text = "未识别到有效的 http(s) 视频链接。请粘贴 B 站 / YouTube / 抖音网页链接或带标题的分享文案。";
            hintNote.Visibility = Visibility.Visible;
            link.Focus();
            link.SelectAll();
            return;
        }
        DialogResult = true;
        Close();
    }
}
