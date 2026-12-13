using SanqiuTingji.Localization;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace SanqiuTingji.App;

/// One transcript line as the windows show it.
public sealed class LineVM : INotifyPropertyChanged
{
    public string Id { get; }
    public string Time { get; }
    public bool IsMe { get; }
    public bool IsUserNote { get; }
    public int UserNoteNumber { get; private set; }
    private string src = "";
    private string? rawSrc;
    private string? dst;
    private string who = L.T("发言人");
    private Brush whoBrush = Theme.Grey2;

    /// The voice behind the line and its speaker number, once it has one: then the name can be changed.
    public int? Voice { get; private set; }
    private int? number;
    public int? Number
    {
        get => number;
        private set
        {
            if (number == value) return;
            Set(ref number, value);
            OnPropertyChanged(nameof(Renamable));
        }
    }
    public bool Renamable => !IsUserNote && !IsMe && Voice != null && number != null;
    public bool HasName { get; private set; }

    public string Src { get => src; set => Set(ref src, value); }
    public string? RawSrc
    {
        get => rawSrc;
        private set
        {
            if (EqualityComparer<string?>.Default.Equals(rawSrc, value)) return;
            rawSrc = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PolishedVisibility));
            OnPropertyChanged(nameof(PolishedTooltip));
        }
    }
    public Visibility PolishedVisibility => string.IsNullOrEmpty(rawSrc) ? Visibility.Collapsed : Visibility.Visible;
    public string PolishedTooltip => string.IsNullOrEmpty(rawSrc) ? "" : L.F("AI 上下文精校 · 原识别文本：{0}", rawSrc);
    private IReadOnlyList<LineFix>? fixes;
    /// Words the glossary corrected in Src.
    public IReadOnlyList<LineFix>? Fixes { get => fixes; set => Set(ref fixes, value); }
    public string Who { get => who; set => Set(ref who, value); }
    public Brush WhoBrush { get => whoBrush; set => Set(ref whoBrush, value); }
    public string? Dst
    {
        get => dst;
        set
        {
            if (dst == value) return;
            var wasVisible = DstVisibility;
            Set(ref dst, value);
            if (wasVisible != DstVisibility) OnPropertyChanged(nameof(DstVisibility));
        }
    }
    public Visibility DstVisibility => string.IsNullOrEmpty(dst) ? Visibility.Collapsed : Visibility.Visible;

    public double Seconds { get; }

    private bool isEditing;
    public bool IsEditing
    {
        get => isEditing;
        set
        {
            Set(ref isEditing, value);
            OnPropertyChanged(nameof(EditVisibility));
        }
    }
    public Visibility EditVisibility => isEditing ? Visibility.Visible : Visibility.Collapsed;

    private string editHeard = "";
    public string EditHeard { get => editHeard; set => Set(ref editHeard, value); }

    private string editRight = "";
    public string EditRight { get => editRight; set => Set(ref editRight, value); }

    private string editGroup = "";
    public string EditGroup { get => editGroup; set => Set(ref editGroup, value); }

    private bool editReplaceAll = true;
    public bool EditReplaceAll { get => editReplaceAll; set => Set(ref editReplaceAll, value); }

    private string editMatchHint = "同步替换本场逐字稿与纪要中的旧写法";
    public string EditMatchHint { get => editMatchHint; set => Set(ref editMatchHint, value); }

    /// `start`: the meeting's start, so the line shows the real time it was said.
    public LineVM(TranscriptLine l, DateTime start)
    {
        Id = l.Id;
        Seconds = l.T;
        Time = NotesPrompt.ClockAt(start.ToLocalTime(), l.T);
        IsMe = l.Speaker == "me";
        src = l.Src;
        dst = l.Dst;
        fixes = l.Fixes?.ToList();
    }

    private static readonly Brush MemoInkBrush = FrozenBrush(0x9A, 0x4D, 0x00);

    private static Brush FrozenBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    /// A manual user note rendered inline inside the live panel stream.
    public LineVM(UserNote note, int noteNumber, DateTime start, double sortSeconds)
    {
        Id = "note:" + note.Id;
        IsUserNote = true;
        UserNoteNumber = noteNumber;
        Seconds = sortSeconds;
        Time = note.T is { } sec ? NotesPrompt.ClockAt(start.ToLocalTime(), sec) : L.T("补充");
        src = note.Text;
        who = $"我的速记 · N{noteNumber}";
        whoBrush = MemoInkBrush;
    }

    public void UpdateUserNote(UserNote note, int noteNumber)
    {
        UserNoteNumber = noteNumber;
        Src = note.Text;
        Who = $"我的速记 · N{noteNumber}";
        WhoBrush = MemoInkBrush;
        Dst = null;
    }

    public void Update(TranscriptLine l, string label, int? number, bool showDst = true, bool hasName = false, string? shownDst = null, int? colorNumber = null)
    {
        Src = l.Src;
        RawSrc = l.RawSrc;
        if (!SameFixes(fixes, l.Fixes)) Fixes = l.Fixes?.ToList();
        Dst = showDst ? shownDst ?? l.Dst : null;
        // Speaker names and transcript text are user content. Only generated labels follow the UI.
        HasName = hasName;
        Who = IsMe ? L.T("我") : hasName ? label : number is { } speaker
            ? L.F("发言人 {0}", speaker) : L.T("发言人");
        Voice = l.Voice;
        Number = number;
        var brushNumber = colorNumber ?? number;
        WhoBrush = IsMe ? Theme.Primary : brushNumber is { } n ? Theme.Speaker(n) : Theme.Grey2;
    }

    private static bool SameFixes(IReadOnlyList<LineFix>? a, IReadOnlyList<LineFix>? b) =>
        (a?.Count ?? 0) == (b?.Count ?? 0) && (a is not { Count: > 0 } || a.Zip(b!).All(p => p.First.From == p.Second.From && p.First.To == p.Second.To));

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnPropertyChanged(name);
    }

    /// Brings `list` in step with a meeting (adds new lines, updates changed ones and every speaker
    /// label: a voice gets its number only after a few lines, and then its earlier lines show it too).
    /// `showDst`: false hides translations (the live panel with translation switched off).
    /// `shown`: the live panel's translations as on screen (see MeetingController.Shown).
    public static void Sync(ObservableCollection<LineVM> list, Session s, bool showDst = true, Func<string, string?>? shown = null)
    {
        var (numbers, names, colors) = SpeakerLabels.ForDisplay(s);
        // The normal append path needs no dictionary. Re-segmentation can change the
        // prefix, but an unchanged line later in the list may still have an open editor.
        Dictionary<string, LineVM>? displaced = null;
        static bool SameLine(LineVM row, TranscriptLine line) => !row.IsUserNote && row.Id == line.Id
            && row.Seconds == line.T && row.IsMe == (line.Speaker == "me");
        for (var i = 0; i < s.Lines.Count; i++)
        {
            var l = s.Lines[i];
            if (i < list.Count && !SameLine(list[i], l))
            {
                displaced = list.Skip(i).GroupBy(v => v.Id).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First());
                while (list.Count > i) list.RemoveAt(list.Count - 1);
            }
            if (i == list.Count)
                list.Add(displaced != null && displaced.Remove(l.Id, out var old) && SameLine(old, l)
                    ? old : new LineVM(l, s.StartedAt));
            var vm = list[i];
            var number = numbers.TryGetValue(l.Id, out var n) ? n : (int?)null;
            var colorNum = number is { } num && colors.TryGetValue(num, out var cn) ? cn : number;
            vm.Update(l, SpeakerLabels.Who(l, numbers, names), number, showDst, number is { } speaker && names.ContainsKey(speaker), shown?.Invoke(l.Id), colorNum);
        }
        while (list.Count > s.Lines.Count) list.RemoveAt(list.Count - 1);
    }

    private static bool InTimeOrder(List<TranscriptLine> lines)
    {
        for (var i = 1; i < lines.Count; i++)
            if (lines[i - 1].T > lines[i].T) return false;
        return true;
    }

    /// Live panel stream sync: interleaves recognized lines and user quick-jots in chronological order.
    public static void SyncLiveStream(ObservableCollection<LineVM> list, Session s, bool showDst = true, Func<string, string?>? shown = null)
    {
        if (s.UserNotes is not { Count: > 0 } && InTimeOrder(s.Lines))
        {
            Sync(list, s, showDst, shown);
            return;
        }
        var (numbers, names, colors) = SpeakerLabels.ForDisplay(s);
        // Legacy imports may reuse IDs, even across jots and transcript lines.
        // Consume each old row at most once; never alias two distinct pieces of text.
        var known = new Dictionary<(bool Note, string Id), LineVM>(list.Count);
        foreach (var row in list) known.TryAdd((row.IsUserNote, row.Id), row);
        var lastLineT = s.Lines.Count > 0 ? s.Lines[^1].T : 0;

        var entries = new List<(double SortT, int KindOrder, int Seq, LineVM Vm)>(s.Lines.Count + (s.UserNotes?.Count ?? 0));
        for (var i = 0; i < s.Lines.Count; i++)
        {
            var l = s.Lines[i];
            if (!known.Remove((false, l.Id), out var vm) || vm.Seconds != l.T || vm.IsMe != (l.Speaker == "me"))
                vm = new LineVM(l, s.StartedAt);
            var number = numbers.TryGetValue(l.Id, out var n) ? n : (int?)null;
            var colorNum = number is { } num && colors.TryGetValue(num, out var cn) ? cn : number;
            vm.Update(l, SpeakerLabels.Who(l, numbers, names), number, showDst, number is { } speaker && names.ContainsKey(speaker), shown?.Invoke(l.Id), colorNum);
            entries.Add((l.T, 0, i, vm));
        }

        if (s.UserNotes is { Count: > 0 } notes)
        {
            for (var i = 0; i < notes.Count; i++)
            {
                var un = notes[i];
                var key = "note:" + un.Id;
                var sortT = un.T ?? (lastLineT + 0.001 + i * 0.0001);
                if (!known.Remove((true, key), out var vm) || vm.Seconds != sortT)
                    vm = new LineVM(un, i + 1, s.StartedAt, sortT);
                else
                    vm.UpdateUserNote(un, i + 1);
                entries.Add((sortT, 1, i, vm));
            }
        }

        int Compare((double SortT, int KindOrder, int Seq, LineVM Vm) a, (double SortT, int KindOrder, int Seq, LineVM Vm) b)
        {
            var cmp = a.SortT.CompareTo(b.SortT);
            if (cmp != 0) return cmp;
            cmp = a.KindOrder.CompareTo(b.KindOrder);
            return cmp != 0 ? cmp : a.Seq.CompareTo(b.Seq);
        }
        entries.Sort(Compare);
        // A new line can precede an untimed jot. Preserve the unchanged prefix and
        // its text selection rather than resetting the entire live transcript.
        var prefix = 0;
        while (prefix < list.Count && prefix < entries.Count && list[prefix] == entries[prefix].Vm) prefix++;
        while (list.Count > prefix) list.RemoveAt(list.Count - 1);
        for (var i = prefix; i < entries.Count; i++) list.Add(entries[i].Vm);
    }
}

