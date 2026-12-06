using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace SanqiuTingji.App;

/// Liquid Glass dialog for assigning or clearing a short display label on a notes version.
public sealed class NoteVersionLabelWindow : Window
{
    public string? SavedLabel { get; private set; }

    public NoteVersionLabelWindow(NoteVersion version)
    {
        Title = "重命名版本标签";
        Width = 482;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brushes.Transparent;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");

        var body = new StackPanel { Margin = new Thickness(24, 22, 24, 22) };
        body.Children.Add(new TextBlock
        {
            Text = "重命名版本标签",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = Theme.Ink,
            Margin = new Thickness(0, 0, 0, 12),
        });

        var tplFull = string.IsNullOrWhiteSpace(version.TemplateName) ? "会议纪要" : version.TemplateName;
        var engine = string.IsNullOrWhiteSpace(version.EngineLabel) ? version.ShortEngineLabel() : version.EngineLabel;
        body.Children.Add(new TextBlock
        {
            Text = $"v{version.Seq} · {tplFull} · {engine}",
            FontSize = 12,
            Foreground = Theme.Grey,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 8),
        });

        var input = new TextBox
        {
            Style = (Style)FindResource("Field"),
            MaxLength = 40,
            Text = version.Label ?? "",
            Tag = $"留空恢复默认（{version.ShortTemplateName()}）",
        };
        body.Children.Add(input);

        var presets = new WrapPanel { Margin = new Thickness(0, 9, 0, 0) };
        foreach (var (text, value) in new[]
        {
            ("发领导精简版", "发领导精简版"),
            ("发群同步版", "发群同步版"),
            ("技术评审留档稿", "技术评审留档稿"),
            ("清空恢复默认", ""),
        })
        {
            var chip = new Button
            {
                Content = text,
                Style = (Style)FindResource("GlassChipBtn"),
                FontSize = 11.5,
                Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(0, 0, 6, 6),
                Background = new SolidColorBrush(Color.FromArgb(0x12, 0x16, 0x28, 0x4C)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x16, 0x16, 0x28, 0x4C)),
            };
            chip.Click += (_, _) =>
            {
                input.Text = value;
                input.Focus();
                input.CaretIndex = input.Text.Length;
            };
            presets.Children.Add(chip);
        }
        body.Children.Add(presets);

        body.Children.Add(new TextBlock
        {
            Text = "仅修改显示标签，不影响纪要正文与生成来源记录。",
            FontSize = 11.5,
            Foreground = Theme.Grey2,
            Margin = new Thickness(0, 4, 0, 0),
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0),
        };
        var cancel = new Button
        {
            Content = "取消",
            IsCancel = true,
            Style = (Style)FindResource("Btn"),
            Padding = new Thickness(15, 7, 15, 7),
            Margin = new Thickness(0, 0, 8, 0),
        };
        cancel.Click += (_, _) => { DialogResult = false; Close(); };

        var save = new Button
        {
            Content = "保存",
            IsDefault = true,
            Style = (Style)FindResource("PrimaryBtn"),
            Padding = new Thickness(18, 7, 18, 7),
        };
        save.Click += (_, _) =>
        {
            var trimmed = input.Text.Trim();
            SavedLabel = trimmed.Length == 0 ? null : trimmed;
            DialogResult = true;
            Close();
        };

        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        body.Children.Add(buttons);

        var card = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0xFA, 0xFC, 0xFF)),
            BorderBrush = (Brush)FindResource("GlassRim"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Margin = new Thickness(14),
            Child = body,
            Effect = new DropShadowEffect
            {
                BlurRadius = 28,
                ShadowDepth = 6,
                Direction = 270,
                Opacity = 0.18,
                Color = Color.FromRgb(0x0C, 0x19, 0x33),
            },
        };
        card.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is Border or StackPanel or TextBlock)
                try { DragMove(); } catch { }
        };

        Content = card;
        Loaded += (_, _) =>
        {
            Motion.PopIn(card, offsetY: -6, fromScale: 0.97, ms: 180);
            input.Focus();
            input.SelectAll();
        };
    }

    public static bool TryEdit(Window? owner, NoteVersion version, out string? label)
    {
        var win = new NoteVersionLabelWindow(version)
        {
            Owner = owner?.IsVisible == true ? owner : null,
        };
        if (win.Owner == null) win.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var ok = win.ShowDialog() == true;
        label = win.SavedLabel;
        return ok;
    }
}
