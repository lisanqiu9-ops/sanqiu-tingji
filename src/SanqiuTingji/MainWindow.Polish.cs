using SanqiuTingji.Localization;
using System.Windows;

namespace SanqiuTingji.App;

public partial class MainWindow
{
    private void RefreshPolishControls()
    {
        if (TranscriptActionBar == null) return;
        if (selected == null || shownSession is not { } s || selected != s.Id)
        {
            PolishReviewCard.Visibility = Visibility.Collapsed;
            TranscriptActionBar.Visibility = Visibility.Collapsed;
            return;
        }

        var hasLines = s.Lines.Count > 0;
        var isLive = s.Id == model.LiveSessionId;
        TranscriptActionBar.Visibility = hasLines ? Visibility.Visible : Visibility.Collapsed;
        var run = model.PolishRunFor(s.Id);
        var review = hasLines && !isLive && run == null ? model.ReviewFor(s.Id) : null;
        RenderPolishReview(s, review);
        if (!hasLines) return;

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

        var polishedCount = isLive ? 0 : TranscriptPolish.PolishedLineCount(s);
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
        RestorePolishBtn.Visibility = polishedCount > 0 && TranscriptPolish.UndoableLineCount(s) > 0
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private TranscriptPolish.PolishSuggestion? shownSuggestion;
    private void RenderPolishReview(Session session, AppModel.PolishReview? review)
    {
        RetryPolishBtn.Visibility = review?.Retry != null ? Visibility.Visible : Visibility.Collapsed;
        if (review?.Retry != null) RetryPolishBtn.Content = L.F("重试 {0} 段", review.Failed);
        if (review == null || !review.Pending.TryPeek(out var suggestion))
        {
            PolishReviewCard.Visibility = Visibility.Collapsed;
            shownSuggestion = null;
            PolishBefore.Text = PolishAfter.Text = "";
            return;
        }
        if (shownSuggestion != suggestion) PolishReviewScroll.ScrollToTop();
        shownSuggestion = suggestion;
        PolishReviewTitle.Text = L.F("请核对关键改动 · {0} · 还有 {1} 句", NotesPrompt.ClockAt(session.StartedAt.ToLocalTime(), suggestion.T), review.Pending.Count);
        PolishBefore.Text = L.F("原句：{0}", suggestion.Before);
        PolishAfter.Text = L.F("建议：{0}", suggestion.After);
        PolishReviewCard.Visibility = Visibility.Visible;
    }

    // An async search can switch meetings between button press and release. Capture the
    // reviewed line, not just the reusable button. Accessibility Invoke is one atomic click.
    private (string? Id, TranscriptPolish.PolishSuggestion? Row)? reviewPress;
    private void ReviewButton_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount > 1) { e.Handled = true; return; }
        reviewPress = (selected, shownSuggestion);
    }

    private void ReviewButton_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is not (System.Windows.Input.Key.Enter or System.Windows.Input.Key.Space)) return;
        if (e.IsRepeat) { e.Handled = true; return; }
        reviewPress = (selected, shownSuggestion);
    }

    private void DecidePolish_Click(object sender, RoutedEventArgs e)
    {
        var press = reviewPress;
        reviewPress = null;
        if (selected is not { } id || shownSuggestion is not { } suggestion) return;
        if (press is { } target && (target.Id != id || target.Row != suggestion)) return;
        var result = model.DecidePolish(id, suggestion, sender == AcceptPolishBtn);
        if (result == null) return;
        if (result.ConflictCount > 0) ShowGlassToast(L.T("原句已变更，保留当前内容。"));
        else if (result.SaveFailed) ShowGlassToast(L.T("会议记录未写入磁盘，正在自动重试。请检查磁盘空间或写入权限。"));
        ShowDetail(id, keepTab: true);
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
                        L.T("AI 精校会将逐字稿、标题、词库和已保存手记交给所选引擎，不发送音频。现在前往「设置 › AI 引擎」配置吗？"),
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

        var retry = sender == RetryPolishBtn;
        if (!retry && model.ReviewFor(id) != null && !Dialog.Confirm(this, L.T("重新精校？"),
                L.T("重新精校将替换待确认的建议和未完成的分段。"), L.T("重新精校"), defaultCancel: true)) return;
        var result = await model.PolishTranscriptAsync(id, retryFailed: retry);
        if (selected == id) ShowGlassToast(result.Message);
        else if (model.Store.Get(id) != null) model.Say(L.T("逐字稿精校已结束，请回到原会议查看结果。"));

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
        var count = TranscriptPolish.UndoableLineCount(s);
        if (count == 0) return;
        if (!Dialog.Confirm(this,
                L.T("撤销最近一次精校？"),
                L.F("将恢复本次修改的 {0} 句，保留人工修改，并清除待确认建议和重试记录。", count),
                L.T("撤销精校"), defaultCancel: true))
            return;

        var result = model.UndoPolish(id);
        ShowGlassToast(result.SaveFailed ? L.T("会议记录未写入磁盘，正在自动重试。请检查磁盘空间或写入权限。")
            : L.F("已撤销 {0} 句，保留 {1} 句后续修改。", result.EditedCount, result.ConflictCount));
        ShowDetail(id, keepTab: true);
        RefreshPolishControls();
    }
}
