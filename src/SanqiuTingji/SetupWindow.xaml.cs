using Microsoft.Win32;
using SanqiuTingji.Localization;
using SanqiuTingji.Speech;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SanqiuTingji.App;

/// First run wizard: the on-device models and a quick listening test.
public partial class SetupWindow : Window
{
    private static readonly string[] StepNames = ["本机模型", "试听"];
    private readonly AppModel model;
    private readonly StackPanel[] pages;
    private CancellationTokenSource? download;
    private Task? downloadTask;
    private bool importingModels;
    private string? lastModelError;
    private string? lastModelNotice;
    private int page;

    public SetupWindow(AppModel model)
    {
        this.model = model;
        InitializeComponent();
        Native.ApplyLiquidGlass(this, dark: false);
        pages = [Page0, Page1];
        Page2.Visibility = Visibility.Collapsed;
        PropertyChangedEventManager.AddHandler(L.Instance, LanguageChanged, "Item[]");
        UiText.Set(this, "Title", () => $"{Brand.Name} · 开始使用");
        Heading.Text = Brand.Name;
        Icon = Icons.Mark(64, false);
        Logo.Source = Icons.Mark(80, true);
        model.Subtitle += OnSubtitle;
        model.Ai.Changed += () => Dispatcher.BeginInvoke(RenderKey);
        FillPresets();
        Closed += (_, _) =>
        {
            model.Subtitle -= OnSubtitle;
            download?.Cancel();
        };
        RenderModels();
        RenderKey();
        Go(0);
        if (!model.Models.Ready) _ = Download();
    }

    private void LanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        Heading.Text = Brand.Name;
        RenderSteps();
    }

    /// Developer snapshot: open on a given step.
    public void ShowStep(int step) => Go(step);

    private void Go(int to)
    {
        page = Math.Clamp(to, 0, pages.Length - 1);
        for (var i = 0; i < pages.Length; i++) pages[i].Visibility = i == page ? Visibility.Visible : Visibility.Collapsed;
        BackBtn.Visibility = page == 0 ? Visibility.Collapsed : Visibility.Visible;
        UiText.Set(NextBtn, "Content", () => page == pages.Length - 1 ? L.T("完成") : page >= 2 ? L.T("下一步（可跳过）") : L.T("下一步"));
        RenderSteps();
        RenderModels();
    }

    /// The left rail: done steps get a tick, the current one is bright.
    private void RenderSteps()
    {
        Steps.Children.Clear();
        for (var i = 0; i < StepNames.Length; i++)
        {
            var current = i == page;
            var done = i < page || (i == 0 && model.Models.Ready);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16) };
            var dot = new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Margin = new Thickness(0, 0, 10, 0),
                Background = current ? Theme.Primary : done ? Theme.OnAir : Theme.NightRaised,
                Child = new TextBlock
                {
                    Text = done && !current ? "✓" : (i + 1).ToString(), Foreground = Brushes.White, FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
            row.Children.Add(dot);
            row.Children.Add(new TextBlock
            {
                Text = L.T(StepNames[i]), FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                Foreground = current ? Brushes.White : Theme.NightMuted, FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal,
            });
            Steps.Children.Add(row);
        }
    }

    private void RenderModels()
    {
        var ready = model.Models.Ready;
        var busy = download != null || importingModels;
        if (ready)
        {
            ModelProgress.Value = 1;
            ModelText.Foreground = Theme.OnAir;
            UiText.Set(ModelText, "Text", () => L.T("✓ 模型已就绪"));
            UiText.Set(ModelSubText, "Text", () => "");
            ModelSubText.Visibility = Visibility.Collapsed;
        }
        else if (!busy)
        {
            if (!string.IsNullOrWhiteSpace(lastModelError))
            {
                ModelText.Foreground = Theme.Warn;
                var err = lastModelError;
                UiText.Set(ModelText, "Text", () => err);
                UiText.Set(ModelSubText, "Text", () => L.T("已保留已下载部分，可点「重新下载」继续断点续传，或点「导入本地模型…」直接导入离线文件。"));
                ModelSubText.Visibility = Visibility.Visible;
            }
            else if (!string.IsNullOrWhiteSpace(lastModelNotice))
            {
                ModelText.Foreground = Theme.Grey;
                var note = lastModelNotice;
                UiText.Set(ModelText, "Text", () => note);
                UiText.Set(ModelSubText, "Text", () => L.T("若当前网络较慢，也可从已下载模型的电脑复制 models 文件夹后点击「导入本地模型…」。"));
                ModelSubText.Visibility = Visibility.Visible;
            }
            else
            {
                ModelText.Foreground = Theme.Grey;
                UiText.Set(ModelText, "Text", () => L.T("尚未下载"));
                UiText.Set(ModelSubText, "Text", () => L.T("支持断点续传；若网络较慢也可点击「导入本地模型…」离线导入。"));
                ModelSubText.Visibility = Visibility.Visible;
            }
        }
        ModelBtn.Visibility = ready || busy ? Visibility.Collapsed : Visibility.Visible;
        ImportModelBtn.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        ImportModelBtn.IsEnabled = !importingModels;
        OpenModelDirBtn.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        ModelActionRow.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        TryBtn.IsEnabled = ready;
        // The first step can't be skipped: nothing works without the models.
        NextBtn.IsEnabled = page != 0 || ready;
        UiText.Set(DoneHint, "Text", () => page == 0 && !ready ? L.T("下载完成后才能继续") : "");
    }

    private Task Download()
    {
        if (download != null || importingModels) return Task.CompletedTask;
        downloadTask = DownloadCoreAsync();
        return downloadTask;
    }

    private async Task DownloadCoreAsync()
    {
        var cts = new CancellationTokenSource();
        download = cts;
        lastModelError = null;
        lastModelNotice = null;
        ModelText.Foreground = Theme.Grey;
        ModelSubText.Visibility = Visibility.Visible;
        UiText.Set(ModelSubText, "Text", () => L.T("支持断点续传；若网络较慢也可点击「导入本地模型…」离线导入。"));
        RenderModels();

        var progress = new Progress<ModelStore.DownloadProgress>(p =>
        {
            if (download != cts) return;
            ModelProgress.Value = p.Total > 0 ? (double)p.Done / p.Total : 0;
            var speed = FormatSpeed(p.BytesPerSecond);
            var line = speed.Length > 0
                ? L.F("正在下载 {0}（{1}/{2}） · {3} / {4} MB · {5}", p.FileName, p.FileIndex, p.FileCount, p.Done / 1_048_576, p.Total / 1_048_576, speed)
                : L.F("正在下载 {0}（{1}/{2}） · {3} / {4} MB", p.FileName, p.FileIndex, p.FileCount, p.Done / 1_048_576, p.Total / 1_048_576);
            UiText.Set(ModelText, "Text", () => line);

            var sub = !string.IsNullOrWhiteSpace(p.Note)
                ? p.Note
                : !string.IsNullOrWhiteSpace(p.SourceHost)
                    ? L.F("当前线路：{0}（支持自动断点续传）", p.SourceHost)
                    : L.T("支持断点续传；若网络较慢也可点击「导入本地模型…」离线导入。");
            UiText.Set(ModelSubText, "Text", () => sub);
            ModelSubText.Visibility = Visibility.Visible;
        });

        try
        {
            await model.Models.Download(progress, cts.Token);
            UiText.Set(ModelText, "Text", () => L.T("正在加载模型…"));
            UiText.Set(ModelSubText, "Text", () => "");
            await model.EnsureEngines();
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            lastModelError = L.T("下载失败：") + (e.InnerException?.Message ?? e.Message);
        }
        finally
        {
            if (download == cts) download = null;
            cts.Dispose();
            RenderModels();
            RenderSteps();
        }
    }

    private static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond < 1024) return "";
        if (bytesPerSecond >= 1_048_576) return $"{bytesPerSecond / 1_048_576:F1} MB/s";
        return $"{bytesPerSecond / 1024:F0} KB/s";
    }

    private void Model_Click(object sender, RoutedEventArgs e) => _ = Download();

    private async void ImportModel_Click(object sender, RoutedEventArgs e)
    {
        if (importingModels) return;
        var dialog = new OpenFolderDialog
        {
            Title = L.T("选择包含模型文件的文件夹（如 models 目录）"),
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName)) return;

        importingModels = true;
        lastModelError = null;
        lastModelNotice = null;
        var prevDownload = download;
        var prevTask = downloadTask;
        prevDownload?.Cancel();
        RenderModels();

        ModelText.Foreground = Theme.Grey;
        UiText.Set(ModelText, "Text", () => L.T("正在校验并导入本地模型…"));
        UiText.Set(ModelSubText, "Text", () => dialog.FolderName);
        ModelSubText.Visibility = Visibility.Visible;

        try
        {
            if (prevTask != null)
            {
                try { await prevTask; } catch { }
            }
            var res = await model.Models.TryImportFromAsync(dialog.FolderName);
            if (model.Models.Ready)
            {
                UiText.Set(ModelText, "Text", () => L.T("正在加载模型…"));
                await model.EnsureEngines();
            }
            else if (res.Imported > 0)
            {
                lastModelNotice = L.F("已导入 {0} 个模型文件，仍缺少 {1} 个，请点「重新下载」补齐或继续导入其余文件。", res.Imported, res.Missing);
            }
            else
            {
                lastModelNotice = L.T("所选文件夹中未找到可校验通过的模型文件，请选择包含 .onnx 的 models 文件夹。");
            }
        }
        catch (Exception ex)
        {
            lastModelError = L.T("导入本地模型失败：") + ex.Message;
        }
        finally
        {
            importingModels = false;
            RenderModels();
            RenderSteps();
        }
    }

    private void OpenModelDir_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(model.Models.Root);
        Native.Open(model.Models.Root);
    }

    private async void Try_Click(object sender, RoutedEventArgs e)
    {
        await ((App)Application.Current).ToggleListening();
        UiText.Set(TryBtn, "Content", () => model.IsListening ? L.T("停止收听") : L.T("开始收听"));
        TryBtn.Style = (Style)FindResource(model.IsListening ? "OnAirBtn" : "PrimaryBtn");
        if (model.IsListening) UiText.Set(TryDst, "Text", () => L.T("收听中…现在播放一段视频"));
    }

    private void OnSubtitle(MeetingController.Subtitle s)
    {
        if (s.Source.Length == 0) return;
        TryDst.Text = s.Source.Length > 90 ? "…" + s.Source[^90..] : s.Source;
        TrySrc.Text = "✓ 识别正常，点击右下角「完成」进入主界面";
    }

    /// Platforms offered here: those with a model to start from (the rest are set up in settings).
    private static readonly ProviderPreset[] Quick = ProviderPreset.All.Where(p => p.Models.Length > 0).ToArray();

    private ProviderPreset Chosen => Quick.FirstOrDefault(p => p.Id == (SetupPreset.SelectedItem as ComboBoxItem)?.Tag as string) ?? Quick[0];

    private void FillPresets()
    {
        foreach (var p in Quick) SetupPreset.Items.Add(UiText.Bind(new ComboBoxItem { Content = L.T(p.Name), Tag = p.Id }, ("Content", () => L.T(p.Name))));
        var current = model.Settings.ActiveProvider()?.Preset;
        SetupPreset.SelectedItem = SetupPreset.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == current)
                                   ?? SetupPreset.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == "ucloud");
    }

    private void SetupPreset_Changed(object sender, SelectionChangedEventArgs e) => RenderKey();

    private void RenderKey()
    {
        var ai = model.Ai;
        UiText.Set(KeyText, "Text", () => ai.Current?.Preset != Chosen.Id ? L.T(Chosen.Hint ?? "") : ai.State switch
        {
            AiClient.KeyState.Ok => L.F("✓ {0} 可用", ai.Describe),
            AiClient.KeyState.Checking => L.T("验证中…"),
            AiClient.KeyState.Invalid => L.T("这个 key 不可用"),
            AiClient.KeyState.Unreachable => ai.CheckError ?? L.T("暂时连不上，请检查网络"),
            AiClient.KeyState.Unchecked => L.T("已保存"),
            _ => L.T(Chosen.Hint ?? ""),
        });
        KeyText.Foreground = ai.Current?.Preset == Chosen.Id && ai.State is AiClient.KeyState.Invalid or AiClient.KeyState.Unreachable
            ? Theme.Warn : Theme.Grey;
    }

    /// Sets up (or updates) the chosen platform as the service in use, with its first model.
    private async void Key_Click(object sender, RoutedEventArgs e)
    {
        var k = KeyBox.Password.Trim();
        if (k.Length == 0 && !Chosen.KeyOptional) return;
        var s = model.Settings;
        var p = s.Providers.FirstOrDefault(x => x.Preset == Chosen.Id);
        if (p == null)
        {
            p = Chosen.Create();
            s.Providers.Add(p);
        }
        if (k.Length > 0 && !AIKey.Save(p.Id, k))
        {
            UiText.Set(KeyText, "Text", () => L.T("保存失败，请检查数据目录的写入权限后重试。"));
            return;
        }
        s.ActiveProviderId = p.Id;
        s.AiMode = AiEngineMode.CloudApi;
        model.SaveSettings();
        KeyBox.Clear();
        KeyBtn.IsEnabled = false;
        model.Ai.Refresh();
        await model.Ai.Check();
        KeyBtn.IsEnabled = true;
        RenderKey();
    }

    private void GetKey_Click(object sender, RoutedEventArgs e) => Native.Open(Chosen.KeyUrl);

    private void Back_Click(object sender, RoutedEventArgs e) => Go(page - 1);

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (page < pages.Length - 1)
        {
            Go(page + 1);
            return;
        }
        model.Settings.OnboardingDone = true;
        model.SaveSettings();
        Close();
        if (model.IsListening) ((App)Application.Current).ShowLive();
        else ((App)Application.Current).OpenMain();
    }
}
