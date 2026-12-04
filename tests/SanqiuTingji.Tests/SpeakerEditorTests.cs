using SanqiuTingji;

namespace SanqiuTingji.Tests;

public class SpeakerEditorTests
{
    [Fact]
    public void LiveCountsAndNewEvidenceDoNotReplaceAnEditor()
    {
        SpeakerLabels.SpeakerGroup original = new("张老师", true, 1, [(9, 1), (4, 2)], 5, null);
        var fresh = original with { Members = original.Members.ToArray(), LineCount = 7, Evidence = "new evidence" };
        Assert.True(original.HasSameEditor(fresh));
    }

    [Fact]
    public void GroupRenameSurvivesMoreRecordedLinesAndReload()
    {
        var folder = Directory.CreateTempSubdirectory("speaker-editor-");
        try
        {
            var store = new SessionStore(folder.FullName);
            var id = store.Begin().Id;
            void Append(int voice) => store.Mutate(id, s => s.Lines.Add(new TranscriptLine
            {
                Id = $"l{s.Lines.Count}", T = s.Lines.Count, Voice = voice, Src = "我们周四上线"
            }));
            foreach (var v in new[] { 9, 9, 4, 4 }) Append(v);
            store.SetVoiceNames(id, [9, 4], "原名");
            var editor = Assert.Single(SpeakerLabels.Groups(store.Snapshot(id)!));
            Append(9);
            Assert.True(editor.HasSameEditor(Assert.Single(SpeakerLabels.Groups(store.Snapshot(id)!))));
            store.SetVoiceNames(id, editor.Members.Select(m => m.Voice), "  张老师  ");
            Append(4);
            store.End();
            store.Flush();
            var saved = Assert.Single(SpeakerLabels.Groups(new SessionStore(folder.FullName).Snapshot(id)!));
            Assert.Equal("张老师", saved.DisplayName);
            Assert.Equal(2, saved.Members.Count);
            Assert.Equal(6, saved.LineCount);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void AChangedSaveTargetOrDisplayedNameCannotReuseAStaleEditor()
    {
        SpeakerLabels.SpeakerGroup original = new("张老师", true, 1, [(9, 1), (4, 2)], 5, null);
        Assert.False(original.HasSameEditor(original with { Members = [(2, 1), (4, 2)] }));
        Assert.False(original.HasSameEditor(original with { Members = [(9, 1)] }));
        Assert.False(original.HasSameEditor(original with { DisplayName = "王老师" }));
        Assert.False(original.HasSameEditor(original with { IsNamed = false }));
    }
}
