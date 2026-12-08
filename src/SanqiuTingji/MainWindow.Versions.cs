using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace SanqiuTingji.App;

public partial class MainWindow
{
    private readonly Dictionary<string, string> viewingVersionBySession = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> newVersionBannerBySession = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> templateHintBySession = new(StringComparer.Ordinal);
    private NotesCompareWindow? compareWindow;
    private NotesVersionState currentVersionState = NotesVersionState.Empty;
    private string? versionBarSignature;
    private string? activeBannerSignature;

    private NotesVersionState LoadVersionState(string sessionId) =>
        model.Store.GetNotesVersions(sessionId, model.MyTemplates);

    private (NoteVersion? Viewing, NoteVersion? Active, bool IsPreview) ResolveDisplayedVersion(
        string sessionId, NotesVersionState state)
    {
        if (state.Versions.Count == 0)
        {
            viewingVersionBySession.Remove(sessionId);
            return (null, null, false);
        }
        var active = state.Active;
        NoteVersion? viewing = null;
        if (viewingVersionBySession.TryGetValue(sessionId, out var wanted))
            viewing = state.Find(wanted);
        if (viewing == null)
        {
            viewing = active;
            if (viewing != null) viewingVersionBySession[sessionId] = viewing.Id;
        }
        var isPreview = viewing != null && active != null && viewing.Id != active.Id;
        return (viewing, active, isPreview);
    }

    private void OnGeneratedVersionResult(string sessionId, NotesImportResult result)
    {
        if (!result.Success || string.IsNullOrEmpty(result.VersionId)) return;
        templateHintBySession.Remove(sessionId);
        if (!result.IsAdopted)
        {
            // 1A flow: keep original adopted version untouched; switch screen to preview the new version with banner.
            viewingVersionBySession[sessionId] = result.VersionId;
            newVersionBannerBySession[sessionId] = result.VersionId;
        }
        else
        {
            viewingVersionBySession[sessionId] = result.VersionId;
            newVersionBannerBySession.Remove(sessionId);
        }
    }

    private void OnSessionSwitchedForVersions(string sessionId)
    {
        // When opening a meeting normally, always default to the adopted version unless a fresh unreviewed 1A version awaits.
        if (newVersionBannerBySession.TryGetValue(sessionId, out var pendingNew))
            viewingVersionBySession[sessionId] = pendingNew;
        else
            viewingVersionBySession.Remove(sessionId);
        templateHintBySession.Remove(sessionId);
        versionBarSignature = null;
        activeBannerSignature = null;
    }

    private void ClearSessionVersionUiState(string sessionId)
    {
        viewingVersionBySession.Remove(sessionId);
        newVersionBannerBySession.Remove(sessionId);
        templateHintBySession.Remove(sessionId);
        if (compareWindow is { IsVisible: true } cw && cw.SessionId == sessionId)
            cw.Close();
    }

    private bool HasActive1ABanner(string sessionId)
    {
        if (!newVersionBannerBySession.TryGetValue(sessionId, out var newId)) return false;
        if (currentVersionState.Versions.Count < 2) return false;
        var (viewing, active, isPreview) = ResolveDisplayedVersion(sessionId, currentVersionState);
        return isPreview && viewing?.Id == newId && active != null;
    }

    private void RenderVersionChrome(Session session, NotesVersionState state, NoteVersion? viewing, NoteVersion? active, bool isPreview, bool busy)
    {
        currentVersionState = state;
        var count = state.Versions.Count;
        var toolbarWidth = HeaderToolbar.ActualWidth;
        var narrow = toolbarWidth > 0 && toolbarWidth < 760;
        var transcriptHash = SessionStore.ComputeSourceHash(session.Lines, session.UserNotes);
        var hasUserNotes = session.UserNotes is { Count: > 0 };
        var newVerId = newVersionBannerBySession.GetValueOrDefault(session.Id);
        if (newVerId != null && (state.Find(newVerId) == null || newVerId == active?.Id))
        {
            newVersionBannerBySession.Remove(session.Id);
            newVerId = null;
        }
        var hintVerId = templateHintBySession.GetValueOrDefault(session.Id);
        var hintVer = hintVerId != null ? state.Find(hintVerId) : null;
        if (hintVerId != null && (hintVer == null || hintVer.Id == viewing?.Id))
        {
            templateHintBySession.Remove(session.Id);
            hintVer = null;
        }

        if (count == 0 || viewing == null || active == null)
        {
            SingleVersionStrip.Visibility = Visibility.Collapsed;
            VersionBar.Visibility = Visibility.Collapsed;
            VersionActionBannerHost.Visibility = Visibility.Collapsed;
            VersionActionBannerHost.Content = null;
            versionBarSignature = null;
            activeBannerSignature = null;
            return;
        }

        var showNewBanner = count >= 2 && isPreview && newVerId == viewing.Id;
        var showHintBanner = !showNewBanner && count >= 2 && hintVer != null;
        var showPreviewBanner = !showNewBanner && !showHintBanner && count >= 2 && isPreview;

        if (count == 1)
        {
            VersionBar.Visibility = Visibility.Collapsed;
            SingleVersionStrip.Visibility = Visibility.Visible;
            var stale = viewing.IsTranscriptStale(transcriptHash);
            var sig = $"1|{viewing.Id}|{viewing.Label}|{viewing.TemplateName}|{viewing.EngineLabel}|{viewing.CreatedAt.Ticks}|{viewing.DurationMs}|{viewing.UserNoteCount}|{stale}|{hasUserNotes}";
            if (sig != versionBarSignature)
            {
                versionBarSignature = sig;
                SingleVersionLeft.Children.Clear();
                SingleVersionLeft.Children.Add(BuildActiveDot("当前采用版"));
                SingleVersionLeft.Children.Add(new TextBlock
                {
                    Text = $"v{viewing.Seq}",
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Theme.Grey,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0),
                });
                var metaParts = new List<string>
                {
                    string.IsNullOrWhiteSpace(viewing.Label)
                        ? (string.IsNullOrWhiteSpace(viewing.TemplateName) ? "会议纪要" : viewing.TemplateName)
                        : viewing.Label.Trim(),
                    string.IsNullOrWhiteSpace(viewing.EngineLabel) ? viewing.ShortEngineLabel() : viewing.EngineLabel,
                    viewing.CreatedAt.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture),
                };
                if (viewing.UserNoteCount is > 0) metaParts.Add($"融合 {viewing.UserNoteCount} 条手记");
                var dur = viewing.FormatDuration();
                if (dur.Length > 0) metaParts.Add(viewing.SourceKind == NoteVersionSource.Workshop ? dur : $"耗时 {dur}");
                SingleVersionLeft.Children.Add(new TextBlock
                {
                    Text = " · " + string.Join(" · ", metaParts),
                    FontSize = 12,
                    Foreground = Theme.Grey2,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                if (stale)
                {
                    var badge = NotesCompareWindow.BuildStaleBadge(hasUserNotes);
                    badge.Margin = new Thickness(8, 0, 0, 0);
                    badge.VerticalAlignment = VerticalAlignment.Center;
                    SingleVersionLeft.Children.Add(badge);
                }
            }
            SingleVersionRightHint.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
            VersionActionBannerHost.Visibility = Visibility.Collapsed;
            VersionActionBannerHost.Content = null;
            activeBannerSignature = null;
            return;
        }

        // 2+ versions: Liquid Glass capsule bar (or compact glass dropdown for 5+ versions / narrow window)
        SingleVersionStrip.Visibility = Visibility.Collapsed;
        VersionBar.Visibility = Visibility.Visible;

        var collapse = count >= 5 || narrow;
        var widthBucket = toolbarWidth <= 0 ? 1000 : (int)(toolbarWidth / 40) * 40;
        var barSig = string.Join("|",
            count, collapse, widthBucket, active.Id, viewing.Id, newVerId ?? "", busy, showNewBanner,
            string.Join(";", state.Versions.Select(v => $"{v.Id}:{v.Seq}:{v.Label}:{v.TemplateName}:{v.EngineLabel}")));
        if (barSig != versionBarSignature)
        {
            versionBarSignature = barSig;
            VersionChipsHost.Children.Clear();
            if (collapse)
            {
                BuildCollapsedVersionPicker(state, viewing, active, newVerId, narrow);
            }
            else
            {
                var reservedRight = (isPreview && !showNewBanner) ? 196 : 126;
                var avail = Math.Max(340, (toolbarWidth > 0 ? toolbarWidth : 940) - reservedRight);
                var perChipMax = Math.Clamp((avail - (count - 1) * 4) / count, 120, 240);
                foreach (var v in state.Versions)
                    VersionChipsHost.Children.Add(BuildVersionChip(v, v.Id == active.Id, v.Id == viewing.Id, v.Id == newVerId, perChipMax));
            }
        }

        AdoptVersionBtn.Visibility = isPreview && !showNewBanner ? Visibility.Visible : Visibility.Collapsed;
        AdoptVersionBtn.IsEnabled = !busy;
        CompareVersionsBtn.IsEnabled = count >= 2;
        MoreVersionBtn.IsEnabled = true;

        // Single banner priority (never stack multiple banners below VersionBar):
        // 1. 1A newly generated banner  >  2. same-template duplicate guard  >  3. subtle preview notice
        var staleViewing = viewing.IsTranscriptStale(transcriptHash);
        var bannerSig = showNewBanner ? $"new|{viewing.Id}|{active.Id}|{busy}"
            : showHintBanner ? $"hint|{hintVer!.Id}|{hintVer.Label}"
            : showPreviewBanner ? $"prev|{viewing.Id}|{active.Id}|{staleViewing}"
            : "none";

        if (bannerSig != activeBannerSignature)
        {
            activeBannerSignature = bannerSig;
            if (showNewBanner)
            {
                var banner = BuildNewVersion1ABanner(session.Id, viewing, active, busy);
                VersionActionBannerHost.Content = banner;
                VersionActionBannerHost.Visibility = Visibility.Visible;
                Motion.Reveal(banner, offsetY: -4, ms: 190);
            }
            else if (showHintBanner && hintVer != null)
            {
                var banner = BuildTemplateGuardBanner(session.Id, hintVer);
                VersionActionBannerHost.Content = banner;
                VersionActionBannerHost.Visibility = Visibility.Visible;
                Motion.Reveal(banner, offsetY: -4, ms: 170);
            }
            else if (showPreviewBanner)
            {
                var banner = BuildPreviewNoticeBanner(session.Id, viewing, active, staleViewing, hasUserNotes);
                VersionActionBannerHost.Content = banner;
                VersionActionBannerHost.Visibility = Visibility.Visible;
                Motion.FadeIn(banner, ms: 150);
            }
            else
            {
                VersionActionBannerHost.Visibility = Visibility.Collapsed;
                VersionActionBannerHost.Content = null;
            }
        }
    }

    private Button BuildVersionChip(NoteVersion v, bool isActive, bool isViewing, bool isNew, double maxWidth)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (isActive)
        {
            var dot = BuildActiveDot("当前采用版");
            dot.Margin = new Thickness(0, 0, 5, 0);
            row.Children.Add(dot);
        }

        var textMax = Math.Max(68, maxWidth - (isActive ? 20 : 0) - (isNew ? 28 : 0) - 20);
        row.Children.Add(new TextBlock
        {
            Text = $"{v.DisplayTitle(shortName: true)} · {v.ShortEngineLabel()}",
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = textMax,
            VerticalAlignment = VerticalAlignment.Center,
        });

        if (isNew)
        {
            row.Children.Add(new Border
            {
                Background = Theme.PrimarySoft,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(4.5, 0.5, 4.5, 1),
                Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "新",
                    FontSize = 10,
                    FontWeight = FontWeights.Bold,
                    Foreground = Theme.Primary,
                },
            });
        }

        var btn = new Button
        {
            Content = row,
            Style = (Style)FindResource("GlassChipBtn"),
            Padding = new Thickness(9, 4.5, 9, 4.5),
            Margin = new Thickness(0, 0, 4, 0),
            Tag = isViewing ? "selected" : null,
            ToolTip = NotesCompareWindow.BuildVersionTooltip(v, isActive),
        };
        var versionId = v.Id;
        btn.Click += (_, _) => SwitchViewingVersion(versionId);
        return btn;
    }

    private void BuildCollapsedVersionPicker(NotesVersionState state, NoteVersion viewing, NoteVersion active, string? newVerId, bool narrow)
    {
        var idx = -1;
        for (var i = 0; i < state.Versions.Count; i++)
            if (state.Versions[i].Id == viewing.Id) { idx = i + 1; break; }
        if (idx < 1) idx = 1;

        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (viewing.Id == active.Id)
        {
            var dot = BuildActiveDot("当前采用版");
            dot.Margin = new Thickness(0, 0, 6, 0);
            content.Children.Add(dot);
        }
        content.Children.Add(new TextBlock
        {
            Text = $"{viewing.DisplayTitle(shortName: true)} · {viewing.ShortEngineLabel()}",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = narrow ? 170 : 240,
            VerticalAlignment = VerticalAlignment.Center,
        });
        content.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x13, 0x16, 0x28, 0x4C)),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(7, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = $"{idx}/{state.Versions.Count}",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Grey,
            },
        });
        content.Children.Add(new TextBlock
        {
            Text = "▾",
            FontSize = 11,
            Foreground = Theme.Grey,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var trigger = new Button
        {
            Content = content,
            Style = (Style)FindResource("GlassChipBtn"),
            Tag = "selected",
            Padding = new Thickness(10, 4.5, 10, 4.5),
            ToolTip = NotesCompareWindow.BuildVersionTooltip(viewing, viewing.Id == active.Id),
        };
        trigger.Click += (_, _) => OpenVersionDropdownMenu(trigger, state, viewing, active, newVerId);
        VersionChipsHost.Children.Add(trigger);

        if (!narrow)
        {
            var dur = viewing.FormatDuration();
            var timeInfo = viewing.CreatedAt.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
                           + (dur.Length > 0 ? $" · {dur}" : "");
            VersionChipsHost.Children.Add(new TextBlock
            {
                Text = timeInfo,
                FontSize = 11.5,
                Foreground = Theme.Grey2,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0),
            });
        }
    }

    private void OpenVersionDropdownMenu(Button anchor, NotesVersionState state, NoteVersion viewing, NoteVersion active, string? newVerId)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom,
            MinWidth = 310,
        };
        if (state.Versions.Count >= NotesVersionArchive.SoftWarningLimit)
        {
            menu.Items.Add(new MenuItem
            {
                Header = $"已保留 {state.Versions.Count} 个版本，可在「···」中清理不需要的旧稿",
                IsEnabled = false,
                FontSize = 11,
                Foreground = Theme.Grey,
            });
            menu.Items.Add(new Separator());
        }

        foreach (var v in state.Versions)
        {
            var isAct = v.Id == active.Id;
            var isVw = v.Id == viewing.Id;
            var isNew = v.Id == newVerId;
            var engine = string.IsNullOrWhiteSpace(v.EngineLabel) ? v.ShortEngineLabel() : v.EngineLabel;

            var grid = new Grid { MinWidth = 270, Margin = new Thickness(0, 1, 0, 1) };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var topLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (isAct)
            {
                var dot = BuildActiveDot("当前采用版");
                dot.Margin = new Thickness(0, 0, 6, 0);
                topLeft.Children.Add(dot);
            }
            topLeft.Children.Add(new TextBlock
            {
                Text = v.DisplayTitle(shortName: true),
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = isVw ? Theme.Primary : Theme.Ink,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 180,
            });
            if (isNew)
            {
                topLeft.Children.Add(new Border
                {
                    Background = Theme.PrimarySoft,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(4, 0, 4, 0.5),
                    Margin = new Thickness(5, 0, 0, 0),
                    Child = new TextBlock { Text = "新", FontSize = 9.5, FontWeight = FontWeights.Bold, Foreground = Theme.Primary },
                });
            }
            Grid.SetRow(topLeft, 0);
            Grid.SetColumn(topLeft, 0);
            grid.Children.Add(topLeft);

            if (isAct)
            {
                var badge = new TextBlock
                {
                    Text = "当前采用",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x17, 0x7A, 0x28)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0),
                };
                Grid.SetRow(badge, 0);
                Grid.SetColumn(badge, 1);
                grid.Children.Add(badge);
            }

            var subLeft = new TextBlock
            {
                Text = $"{engine} · {v.CreatedAt.ToLocalTime():MM-dd HH:mm}",
                FontSize = 11,
                Foreground = Theme.Grey2,
                Margin = new Thickness(isAct ? 17 : 0, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 195,
            };
            Grid.SetRow(subLeft, 1);
            Grid.SetColumn(subLeft, 0);
            grid.Children.Add(subLeft);

            var subRight = new TextBlock
            {
                Text = $"{v.Notes.Topics.Count} 议题 · {v.Notes.Todos.Count} 待办",
                FontSize = 11,
                Foreground = Theme.Grey2,
                Margin = new Thickness(10, 2, 0, 0),
            };
            Grid.SetRow(subRight, 1);
            Grid.SetColumn(subRight, 1);
            grid.Children.Add(subRight);

            var item = new MenuItem { Header = grid, IsChecked = isVw };
            var vid = v.Id;
            item.Click += (_, _) => SwitchViewingVersion(vid);
            menu.Items.Add(item);
        }

        anchor.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private Border BuildNewVersion1ABanner(string sessionId, NoteVersion viewing, NoteVersion active, bool busy)
    {
        var dock = new DockPanel { LastChildFill = true };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };

        var cmpBtn = new Button
        {
            Content = $"对比 v{active.Seq}",
            Style = (Style)FindResource("Btn"),
            FontSize = 12,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 0),
        };
        cmpBtn.Click += (_, _) => OpenCompareWindow(sessionId, active.Id, viewing.Id);
        btns.Children.Add(cmpBtn);

        var adoptBtn = new Button
        {
            Content = "采用此版",
            Style = (Style)FindResource("PrimaryBtn"),
            FontSize = 12,
            Padding = new Thickness(11, 4.5, 11, 4.5),
            Margin = new Thickness(0, 0, 4, 0),
            IsEnabled = !busy,
        };
        adoptBtn.Click += (_, _) => AdoptVersion(sessionId, viewing.Id);
        btns.Children.Add(adoptBtn);

        var closeBtn = new Button
        {
            Content = "✕",
            Style = (Style)FindResource("GhostBtn"),
            FontSize = 11.5,
            Padding = new Thickness(6, 3, 6, 3),
            Foreground = Theme.Grey,
            ToolTip = "收起提示（继续预览此版本）",
        };
        closeBtn.Click += (_, _) =>
        {
            newVersionBannerBySession.Remove(sessionId);
            notesKey = "";
            ShowDetail(sessionId, keepTab: true);
        };
        btns.Children.Add(closeBtn);
        DockPanel.SetDock(btns, Dock.Right);
        dock.Children.Add(btns);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new TextBlock
        {
            Text = "✓",
            FontSize = 13.5,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x17, 0x7A, 0x28)),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var engine = string.IsNullOrWhiteSpace(viewing.EngineLabel) ? viewing.ShortEngineLabel() : viewing.EngineLabel;
        left.Children.Add(new TextBlock
        {
            Text = $"已生成新版本 v{viewing.Seq}（{viewing.ShortTemplateName()} · {engine}），原采用版 v{active.Seq} 已保留。",
            FontSize = 12.3,
            FontWeight = FontWeights.Medium,
            Foreground = new SolidColorBrush(Color.FromRgb(0x0E, 0x2D, 0x5C)),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        });
        dock.Children.Add(left);

        var bg = new LinearGradientBrush(
            Color.FromArgb(0xEC, 0xEB, 0xF5, 0xFF),
            Color.FromArgb(0xE8, 0xEF, 0xFA, 0xF1),
            new Point(0, 0), new Point(1, 0.4));
        bg.Freeze();

        return new Border
        {
            Background = bg,
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x44, 0x00, 0x7A, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(13),
            Padding = new Thickness(13, 8, 10, 8),
            Child = dock,
            Effect = new DropShadowEffect
            {
                BlurRadius = 14,
                ShadowDepth = 2.5,
                Direction = 270,
                Opacity = 0.06,
                Color = Color.FromRgb(0x00, 0x51, 0xD5),
            },
        };
    }

    private Border BuildTemplateGuardBanner(string sessionId, NoteVersion hit)
    {
        var dock = new DockPanel { LastChildFill = true };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        var viewBtn = new Button
        {
            Content = $"查看 v{hit.Seq}",
            Style = (Style)FindResource("Btn"),
            FontSize = 12,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 4, 0),
        };
        viewBtn.Click += (_, _) =>
        {
            templateHintBySession.Remove(sessionId);
            SwitchViewingVersion(hit.Id);
        };
        btns.Children.Add(viewBtn);

        var closeBtn = new Button
        {
            Content = "✕",
            Style = (Style)FindResource("GhostBtn"),
            FontSize = 11.5,
            Padding = new Thickness(6, 3, 6, 3),
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x62, 0x16)),
            ToolTip = "忽略提示",
        };
        closeBtn.Click += (_, _) =>
        {
            templateHintBySession.Remove(sessionId);
            versionBarSignature = null;
            activeBannerSignature = null;
            ShowDetail(sessionId, keepTab: true);
        };
        btns.Children.Add(closeBtn);
        DockPanel.SetDock(btns, Dock.Right);
        dock.Children.Add(btns);

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var infoBadge = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(8),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xB8, 0x66, 0x00)),
            BorderThickness = new Thickness(1.4),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = "i",
                FontSize = 10.5,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(0xB8, 0x66, 0x00)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        left.Children.Add(infoBadge);
        left.Children.Add(new TextBlock
        {
            Text = $"「{hit.ShortTemplateName()}」已有历史版本 {hit.DisplayTitle(shortName: true)}（{hit.ShortEngineLabel()} · {hit.CreatedAt.ToLocalTime():MM-dd HH:mm}），可直接查看，无需重复消耗 token。",
            FontSize = 12.2,
            Foreground = new SolidColorBrush(Color.FromRgb(0x7A, 0x44, 0x00)),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        });
        dock.Children.Add(left);

        var bg = new LinearGradientBrush(
            Color.FromArgb(0xEC, 0xFF, 0xF8, 0xEB),
            Color.FromArgb(0xE6, 0xFF, 0xFC, 0xF4),
            new Point(0, 0), new Point(1, 0.4));
        bg.Freeze();

        return new Border
        {
            Background = bg,
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x4E, 0xFF, 0x95, 0x00)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(13),
            Padding = new Thickness(13, 8, 10, 8),
            Child = dock,
        };
    }

    private Border BuildPreviewNoticeBanner(string sessionId, NoteVersion viewing, NoteVersion active, bool stale, bool hasUserNotes)
    {
        var dock = new DockPanel { LastChildFill = true };
        var backBtn = new Button
        {
            Content = $"返回 v{active.Seq}",
            Style = (Style)FindResource("Btn"),
            FontSize = 11.8,
            Padding = new Thickness(9, 3.5, 9, 3.5),
            Margin = new Thickness(10, 0, 0, 0),
        };
        backBtn.Click += (_, _) => SwitchViewingVersion(active.Id);
        DockPanel.SetDock(backBtn, Dock.Right);
        dock.Children.Add(backBtn);

        var left = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var engine = string.IsNullOrWhiteSpace(viewing.EngineLabel) ? viewing.ShortEngineLabel() : viewing.EngineLabel;
        var dur = viewing.FormatDuration();
        var durPart = dur.Length > 0 ? $" · {dur}" : "";
        var memoPart = viewing.UserNoteCount is > 0 ? $" · 融合 {viewing.UserNoteCount} 条手记" : "";
        left.Children.Add(new TextBlock
        {
            Text = $"正在预览 {viewing.DisplayTitle(shortName: true)}（{engine} · {viewing.CreatedAt.ToLocalTime():MM-dd HH:mm}{durPart}{memoPart}）— 左侧列表标题与搜索仍以当前采用版 v{active.Seq} 为准",
            FontSize = 11.8,
            Foreground = Theme.Grey,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (stale)
        {
            var badge = NotesCompareWindow.BuildStaleBadge(hasUserNotes);
            badge.Margin = new Thickness(7, 0, 0, 0);
            badge.VerticalAlignment = VerticalAlignment.Center;
            left.Children.Add(badge);
        }
        dock.Children.Add(left);

        var layer = new Grid();
        layer.Children.Add(new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromArgb(0x52, 0x00, 0x7A, 0xFF)),
            StrokeThickness = 1,
            StrokeDashArray = [4, 3],
            RadiusX = 12,
            RadiusY = 12,
            Fill = new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF)),
        });
        dock.Margin = new Thickness(12, 6, 10, 6);
        layer.Children.Add(dock);
        return new Border { Child = layer };
    }

    private static Grid BuildActiveDot(string tooltip)
    {
        var g = new Grid { Width = 11, Height = 11, VerticalAlignment = VerticalAlignment.Center, ToolTip = tooltip };
        g.Children.Add(new Ellipse
        {
            Width = 11,
            Height = 11,
            Fill = new SolidColorBrush(Color.FromArgb(0x38, 0x28, 0xCD, 0x41)),
        });
        g.Children.Add(new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = Theme.OnAir,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        return g;
    }

    private void SwitchViewingVersion(string versionId)
    {
        if (selected == null) return;
        viewingVersionBySession[selected] = versionId;
        if (currentVersionState.ActiveVersionId == versionId)
            newVersionBannerBySession.Remove(selected);
        if (templateHintBySession.GetValueOrDefault(selected) == versionId)
            templateHintBySession.Remove(selected);
        notesKey = "";
        versionBarSignature = null;
        activeBannerSignature = null;
        ShowDetail(selected, keepTab: true);
        Motion.FadeIn(NotesHost, 140);
    }

    private void AdoptVersion_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        var (viewing, _, isPreview) = ResolveDisplayedVersion(selected, currentVersionState);
        if (viewing != null && isPreview) AdoptVersion(selected, viewing.Id);
    }

    private void AdoptVersion(string sessionId, string versionId)
    {
        if (model.NotesRunFor(sessionId) != null || model.Notes.GeneratingId == sessionId) return;
        var target = currentVersionState.Find(versionId);
        var ok = model.Store.TryAdoptNotesVersion(
            sessionId,
            versionId,
            syncTemplate: true,
            knownTemplates: model.Templates,
            defaultTemplateId: model.Settings.DefaultTemplateId);
        if (!ok)
        {
            Dialog.Confirm(this, "未能切换采用版", "保存失败，请检查数据目录权限与磁盘空间后重试。", "确定");
            return;
        }
        viewingVersionBySession[sessionId] = versionId;
        newVersionBannerBySession.Remove(sessionId);
        templateHintBySession.Remove(sessionId);
        notesOutcomes.Remove(sessionId);
        if (model.Notes.ShownId == sessionId) model.Notes.Show(sessionId);
        notesKey = "";
        versionBarSignature = null;
        activeBannerSignature = null;
        RefreshList();
        ShowDetail(sessionId, keepTab: true);
        if (target != null)
            ShowGlassToast($"已将 {target.DisplayTitle(shortName: true)} 设为当前采用版");
    }

    private void CompareVersions_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null) return;
        var state = LoadVersionState(selected);
        if (state.Versions.Count < 2) return;
        var (viewing, active, isPreview) = ResolveDisplayedVersion(selected, state);
        var leftId = active?.Id ?? state.Versions[0].Id;
        var rightId = isPreview && viewing != null
            ? viewing.Id
            : state.Versions.LastOrDefault(v => v.Id != leftId)?.Id;
        OpenCompareWindow(selected, leftId, rightId);
    }

    private void OpenCompareWindow(string sessionId, string? leftId, string? rightId)
    {
        if (compareWindow is { IsVisible: true } existing)
        {
            if (existing.SessionId == sessionId)
            {
                existing.SelectVersions(leftId, rightId);
                if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
                existing.Activate();
                return;
            }
            existing.Close();
        }
        var win = new NotesCompareWindow(model, sessionId, leftId, rightId, adoptedId =>
        {
            viewingVersionBySession[sessionId] = adoptedId;
            newVersionBannerBySession.Remove(sessionId);
            templateHintBySession.Remove(sessionId);
            notesOutcomes.Remove(sessionId);
            notesKey = "";
            versionBarSignature = null;
            activeBannerSignature = null;
            if (selected == sessionId)
            {
                RefreshList();
                ShowDetail(sessionId, keepTab: true);
            }
        })
        {
            Owner = IsVisible ? this : null,
        };
        win.Closed += (_, _) => { if (ReferenceEquals(compareWindow, win)) compareWindow = null; };
        compareWindow = win;
        win.Show();
    }

    private void MoreVersion_Click(object sender, RoutedEventArgs e)
    {
        if (selected == null || sender is not Button button) return;
        var id = selected;
        var state = LoadVersionState(id);
        var (viewing, active, isPreview) = ResolveDisplayedVersion(id, state);
        if (viewing == null || active == null) return;
        var busy = model.NotesRunFor(id) != null || model.Notes.GeneratingId == id;

        var menu = new ContextMenu
        {
            PlacementTarget = button,
            Placement = PlacementMode.Bottom,
            MinWidth = 220,
        };
        if (state.Versions.Count >= NotesVersionArchive.SoftWarningLimit)
        {
            menu.Items.Add(new MenuItem
            {
                Header = $"已保留 {state.Versions.Count} 个版本，建议清理旧稿",
                IsEnabled = false,
                FontSize = 11,
                Foreground = Theme.Grey,
            });
            menu.Items.Add(new Separator());
        }

        var renameItem = new MenuItem { Header = "重命名版本标签…" };
        renameItem.Click += (_, _) =>
        {
            if (!NoteVersionLabelWindow.TryEdit(this, viewing, out var newLabel)) return;
            if (model.Store.TryRenameNotesVersion(id, viewing.Id, newLabel, model.MyTemplates))
            {
                notesKey = "";
                versionBarSignature = null;
                activeBannerSignature = null;
                ShowDetail(id, keepTab: true);
                ShowGlassToast(string.IsNullOrWhiteSpace(newLabel)
                    ? $"已恢复默认名称「v{viewing.Seq} · {viewing.ShortTemplateName()}」"
                    : $"已重命名为「v{viewing.Seq} · {newLabel}」");
            }
        };
        menu.Items.Add(renameItem);

        if (isPreview)
        {
            var adoptItem = new MenuItem
            {
                Header = "设为当前采用版",
                Foreground = Theme.Primary,
                FontWeight = FontWeights.SemiBold,
                IsEnabled = !busy,
            };
            adoptItem.Click += (_, _) => AdoptVersion(id, viewing.Id);
            menu.Items.Add(adoptItem);
        }
        else
        {
            menu.Items.Add(new MenuItem
            {
                Header = "✓ 已是当前采用版",
                IsEnabled = false,
            });
        }

        var exportItem = new MenuItem { Header = "导出此版本…" };
        exportItem.Click += (_, _) => OpenExportMenu(ExportBtn);
        menu.Items.Add(exportItem);

        menu.Items.Add(new Separator());
        if (isPreview)
        {
            var delItem = new MenuItem
            {
                Header = "删除此版本…",
                Foreground = Theme.Danger,
                IsEnabled = !busy,
            };
            delItem.Click += (_, _) => PromptDeleteVersion(id, viewing, active);
            menu.Items.Add(delItem);
        }
        else
        {
            menu.Items.Add(new MenuItem
            {
                Header = "删除此版本（请先切换采用其他版）",
                IsEnabled = false,
                ToolTip = "当前采用版不可直接删除，请先将其他版本设为当前采用版",
            });
        }

        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void PromptDeleteVersion(string sessionId, NoteVersion target, NoteVersion active)
    {
        var engine = string.IsNullOrWhiteSpace(target.EngineLabel) ? target.ShortEngineLabel() : target.EngineLabel;
        var body = $"将永久移除以下版本，此操作无法撤销：\n\n"
                   + $"{target.DisplayTitle(shortName: false)} · {engine}\n"
                   + $"生成于 {target.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm} · {target.Notes.Topics.Count} 议题 / {target.Notes.Conclusions.Count} 结论 / {target.Notes.Todos.Count} 待办\n\n"
                   + $"当前采用版（v{active.Seq}）与会议逐字稿不受影响。";
        if (!Dialog.Confirm(this, $"删除纪要版本 v{target.Seq}？", body, "删除此版本", danger: true)) return;
        if (!model.Store.TryDeleteNotesVersion(sessionId, target.Id, out var error))
        {
            Dialog.Confirm(this, "无法删除版本", error ?? "请稍后重试。", "知道了");
            return;
        }
        if (viewingVersionBySession.GetValueOrDefault(sessionId) == target.Id)
            viewingVersionBySession[sessionId] = active.Id;
        if (newVersionBannerBySession.GetValueOrDefault(sessionId) == target.Id)
            newVersionBannerBySession.Remove(sessionId);
        if (templateHintBySession.GetValueOrDefault(sessionId) == target.Id)
            templateHintBySession.Remove(sessionId);
        notesKey = "";
        versionBarSignature = null;
        activeBannerSignature = null;
        ShowDetail(sessionId, keepTab: true);
        ShowGlassToast($"已删除 v{target.Seq}，当前采用版未受影响");
    }

    private void CheckSameTemplateHistoryHint(string sessionId, string templateId)
    {
        var state = LoadVersionState(sessionId);
        if (state.Versions.Count == 0)
        {
            templateHintBySession.Remove(sessionId);
            ShowGlassToast("已切换本场模板，点击「生成纪要」即可按新模板整理");
            return;
        }
        var (viewing, _, _) = ResolveDisplayedVersion(sessionId, state);
        var hit = state.Versions.LastOrDefault(v =>
            string.Equals(v.TemplateId, templateId, StringComparison.Ordinal)
            && v.Id != viewing?.Id);
        if (hit != null && state.Versions.Count >= 2)
        {
            templateHintBySession[sessionId] = hit.Id;
            versionBarSignature = null;
            activeBannerSignature = null;
            ShowDetail(sessionId, keepTab: true);
        }
        else
        {
            templateHintBySession.Remove(sessionId);
            versionBarSignature = null;
            activeBannerSignature = null;
            ShowDetail(sessionId, keepTab: true);
            ShowGlassToast("已切换本场模板，点击「生成新版本」即可保留旧稿并按新模板整理");
        }
    }

    private Session? BuildExportSnapshot(string sessionId, out NoteVersion? viewing, out NoteVersion? active, out bool isPreview)
    {
        viewing = null;
        active = null;
        isPreview = false;
        var snap = model.Store.Snapshot(sessionId);
        if (snap == null) return null;
        var state = LoadVersionState(sessionId);
        (viewing, active, isPreview) = ResolveDisplayedVersion(sessionId, state);
        if (isPreview && viewing != null)
            snap.Notes = viewing.Notes;
        return snap;
    }
}
