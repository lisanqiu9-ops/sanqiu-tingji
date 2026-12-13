using SanqiuTingji.Localization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;

namespace SanqiuTingji.App;

/// Draws meeting notes. In the records window (`cards`): an overview card, the topics as a timeline,
/// then cards for decisions, to-dos and names. In the dark live panel: the same structure, compact.
public static class NotesRenderer
{
    private sealed class Look(bool cards, double size, DateTime start, IReadOnlyDictionary<int, string>? names)
    {
        public bool Cards = cards;
        /// Speaker number → the name given to it, so a named owner keeps their voice's colour.
        public IReadOnlyDictionary<int, string> Names = names ?? new Dictionary<int, string>();
        public double Size = size;
        /// The meeting's local start: every time shown is a real clock time.
        public DateTime Start = start;
        public string At(double seconds) => NotesPrompt.ClockAt(Start, seconds);
        public Brush Ink = cards ? Theme.Ink : Theme.NightText;
        public Brush Muted = cards ? Theme.Grey : Theme.NightMuted;
        public Brush Faint = cards ? Theme.Grey2 : Frozen(0x78, 0x82, 0x98);
        public Brush Rule = cards ? Theme.Line : FrozenA(0x24, 0xFF, 0xFF, 0xFF);
        public Brush Soft = cards ? Theme.PrimarySoft : FrozenA(0x28, 0x00, 0x7A, 0xFF);
        public Brush Accent = cards ? Theme.Primary : Frozen(0x52, 0xA8, 0xFF);
        public Brush ChipBack = cards ? FrozenA(0x12, 0x16, 0x28, 0x4C) : FrozenA(0x1C, 0xFF, 0xFF, 0xFF);
        public Brush MemoFg = cards ? Frozen(0x9A, 0x4D, 0x00) : Theme.Warn;
        public Brush MemoBg = cards ? Frozen(0xFF, 0xF5, 0xE2) : Frozen(0x3A, 0x2F, 0x22);
        public Brush MemoBorder = cards ? FrozenA(0x4C, 0xC9, 0x6A, 0x0A) : FrozenA(0x55, 0xFF, 0x95, 0x00);
        public Action<int>? OnUserNoteClick;
        public Action<double>? OnTimeClick;
    }

    /// `start`: when the meeting began (UTC or local), for real clock times.
    /// `names`: the meeting's speaker names (SpeakerLabels.Names): "发言人1" in the notes reads as the
    /// name given since, and owners keep their voice's colour.
    public static UIElement Build(MeetingNotes n, DateTime start, double fontSize = 14, bool cards = false,
        IReadOnlyDictionary<int, string>? names = null, bool localizeHeadings = true,
        Func<NoteTerm, UIElement?>? termExtra = null, Func<NoteTerm, UIElement>? termCard = null,
        Action<string, FrameworkElement>? onSectionBuilt = null,
        Action<int>? onUserNoteClick = null, Action<double>? onTimeClick = null)
    {
        TermExtra = termExtra;
        TermCard = termCard;
        try
        {
            if (names is { Count: > 0 }) n = SpeakerLabels.WithNames(n, names);
            var k = new Look(cards, fontSize, start.ToLocalTime(), names)
            {
                OnUserNoteClick = onUserNoteClick,
                OnTimeClick = onTimeClick,
            };
            var root = new StackPanel();
            if (n.IsEmpty) return root;

            void Capture(string key, Action render)
            {
                var before = root.Children.Count;
                render();
                if (onSectionBuilt != null && root.Children.Count > before && root.Children[^1] is FrameworkElement el)
                    onSectionBuilt(key, el);
            }

            Capture("overview", () => Overview(root, n, k));
            if (n.Topics.Count > 0) Capture("topics", () => Timeline(root, n, k));
            // The template's parts in its order; each style has its own mark.
            foreach (var part in n.Parts().Where(p => p.Items.Count > 0))
            {
                var p = part;
                var partKey = string.IsNullOrWhiteSpace(p.Key) ? p.Title : p.Key;
                Capture("part:" + partKey, () => Section(root, k, localizeHeadings ? L.T(p.Title) : p.Title, p.Items.Count, panel =>
                {
                    for (var i = 0; i < p.Items.Count; i++)
                    {
                        var it = p.Items[i];
                        var mark = p.Style switch
                        {
                            "check" => Check(k),
                            "todo" => Box(k),
                            "warn" => Warn(k),
                            _ => Dot(k),
                        };
                        panel.Children.Add(Item(k, mark, it.Text, it.Owner, it.T, top: i == 0 ? 0 : 7, due: it.Due, noteRefs: it.UserNoteRefs));
                    }
                }));
            }
            if (n.Terms.Count > 0)
                Capture("terms", () => Section(root, k, L.T("人名与术语"), n.Terms.Count, panel =>
                {
                    var wrap = new WrapPanel();
                    foreach (var t in NoteTerm.Ordered(n.Terms))
                        wrap.Children.Add(TermCard != null ? TermCard(t) : Term(k, t, TermExtra?.Invoke(t)));
                    panel.Children.Add(wrap);
                }));
            return SelectableText.MakeSelectable(root);
        }
        finally
        {
            TermExtra = null;
            TermCard = null;
        }
    }

    // MARK: Parts

    /// The summary, with a coloured edge, and a line of counts under it.
    private static void Overview(StackPanel root, MeetingNotes n, Look k)
    {
        var inner = new StackPanel();
        if (n.Summary.Length > 0)
        {
            inner.Children.Add(Label(k, L.T("概要")));
            inner.Children.Add(Para(k, n.Summary, k.Size + (k.Cards ? 1 : 0), k.Ink));
        }
        var counts = new List<string>();
        if (n.Topics.Count > 0) counts.Add(L.F("{0} 个议题", n.Topics.Count));
        if (n.Conclusions.Count > 0) counts.Add(L.F("{0} 项结论", n.Conclusions.Count));
        if (n.Todos.Count > 0) counts.Add(L.F("{0} 项待办", n.Todos.Count));
        var dated = n.Todos.Count(t => t.Due != null);
        if (dated > 0) counts.Add(L.F("{0} 项有截止日期", dated));
        var hasUserNotes = n.UsedUserNotes is > 0;
        if (counts.Count > 0 || hasUserNotes)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            foreach (var c in counts) row.Children.Add(Chip(k, c, k.Accent, k.Cards ? Theme.Surface : k.ChipBack));
            if (hasUserNotes)
            {
                var memoChip = Chip(k, $"已融合 {n.UsedUserNotes} 条手记", k.MemoFg, k.MemoBg);
                memoChip.BorderBrush = k.MemoBorder;
                memoChip.BorderThickness = new Thickness(1);
                if (k.OnUserNoteClick != null)
                {
                    memoChip.Cursor = System.Windows.Input.Cursors.Hand;
                    memoChip.ToolTip = "点击查看本场「我的手记」";
                    memoChip.MouseLeftButtonUp += (_, e) => { e.Handled = true; k.OnUserNoteClick(0); };
                }
                row.Children.Add(memoChip);
            }
            inner.Children.Add(row);
        }
        root.Children.Add(new Border
        {
            Background = k.Cards ? Theme.GlassOverview : k.Soft,
            BorderBrush = k.Cards ? Theme.GlassRim : FrozenA(0x2E, 0x52, 0xA8, 0xFF),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(k.Cards ? 16 : 12),
            Padding = k.Cards ? new Thickness(20, 16, 20, 16) : new Thickness(13, 11, 13, 11),
            Margin = new Thickness(0, 0, 0, k.Cards ? 14 : 16),
            Effect = k.Cards ? new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 18, ShadowDepth = 4, Direction = 270, Opacity = 0.06, Color = Color.FromRgb(0x00, 0x51, 0xD5),
            } : null,
            Child = inner,
        });
    }

    /// Topics in time order: a time pill and a line joining them, the topic beside it.
    private static void Timeline(StackPanel root, MeetingNotes n, Look k)
    {
        var list = new StackPanel();
        for (var i = 0; i < n.Topics.Count; i++)
        {
            var t = n.Topics[i];
            var last = i == n.Topics.Count - 1;
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(k.Cards ? 64 : 58) });
            row.ColumnDefinitions.Add(new ColumnDefinition());

            // Left: time pill, then the line down to the next topic.
            var rail = new Grid();
            rail.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            rail.RowDefinitions.Add(new RowDefinition());
            var pill = Chip(k, k.At(t.Start), k.Accent, k.Soft, small: !k.Cards);
            pill.HorizontalAlignment = HorizontalAlignment.Left;
            rail.Children.Add(pill);
            if (!last)
            {
                var line = new Rectangle { Width = 1.5, Fill = k.Rule, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(18, 4, 0, 0) };
                Grid.SetRow(line, 1);
                rail.Children.Add(line);
            }
            row.Children.Add(rail);

            // Right: title, one line, the points.
            var body = new StackPanel { Margin = new Thickness(0, 0, 0, last ? 0 : (k.Cards ? 22 : 18)) };
            body.Children.Add(new TextBlock
            {
                Text = t.Title, FontSize = k.Size + 2, FontWeight = FontWeights.SemiBold, Foreground = k.Ink,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0),
            });
            if (t.Summary.Length > 0) body.Children.Add(Para(k, t.Summary, k.Size - 1, k.Muted, top: 3));
            for (var p = 0; p < t.Points.Count; p++)
                body.Children.Add(Item(k, Dot(k), t.Points[p], null, t.PointTime(p), top: p == 0 ? 8 : 4, noteRefs: t.PointNoteRefs(p)));
            if (t.Fishbone is { } f) body.Children.Add(Causes(k, f));
            Grid.SetColumn(body, 1);
            row.Children.Add(body);
            list.Children.Add(row);
        }
        Section(root, k, L.T("议题"), n.Topics.Count, panel => panel.Children.Add(list));
    }

    /// "Why": the question, then each cause; weakly supported ones fade.
    private static UIElement Causes(Look k, Fishbone f)
    {
        var box = new StackPanel();
        box.Children.Add(UiText.Bind(new TextBlock
        {
            Text = L.T("原因分析 · ") + f.Question, FontSize = k.Size - 1, FontWeight = FontWeights.SemiBold, Foreground = k.Ink,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4),
        }, ("Text", () => L.T("原因分析 · ") + f.Question)));
        foreach (var b in f.Branches)
        {
            var tb = Para(k, "", k.Size - 1, b.Support == 0 ? k.Faint : k.Ink, top: 3);
            tb.Inlines.Add(new Run(b.Label) { FontWeight = FontWeights.SemiBold });
            if (b.Detail.Length > 0) tb.Inlines.Add(new Run("　" + b.Detail) { Foreground = b.Support == 0 ? k.Faint : k.Muted });
            box.Children.Add(tb);
        }
        return new Border
        {
            Background = k.ChipBack, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 9, 12, 10),
            Margin = new Thickness(0, 10, 0, 0), Child = box,
        };
    }

    /// A section: a small heading with its count, then its content (a card in the records window).
    private static void Section(StackPanel root, Look k, string title, int count, Action<StackPanel> fill)
    {
        var inner = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, k.Cards ? 12 : 8) };
        head.Children.Add(Label(k, title, bottom: 0));
        head.Children.Add(new TextBlock { Text = count.ToString(), FontSize = 11, Foreground = k.Faint, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        inner.Children.Add(head);
        fill(inner);
        if (k.Cards)
            root.Children.Add(new Border
            {
                Background = Theme.GlassCard, BorderBrush = Theme.GlassRim, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(16), Padding = new Thickness(20, 16, 20, 18), Margin = new Thickness(0, 0, 0, 14),
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 18, ShadowDepth = 4, Direction = 270, Opacity = 0.055, Color = Color.FromRgb(0x0E, 0x1D, 0x3B),
                },
                Child = inner,
            });
        else
        {
            inner.Margin = new Thickness(0, 4, 0, 18);
            root.Children.Add(inner);
        }
    }

    /// One line of a list: a mark, the text, owner and deadline chips, and when/where it came from on the right.
    private static UIElement Item(Look k, UIElement mark, string text, string? owner, double? t, double top = 6, string? due = null, IReadOnlyList<int>? noteRefs = null)
    {
        var g = new Grid { Margin = new Thickness(0, top, 0, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (mark is FrameworkElement fe)
        {
            fe.VerticalAlignment = VerticalAlignment.Top;
            var lineH = Math.Round(k.Size * 1.6);
            fe.Margin = new Thickness(fe.Margin.Left, Math.Max(0, (lineH - fe.Height) / 2), 0, 0);
        }
        g.Children.Add(mark);
        var line = Para(k, text, k.Size, k.Ink);
        if (owner != null)
        {
            line.Inlines.Add(new Run("  "));
            line.Inlines.Add(InlineChip(k, owner, OwnerBrush(owner, k), k.ChipBack));
        }
        if (due != null)
        {
            line.Inlines.Add(new Run(" "));
            var dueFg = k.Cards ? Frozen(0xB2, 0x5E, 0x00) : Theme.Warn;
            var dueBg = k.Cards ? Frozen(0xFB, 0xF0, 0xE2) : Frozen(0x3A, 0x2F, 0x22);
            line.Inlines.Add(InlineChip(k, L.T("截止 ") + due, dueFg, dueBg));
        }
        Grid.SetColumn(line, 1);
        g.Children.Add(line);
        if (noteRefs is { Count: > 0 })
        {
            var refsLabel = string.Join("/", noteRefs.Take(2).Select(n => $"N{n}")) + (noteRefs.Count > 2 ? "…" : "");
            var label = t is { } sec ? $"手记 {refsLabel} · {k.At(sec)}" : $"手记 {refsLabel}";
            var cite = Chip(k, label, k.MemoFg, k.MemoBg, small: true);
            cite.BorderBrush = k.MemoBorder;
            cite.BorderThickness = new Thickness(1);
            cite.Margin = new Thickness(10, Math.Max(0, (k.Size * 1.6 - 18) / 2), 0, 0);
            cite.VerticalAlignment = VerticalAlignment.Top;
            if (k.OnUserNoteClick != null)
            {
                var refs = noteRefs.Where(n => n > 0).Distinct().ToArray();
                UiText.Set(cite, "ToolTip", () => L.T("查看此版本引用的手记"));
                cite.Cursor = System.Windows.Input.Cursors.Hand;
                cite.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    if (refs.Length == 1) { k.OnUserNoteClick(refs[0]); return; }
                    if (refs.Length == 0) return;
                    var menu = new ContextMenu { PlacementTarget = cite };
                    foreach (var number in refs)
                    {
                        var item = new MenuItem { Header = $"N{number}" };
                        item.Click += (_, _) => k.OnUserNoteClick(number);
                        menu.Items.Add(item);
                    }
                    menu.IsOpen = true;
                };
            }
            Grid.SetColumn(cite, 2);
            g.Children.Add(cite);
        }
        else if (t is { } time)
        {
            var when = UiText.Bind(new TextBlock
            {
                Text = k.At(time), FontSize = 11, Foreground = k.Faint,
                ToolTip = k.OnTimeClick != null ? L.T("点击跳转到此处播放原声") : L.T("会上提到的时间"),
                Margin = new Thickness(12, (k.Size * 1.6 - 14) / 2, 0, 0), VerticalAlignment = VerticalAlignment.Top,
                Cursor = k.OnTimeClick != null ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow,
                Tag = k.OnTimeClick != null ? SelectableText.KeepVisualTag : null,
            }, ("ToolTip", () => k.OnTimeClick != null ? L.T("点击跳转到此处播放原声") : L.T("会上提到的时间")));
            if (k.OnTimeClick != null)
            {
                var targetTime = time;
                when.MouseLeftButtonUp += (_, e) => { e.Handled = true; k.OnTimeClick(targetTime); };
            }
            Grid.SetColumn(when, 2);
            g.Children.Add(when);
        }
        return g;
    }

    /// A name or term: bold name, what it is, and how recognition misheard it.
    [ThreadStatic] private static Func<NoteTerm, UIElement?>? TermExtra;
    [ThreadStatic] private static Func<NoteTerm, UIElement>? TermCard;

    private static UIElement Term(Look k, NoteTerm t, UIElement? extra = null)
    {
        var tb = new TextBlock { FontSize = k.Size - 1, TextWrapping = TextWrapping.Wrap, MaxWidth = 360 };
        tb.Inlines.Add(new Run(t.Name) { FontWeight = FontWeights.SemiBold, Foreground = k.Ink });
        if (t.Note.Length > 0) tb.Inlines.Add(new Run("  " + t.Note) { Foreground = k.Muted });
        if (t.Heard.Count > 0) tb.Inlines.Add(new Run(L.T("\n识别成 ") + string.Join("、", t.Heard)) { Foreground = k.Faint, FontSize = 11 });
        UIElement child = tb;
        if (extra != null)
        {
            var stack = new StackPanel();
            stack.Children.Add(tb);
            stack.Children.Add(extra);
            child = stack;
        }
        return new Border
        {
            Background = k.ChipBack, BorderBrush = k.Cards ? Theme.GlassRim : null, BorderThickness = new Thickness(k.Cards ? 1 : 0),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 8, 8), Child = child,
        };
    }

    // MARK: Small pieces

    private static TextBlock Label(Look k, string text, double bottom = 6) => new()
    {
        Text = text, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = k.Accent, Margin = new Thickness(0, 0, 0, bottom),
    };

    /// Body text with room between lines (CJK reads better at ~1.6).
    private static TextBlock Para(Look k, string text, double size, Brush brush, double top = 0) => new()
    {
        Text = text, FontSize = size, Foreground = brush, TextWrapping = TextWrapping.Wrap,
        LineHeight = Math.Round(size * 1.6), LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        Margin = new Thickness(0, top, 0, 0),
    };

    private static InlineUIContainer InlineChip(Look k, string text, Brush fore, Brush back)
    {
        var chip = Chip(k, text, fore, back, small: true);
        // Align chip optical center with CJK glyph midline inside BlockLineHeight FlowDocument paragraphs.
        chip.RenderTransform = new TranslateTransform(0, 1.5);
        return new InlineUIContainer(chip) { BaselineAlignment = BaselineAlignment.Center };
    }

    private static Border Chip(Look k, string text, Brush fore, Brush back, bool small = false) => new()
    {
        Tag = SelectableText.KeepVisualTag,
        Background = back,
        CornerRadius = new CornerRadius(small ? 9 : 10),
        Padding = small ? new Thickness(7, 1.5, 7, 2) : new Thickness(9, 2.5, 9, 2.5),
        Margin = small ? new Thickness(0, 1, 0, 1) : new Thickness(0, 0, 6, 0),
        VerticalAlignment = VerticalAlignment.Center,
        SnapsToDevicePixels = true,
        Child = new TextBlock
        {
            Text = text,
            FontSize = small ? 11 : 12,
            Foreground = fore,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            LineHeight = small ? 14 : 16,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        },
    };

    private static FrameworkElement Dot(Look k) => new Ellipse
    {
        Width = 6, Height = 6, Fill = k.Accent, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(5, 0, 0, 0),
    };

    private static FrameworkElement Check(Look k)
    {
        var g = new Grid { Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Left, Tag = SelectableText.KeepVisualTag };
        g.Children.Add(new Ellipse { Fill = Theme.OnAir });
        g.Children.Add(new Path
        {
            Data = Geometry.Parse("M 4.5 8.2 L 7 10.6 L 11.6 5.6"), Stroke = Brushes.White, StrokeThickness = 1.7,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
        });
        return g;
    }

    /// Risks and open questions: an amber exclamation drawn with crisp vector geometry.
    private static FrameworkElement Warn(Look k)
    {
        var g = new Grid { Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Left, Tag = SelectableText.KeepVisualTag };
        g.Children.Add(new Ellipse { Fill = Theme.Warn });
        g.Children.Add(new Path
        {
            Data = Geometry.Parse("M 8 4.4 L 8 9.0"),
            Stroke = Brushes.White,
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
        });
        g.Children.Add(new Ellipse
        {
            Width = 2.1,
            Height = 2.1,
            Fill = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 10.6, 0, 0),
        });
        return g;
    }

    private static FrameworkElement Box(Look k) => new Border
    {
        Width = 15, Height = 15, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1.6),
        BorderBrush = k.Accent, HorizontalAlignment = HorizontalAlignment.Left,
    };

    /// An owner reads in the colour their voice has in the transcript.
    private static Brush OwnerBrush(string owner, Look k)
    {
        var m = Regex.Match(owner, @"(?:发言人|说话人)\s*(\d+)");
        if (m.Success) return Theme.Speaker(int.Parse(m.Groups[1].Value));
        foreach (var (number, name) in k.Names)
            if (name.Length > 0 && name == owner) return Theme.Speaker(number);
        return owner is "你" or "我" ? Theme.OnAir : k.Accent;
    }

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var x = new SolidColorBrush(Color.FromRgb(r, g, b));
        x.Freeze();
        return x;
    }

    private static Brush FrozenA(byte a, byte r, byte g, byte b)
    {
        var x = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        x.Freeze();
        return x;
    }
}
