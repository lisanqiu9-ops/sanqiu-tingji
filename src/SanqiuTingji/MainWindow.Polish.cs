using SanqiuTingji.Localization;
using System.Windows;

namespace SanqiuTingji.App;

public partial class MainWindow
{
    private void RefreshPolishControls()
    {
        if (TranscriptActionBar == null) return;
        if (selected == null || model.Store.Get(selected) is not { } s)
        {
            TranscriptActionBar.Visibility = Visibility.Collapsed;
            return;
        }

        var hasLines = s.Lines.Count > 0;
        var isLive = s.Id == model.LiveSessionId;
        TranscriptActionBar.Visibility = hasLines ? Visibility.Visible : Visibility.Collapsed;
        if (!hasLines) return;

        var run = model.PolishRunFor(s.Id);
        var polishedCount = TranscriptPolish.PolishedLineCount(s);

        if (run != null)
        {
            TranscriptPolishStatus.Text = run.Status;
            TranscriptPolishStatus.Foreground = Theme.Primary;
            TranscriptPolishedBadge.Visibility = Visibility.Collapsed;
            PolishTranscriptBtn.Visibility = Visibility.Collapsed;
            RestorePolishBtn.Visibility = Visibility.Collapsed;
            CancelPolishBtn.Visibility = Visibility.Visible;
            CancelPolishBtn.IsEnabled = !run.IsCancelling;
            return;
        }

        CancelPolishBtn.Visibility = Visibility.Collapsed;
        TranscriptPolishStatus.Foreground = Theme.Grey;
        TranscriptPolishStatus.Text = isLive
            ? L.F("实时记录中 · 共 {0} 句（结束收听后可进行 AI 上下文精校）", s.Lines.Count)
            : L.F("共 {0} 句 · 悬停「精校」可查看原识别文本", s.Lines.Count);

        if (polishedCount > 0)
        {
            TranscriptPolishedBadgeText.Text = L.F("已精校 {0} 句", polishedCount);
            TranscriptPolishedBadge.Visibility = Visibility.Visible;
        }
        else
        {
            TranscriptPolishedBadge.Visibility = Visibility.Collapsed;
        }

        PolishTranscriptBtn.Visibility = isLive ? Visibility.Collapsed : Visibility.Visible;
        PolishTranscriptBtn.IsEnabled = !isLive;
        UiText.Set(PolishTranscriptBtn, "Content", () => polishedCount > 0 ? L.T("重新精校") : L.T("AI 精校"));
        RestorePolishBtn.Visibility = !isLive && polishedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void PolishTranscript_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id) return;
        if (id == model.LiveSessionId)
        {
            ShowGlassToast(L.T("请先结束收听，再对逐字稿进行 AI 精校。"));
            return;
        }

        if (model.Settings.AiMode == AiEngineMode.CloudApi)
        {
            if (!model.Ai.HasKey)
            {
                if (Dialog.Confirm(this,
                        L.T("尚未配置云端大模型"),
                        L.T("AI 精校需要复用已配置的云端 API 或本地 CLI（仅发送逐字稿文本，音频永不离开电脑）。现在前往「设置 › AI 引擎」配置吗？"),
                        L.T("前往设置")))
                    ((App)Application.Current).OpenSettings(aiEngineTab: true);
                return;
            }
        }
        else if (!model.CliBridgeReady)
        {
            if (Dialog.Confirm(this,
                    L.T("尚未配置本地 AI CLI"),
                    L.T("当前为「本地 CLI 桥接」模式但尚未就绪。请前往「设置 › AI 引擎」点选本机 CLI 工具或切换至云端 API。"),
                    L.T("前往设置")))
                ((App)Application.Current).OpenSettings(aiEngineTab: true);
            return;
        }

        var result = await model.PolishTranscriptAsync(id);
        if (!result.Success && !string.IsNullOrWhiteSpace(result.Message))
            ShowGlassToast(result.Message);

        if (selected == id)
        {
            ShowDetail(id, keepTab: true);
            RefreshPolishControls();
        }
    }

    private void CancelPolish_Click(object sender, RoutedEventArgs e)
    {
        if (selected is { } id) model.CancelPolish(id);
    }

    private void RestorePolish_Click(object sender, RoutedEventArgs e)
    {
        if (selected is not { } id || model.Store.Get(id) is not { } s) return;
        var count = TranscriptPolish.PolishedLineCount(s);
        if (count == 0) return;
        if (!Dialog.Confirm(this,
                L.T("还原为原始语音识别文本？"),
                L.F("将把本场会议中被 AI 精校过的 {0} 句逐字稿恢复为精校前的原识别文本。", count),
                L.T("确认还原")))
            return;

        model.RestorePolishedTranscript(id);
        ShowDetail(id, keepTab: true);
        RefreshPolishControls();
    }
}
