using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using DynamicIsland.Services;

namespace DynamicIsland;

/// <summary>
/// Enhanced Notes (colored sticky-note cards + list toggle, pinning, in-place editing, search)
/// and collapsible Month Calendar grid (day-by-day view, stays folded when not needed).
/// </summary>
public partial class MainWindow
{
    private static readonly (string Id, string Label, Color Accent, Color DarkFill, Color LightFill)[] StickyPalette =
    [
        ("yellow", "Жёлтый", Color.FromRgb(0xFF, 0xD6, 0x0A), Color.FromArgb(0x28, 0xFF, 0xD6, 0x0A), Color.FromArgb(0x36, 0xFF, 0xD6, 0x0A)),
        ("mint", "Мятный", Color.FromRgb(0x32, 0xD7, 0x4B), Color.FromArgb(0x24, 0x32, 0xD7, 0x4B), Color.FromArgb(0x30, 0x32, 0xD7, 0x4B)),
        ("sky", "Голубой", Color.FromRgb(0x3A, 0x9B, 0xFF), Color.FromArgb(0x26, 0x3A, 0x9B, 0xFF), Color.FromArgb(0x32, 0x3A, 0x9B, 0xFF)),
        ("peach", "Персиковый", Color.FromRgb(0xFF, 0x9F, 0x0A), Color.FromArgb(0x26, 0xFF, 0x9F, 0x0A), Color.FromArgb(0x32, 0xFF, 0x9F, 0x0A)),
        ("lavender", "Лавандовый", Color.FromRgb(0xBF, 0x5A, 0xF2), Color.FromArgb(0x26, 0xBF, 0x5A, 0xF2), Color.FromArgb(0x30, 0xBF, 0x5A, 0xF2)),
    ];

    private string _notesSearchQuery = "";
    private string _newNoteColor = "yellow";
    private Note? _editingNote;
    private DateTime _calendarMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private DateTime _calendarSelectedDay = DateTime.Today;

    private static (string Id, string Label, Color Accent, Color DarkFill, Color LightFill) ResolveStickyColor(Note note, int index)
    {
        if (!string.IsNullOrWhiteSpace(note.Color))
        {
            var match = StickyPalette.FirstOrDefault(c => string.Equals(c.Id, note.Color, StringComparison.OrdinalIgnoreCase));
            if (match.Id != null) return match;
        }
        return StickyPalette[index % StickyPalette.Length];
    }

    private static string NextStickyColor(string? current, int fallbackIndex)
    {
        int idx = Array.FindIndex(StickyPalette, c => string.Equals(c.Id, current, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) idx = fallbackIndex % StickyPalette.Length;
        return StickyPalette[(idx + 1) % StickyPalette.Length].Id;
    }

    private bool TryRenderNotesEnhanced()
    {
        RenderNotesEnhanced();
        return true;
    }

    private bool TryRenderCalendarEnhanced()
    {
        RenderCalendarEnhanced();
        return true;
    }

    private bool TryRenderClipboardEnhanced()
    {
        RenderClipboardEnhanced();
        return true;
    }

    private Action? TryBuildNotesWidgetEnhanced(Grid body) => NotesWidgetEnhanced(body);

    private Window? _clipPreviewWindow;
    private Image? _clipPreviewImage;
    private TextBlock? _clipPreviewMeta;

    private void RenderClipboardEnhanced()
    {
        HideClipPreview();
        ClipList.Children.Clear();
        if (_clips.Count == 0)
        {
            ClipList.Children.Add(new TextBlock { Text = L.T("Скопируйте что-нибудь (Ctrl+C) — оно появится здесь"), Style = (Style)FindResource("Muted"), Margin = new Thickness(4, 6, 0, 6) });
            Remeasure();
            return;
        }
        foreach (var c in _clips)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            FrameworkElement content;
            if (c.Image != null)
            {
                content = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    ClipToBounds = true,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = new Image
                    {
                        Source = c.Image,
                        MaxHeight = 84,
                        MaxWidth = 360,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Stretch = Stretch.Uniform,
                    },
                };
            }
            else
            {
                content = new TextBlock
                {
                    Text = c.Text ?? string.Join(", ", c.Files!.Select(System.IO.Path.GetFileName)),
                    TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 38,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    FontSize = 12.5,
                };
            }
            row.Children.Add(content);

            var time = new TextBlock
            {
                Text = (c.Files != null ? L.T("файлы · ") : "") + c.At.ToString("HH:mm"),
                Style = (Style)FindResource("Muted"),
                FontSize = 10.5,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Top,
            };
            Grid.SetColumn(time, 1);
            row.Children.Add(time);

            var tile = new Border
            {
                Style = (Style)FindResource("Tile"),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 0, 0, 6),
                Cursor = Cursors.Hand,
                Child = row,
            };

            var item = c;
            tile.MouseEnter += (_, _) =>
            {
                tile.SetResourceReference(Border.BackgroundProperty, "TileBgHover");
                if (item.Image != null) ShowClipPreview(tile, item);
            };
            tile.MouseLeave += (_, _) =>
            {
                tile.SetResourceReference(Border.BackgroundProperty, "TileBg");
                if (item.Image != null) HideClipPreview();
            };
            tile.MouseLeftButtonUp += async (_, _) =>
            {
                HideClipPreview();
                await PasteClipAsync(item);
            };

            if (item.Image != null)
            {
                tile.ToolTip = null;
                var menu = new ContextMenu();
                var askAi = new MenuItem { Header = "Спросить Local AI об этом скриншоте" };
                askAi.Click += (_, _) =>
                {
                    HideClipPreview();
                    _ = AttachClipImageToLocalAiAsync(item);
                };
                var pasteItem = new MenuItem { Header = "Вставить" };
                pasteItem.Click += async (_, _) => { HideClipPreview(); await PasteClipAsync(item); };
                menu.Items.Add(askAi);
                menu.Items.Add(pasteItem);
                tile.ContextMenu = menu;
            }

            ClipList.Children.Add(tile);
        }
        Remeasure();
    }

    private void ShowClipPreview(FrameworkElement target, ClipItem item)
    {
        var full = item.Full();
        if (full == null) return;

        if (_clipPreviewWindow == null)
        {
            _clipPreviewImage = new Image
            {
                MaxWidth = 580,
                MaxHeight = 420,
                Stretch = Stretch.Uniform,
            };
            _clipPreviewMeta = new TextBlock
            {
                Style = (Style)FindResource("Muted"),
                FontSize = 11,
                Margin = new Thickness(2, 6, 2, 0),
            };
            var stack = new StackPanel();
            stack.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10),
                ClipToBounds = true,
                Child = _clipPreviewImage,
            });
            stack.Children.Add(_clipPreviewMeta);
            var frame = new Border
            {
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(10),
                BorderThickness = new Thickness(1),
                Child = stack,
            };
            frame.SetResourceReference(Border.BackgroundProperty, "IslandBg");
            frame.SetResourceReference(Border.BorderBrushProperty, "GlassRim");

            _clipPreviewWindow = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize,
                SizeToContent = SizeToContent.WidthAndHeight,
                ShowInTaskbar = false,
                ShowActivated = false,
                Topmost = true,
                IsHitTestVisible = false,
                Content = frame,
            };
            _clipPreviewWindow.SourceInitialized += (_, _) =>
            {
                var h = new System.Windows.Interop.WindowInteropHelper(_clipPreviewWindow).Handle;
                if (h != IntPtr.Zero)
                {
                    int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
                    Native.SetWindowLong(h, Native.GWL_EXSTYLE, ex | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TRANSPARENT);
                }
            };
            ClipPage.IsVisibleChanged += (_, _) => { if (!ClipPage.IsVisible) HideClipPreview(); };
            Closed += (_, _) => { try { _clipPreviewWindow?.Close(); } catch { } };
        }

        _clipPreviewImage!.Source = full;
        _clipPreviewMeta!.Text = $"{full.PixelWidth} × {full.PixelHeight} px · Клик — вставить · ПКМ — отправить в Local AI";
        _clipPreviewWindow.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var desired = _clipPreviewWindow.DesiredSize;
        double pw = Math.Max(220, Math.Min(610, desired.Width));
        double ph = Math.Max(140, Math.Min(470, desired.Height));

        // Place cleanly beside the Island (never overlapped by the island or covering the clipboard list)
        double dpi = Dpi;
        var islandTopLeft = Island.PointToScreen(new Point(0, 0));
        double ix = islandTopLeft.X / dpi;
        double iy = islandTopLeft.Y / dpi;
        double iw = Island.ActualWidth * UiScale;
        double ih = Island.ActualHeight * UiScale;

        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)islandTopLeft.X, (int)islandTopLeft.Y)).WorkingArea;
        double sLeft = screen.Left / dpi;
        double sTop = screen.Top / dpi;
        double sRight = screen.Right / dpi;
        double sBottom = screen.Bottom / dpi;

        double left;
        double top;
        const double gap = 14;
        if (ix + iw + gap + pw <= sRight - 8)
        {
            left = ix + iw + gap;
            top = Math.Clamp(iy, sTop + 8, Math.Max(sTop + 8, sBottom - ph - 8));
        }
        else if (ix - gap - pw >= sLeft + 8)
        {
            left = ix - gap - pw;
            top = Math.Clamp(iy, sTop + 8, Math.Max(sTop + 8, sBottom - ph - 8));
        }
        else
        {
            left = Math.Clamp(ix + (iw - pw) / 2, sLeft + 8, Math.Max(sLeft + 8, sRight - pw - 8));
            top = Math.Min(iy + ih + gap, Math.Max(sTop + 8, sBottom - ph - 8));
        }

        _clipPreviewWindow.Left = left;
        _clipPreviewWindow.Top = top;
        if (!_clipPreviewWindow.IsVisible) _clipPreviewWindow.Show();
    }

    private void HideClipPreview()
    {
        if (_clipPreviewWindow is { IsVisible: true }) _clipPreviewWindow.Hide();
    }

    private async Task AttachClipImageToLocalAiAsync(ClipItem item)
    {
        var bmp = item.Full();
        if (bmp == null) return;

        _settings.ChatProvider = "local";
        TabChat.IsChecked = true;
        if (_mode != Mode.Expanded) Expand();
        ShowLocalAiChat();

        SetLocalAiStatus("Распознаю текст со скриншота (Windows OCR)…", shortVoiceBadge: "OCR…");
        string ocrText = "";
        try { ocrText = await CaptureService.RecognizeTextAsync(bmp); }
        catch (Exception ex) { Log.Write("local AI clip OCR: " + ex.GetType().Name + ": " + ex.Message); }

        string? base64 = null;
        try { base64 = await Task.Run(() => LocalAiAssistantLogic.EncodeBitmapForVision(bmp)); }
        catch (Exception ex) { Log.Write("local AI clip encode: " + ex.GetType().Name + ": " + ex.Message); }

        _localAiPendingScreen = new LocalAiScreenContext(base64, "image/jpeg", ocrText, "", "скриншот из буфера");
        _localAiPendingPreview = bmp;
        if (_localAiAttachmentThumb != null) _localAiAttachmentThumb.Source = bmp;
        if (_localAiAttachmentLabel != null)
        {
            var ocrNote = string.IsNullOrWhiteSpace(ocrText) ? "" : $" · OCR {ocrText.Length} симв.";
            _localAiAttachmentLabel.Text = $"Прикреплён скриншот из буфера ({bmp.PixelWidth}×{bmp.PixelHeight}){ocrNote}";
        }
        if (_localAiAttachmentBar != null) _localAiAttachmentBar.Visibility = Visibility.Visible;
        SetLocalAiStatus("Скриншот из буфера прикреплён — введите вопрос или нажмите быструю кнопку.", shortVoiceBadge: "");
        _localAiInput?.Focus();
    }

    private void RenderNotesEnhanced()
    {
        NotesList.Children.Clear();

        // Compact toolbar: Sticky/List mode + color dots for new note + search filter
        var toolbar = new DockPanel { Margin = new Thickness(0, 8, 0, 8) };

        var modePanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var stickyBtn = new Button
        {
            Style = (Style)FindResource(_settings.NotesStickyView ? "AccentPill" : "GhostPill"),
            Content = "Стикеры",
            FontSize = 11.5,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 4, 0),
        };
        stickyBtn.Click += (_, _) =>
        {
            if (_settings.NotesStickyView) return;
            _settings.NotesStickyView = true;
            _settings.Save();
            RenderNotesEnhanced();
        };
        var listBtn = new Button
        {
            Style = (Style)FindResource(!_settings.NotesStickyView ? "AccentPill" : "GhostPill"),
            Content = "Список",
            FontSize = 11.5,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 10, 0),
        };
        listBtn.Click += (_, _) =>
        {
            if (!_settings.NotesStickyView) return;
            _settings.NotesStickyView = false;
            _settings.Save();
            RenderNotesEnhanced();
        };
        modePanel.Children.Add(stickyBtn);
        modePanel.Children.Add(listBtn);

        // Color picker dots for newly typed notes
        foreach (var color in StickyPalette)
        {
            var c = color;
            bool selected = string.Equals(_newNoteColor, c.Id, StringComparison.OrdinalIgnoreCase);
            var dot = new Border
            {
                Width = selected ? 15 : 12,
                Height = selected ? 15 : 12,
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(c.Accent),
                BorderBrush = selected ? Brushes.White : Brushes.Transparent,
                BorderThickness = new Thickness(selected ? 1.5 : 0),
                Margin = new Thickness(0, 0, 5, 0),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = $"Цвет новой заметки: {c.Label}",
            };
            dot.MouseLeftButtonUp += (_, _) =>
            {
                _newNoteColor = c.Id;
                RenderNotesEnhanced();
            };
            modePanel.Children.Add(dot);
        }
        DockPanel.SetDock(modePanel, Dock.Left);
        toolbar.Children.Add(modePanel);

        var searchWrap = new Grid { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var searchBox = new TextBox
        {
            Style = (Style)FindResource("SoftBox"),
            Height = 26,
            FontSize = 11.5,
            Padding = new Thickness(8, 3, 22, 3),
            Text = _notesSearchQuery,
            ToolTip = "Фильтр по заметкам",
        };
        var searchHint = new TextBlock
        {
            Text = "Поиск…",
            Style = (Style)FindResource("Muted"),
            FontSize = 11.5,
            Margin = new Thickness(9, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Visibility = string.IsNullOrEmpty(_notesSearchQuery) ? Visibility.Visible : Visibility.Collapsed,
        };
        searchBox.TextChanged += (_, _) =>
        {
            _notesSearchQuery = searchBox.Text;
            searchHint.Visibility = string.IsNullOrEmpty(_notesSearchQuery) ? Visibility.Visible : Visibility.Collapsed;
            RenderNotesCardsOnly();
        };
        searchWrap.Children.Add(searchBox);
        searchWrap.Children.Add(searchHint);
        toolbar.Children.Add(searchWrap);
        NotesList.Children.Add(toolbar);

        _notesCardsHost = new StackPanel();
        NotesList.Children.Add(_notesCardsHost);
        RenderNotesCardsOnly();
        Remeasure();
    }

    private StackPanel? _notesCardsHost;

    private void RenderNotesCardsOnly()
    {
        if (_notesCardsHost == null) return;
        _notesCardsHost.Children.Clear();

        var q = _notesSearchQuery.Trim();
        var filtered = NotesStore.Notes
            .Select((note, idx) => (Note: note, Index: idx))
            .Where(x => q.Length == 0 || x.Note.Text.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Note.Pinned)
            .ThenBy(x => x.Index)
            .ToList();

        if (filtered.Count == 0)
        {
            _notesCardsHost.Children.Add(new TextBlock
            {
                Text = q.Length > 0 ? "По запросу ничего не найдено" : L.T("Пока пусто — напишите мысль выше"),
                Style = (Style)FindResource("Muted"),
                Margin = new Thickness(4, 4, 0, 6),
            });
            Remeasure();
            return;
        }

        if (_settings.NotesStickyView)
        {
            var grid = new UniformGrid { Columns = 2 };
            foreach (var (note, idx) in filtered)
            {
                var card = BuildNoteCard(note, idx, sticky: true);
                grid.Children.Add(card);
            }
            _notesCardsHost.Children.Add(grid);
        }
        else
        {
            foreach (var (note, idx) in filtered)
                _notesCardsHost.Children.Add(BuildNoteCard(note, idx, sticky: false));
        }
        Remeasure();
    }

    private Border BuildNoteCard(Note note, int index, bool sticky)
    {
        var palette = ResolveStickyColor(note, index);
        var accentBrush = new SolidColorBrush(palette.Accent);
        accentBrush.Freeze();
        var fillBrush = new SolidColorBrush(_settings.DarkTheme ? palette.DarkFill : palette.LightFill);
        fillBrush.Freeze();
        var borderBrush = new SolidColorBrush(Color.FromArgb(0x55, palette.Accent.R, palette.Accent.G, palette.Accent.B));
        borderBrush.Freeze();

        var root = new DockPanel();

        // Top colored sticky strip
        var topStrip = new Border
        {
            Height = sticky ? 3.5 : 2,
            CornerRadius = new CornerRadius(2),
            Background = accentBrush,
            Margin = new Thickness(0, 0, 0, 6),
        };
        DockPanel.SetDock(topStrip, Dock.Top);
        root.Children.Add(topStrip);

        // Header: date/pin + action buttons
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var pinBtn = new Button
        {
            Style = (Style)FindResource("IconButton"),
            Content = "\uE718",
            Width = 24,
            Height = 24,
            FontSize = 10.5,
            ToolTip = note.Pinned ? "Открепить" : "Закрепить сверху",
        };
        if (note.Pinned) pinBtn.Foreground = accentBrush;
        pinBtn.Click += (_, _) =>
        {
            note.Pinned = !note.Pinned;
            NotesStore.Save();
            RenderNotesCardsOnly();
        };

        var colorDot = new Border
        {
            Width = 10,
            Height = 10,
            CornerRadius = new CornerRadius(5),
            Background = accentBrush,
            Margin = new Thickness(4, 0, 4, 0),
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Сменить цвет стикера",
        };
        colorDot.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            note.Color = NextStickyColor(note.Color, index);
            NotesStore.Save();
            RenderNotesCardsOnly();
        };

        var editBtn = new Button
        {
            Style = (Style)FindResource("IconButton"),
            Content = "\uE70F",
            Width = 24,
            Height = 24,
            FontSize = 10.5,
            ToolTip = "Редактировать",
        };
        editBtn.Click += (_, _) =>
        {
            _editingNote = ReferenceEquals(_editingNote, note) ? null : note;
            RenderNotesCardsOnly();
        };

        var copyBtn = new Views.CopyButton(null)
        {
            Style = (Style)FindResource("IconButton"),
            Width = 24,
            Height = 24,
            FontSize = 10.5,
            ToolTip = L.T("Скопировать"),
            Text = () => note.Text,
        };

        var delBtn = new Button
        {
            Style = (Style)FindResource("IconButton"),
            Content = "\uE74D",
            Width = 24,
            Height = 24,
            FontSize = 10.5,
            ToolTip = L.T("Удалить"),
        };
        delBtn.Click += (_, _) =>
        {
            if (ReferenceEquals(_editingNote, note)) _editingNote = null;
            NotesStore.Notes.Remove(note);
            _openNotes.Remove(note);
            NotesStore.Save();
            RenderNotesCardsOnly();
        };

        buttons.Children.Add(pinBtn);
        buttons.Children.Add(colorDot);
        buttons.Children.Add(editBtn);
        buttons.Children.Add(copyBtn);
        buttons.Children.Add(delBtn);
        DockPanel.SetDock(buttons, Dock.Right);
        header.Children.Add(buttons);

        var dateLabel = new TextBlock
        {
            Text = note.Created.ToString("d MMM, HH:mm", Loc.Culture),
            Style = (Style)FindResource("Muted"),
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        header.Children.Add(dateLabel);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        if (ReferenceEquals(_editingNote, note))
        {
            var editorStack = new StackPanel();
            var editBox = new TextBox
            {
                Style = (Style)FindResource("SoftBox"),
                Text = note.Text,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 62,
                MaxHeight = 160,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontSize = 12.5,
            };
            var editActions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            var saveBtn = new Button
            {
                Style = (Style)FindResource("AccentPill"),
                Content = "Сохранить",
                FontSize = 11,
                Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(0, 0, 5, 0),
            };
            saveBtn.Click += (_, _) =>
            {
                var updated = editBox.Text.Trim();
                if (updated.Length > 0)
                {
                    note.Text = updated;
                    NotesStore.Save();
                }
                _editingNote = null;
                RenderNotesCardsOnly();
            };
            var cancelBtn = new Button
            {
                Style = (Style)FindResource("GhostPill"),
                Content = "Отмена",
                FontSize = 11,
                Padding = new Thickness(9, 3, 9, 3),
            };
            cancelBtn.Click += (_, _) =>
            {
                _editingNote = null;
                RenderNotesCardsOnly();
            };
            editActions.Children.Add(saveBtn);
            editActions.Children.Add(cancelBtn);
            editorStack.Children.Add(editBox);
            editorStack.Children.Add(editActions);
            root.Children.Add(editorStack);
        }
        else
        {
            bool open = _openNotes.Contains(note);
            var textBlock = new TextBlock
            {
                Text = note.Text,
                TextWrapping = TextWrapping.Wrap,
                FontSize = sticky ? 12.5 : 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Cursor = Cursors.Hand,
            };
            if (!open) textBlock.MaxHeight = sticky ? 110 : 76;
            textBlock.MouseLeftButtonUp += (_, _) =>
            {
                if (!_openNotes.Remove(note)) _openNotes.Add(note);
                RenderNotesCardsOnly();
            };
            root.Children.Add(textBlock);
        }

        return new Border
        {
            CornerRadius = new CornerRadius(14),
            Background = sticky ? fillBrush : (Brush)FindResource("TileBg"),
            BorderBrush = sticky ? borderBrush : (Brush)FindResource("TileStroke"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 8, 9),
            Margin = sticky ? new Thickness(3, 0, 3, 6) : new Thickness(0, 0, 0, 6),
            VerticalAlignment = sticky ? VerticalAlignment.Stretch : VerticalAlignment.Top,
            Child = root,
        };
    }

    // =========================================================================
    //  COLLAPSIBLE MONTH CALENDAR (day-by-day view, folded when not needed)
    // =========================================================================

    private void RenderCalendarEnhanced()
    {
        EventsList.Children.Clear();

        // Toggle row: expand / collapse month grid
        var toggleRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var toggleBtn = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = _settings.CalendarMonthExpanded ? "Свернуть календарь ▴" : "Календарь по дням ▾",
            FontSize = 11.5,
            Padding = new Thickness(10, 4, 10, 4),
        };
        toggleBtn.Click += (_, _) =>
        {
            _settings.CalendarMonthExpanded = !_settings.CalendarMonthExpanded;
            _settings.Save();
            RenderCalendarEnhanced();
        };
        DockPanel.SetDock(toggleBtn, Dock.Left);
        toggleRow.Children.Add(toggleBtn);

        if (_settings.CalendarMonthExpanded)
        {
            var todayBtn = new Button
            {
                Style = (Style)FindResource("GhostPill"),
                Content = "Сегодня",
                FontSize = 11.5,
                Padding = new Thickness(9, 4, 9, 4),
            };
            todayBtn.Click += (_, _) =>
            {
                _calendarSelectedDay = DateTime.Today;
                _calendarMonth = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
                RenderCalendarEnhanced();
            };
            DockPanel.SetDock(todayBtn, Dock.Right);
            toggleRow.Children.Add(todayBtn);
        }
        EventsList.Children.Add(toggleRow);

        if (_settings.CalendarMonthExpanded)
        {
            EventsList.Children.Add(BuildMonthCalendarPanel());
        }
        else
        {
            var events = _calendar.Upcoming(7);
            foreach (var e in events.Take(8))
                EventsList.Children.Add(BuildCalendarEventRow(e, showDate: true));
            if (events.Count == 0)
                EventsList.Children.Add(new TextBlock { Text = L.T("На неделю ничего не запланировано"), Style = (Style)FindResource("Muted") });
        }

        IcsStatus.Text = _calendar.Error != null
            ? L.T("Не удалось загрузить календарь: ") + _calendar.Error
            : _settings.CalendarIcs.Length > 0 ? L.T("Календарь подключён, обновляется каждые 15 минут.")
            : L.T("Google Календарь → Настройки календаря → «Секретный адрес в формате iCal».");
        Remeasure();
    }

    private UIElement BuildMonthCalendarPanel()
    {
        var panel = new StackPanel();

        // Month navigation: < Декабрь 2026 >
        var nav = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var prevBtn = new Button { Style = (Style)FindResource("IconButton"), Content = "\uE76B", Width = 28, Height = 28, FontSize = 11, ToolTip = "Предыдущий месяц" };
        prevBtn.Click += (_, _) =>
        {
            _calendarMonth = _calendarMonth.AddMonths(-1);
            RenderCalendarEnhanced();
        };
        var nextBtn = new Button { Style = (Style)FindResource("IconButton"), Content = "\uE76C", Width = 28, Height = 28, FontSize = 11, ToolTip = "Следующий месяц" };
        nextBtn.Click += (_, _) =>
        {
            _calendarMonth = _calendarMonth.AddMonths(1);
            RenderCalendarEnhanced();
        };
        var monthTitle = _calendarMonth.ToString("MMMM yyyy", Loc.Culture);
        if (monthTitle.Length > 0) monthTitle = char.ToUpper(monthTitle[0], Loc.Culture) + monthTitle[1..];
        var titleBlock = new TextBlock
        {
            Text = monthTitle,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(prevBtn, Dock.Left);
        DockPanel.SetDock(nextBtn, Dock.Right);
        nav.Children.Add(prevBtn);
        nav.Children.Add(nextBtn);
        nav.Children.Add(titleBlock);
        panel.Children.Add(nav);

        // Weekday headers (Mon..Sun)
        var weekHeader = new UniformGrid { Columns = 7, Margin = new Thickness(0, 0, 0, 4) };
        foreach (var dayName in new[] { "Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс" })
        {
            weekHeader.Children.Add(new TextBlock
            {
                Text = dayName,
                Style = (Style)FindResource("Muted"),
                FontSize = 10.5,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
        }
        panel.Children.Add(weekHeader);

        // Compute Monday-based grid range covering this month
        var firstOfMonth = new DateTime(_calendarMonth.Year, _calendarMonth.Month, 1);
        int offset = ((int)firstOfMonth.DayOfWeek + 6) % 7; // Mon=0 .. Sun=6
        var gridStart = firstOfMonth.AddDays(-offset);
        int daysInMonth = DateTime.DaysInMonth(_calendarMonth.Year, _calendarMonth.Month);
        int totalCells = ((offset + daysInMonth + 6) / 7) * 7;
        var gridEnd = gridStart.AddDays(totalCells);

        var monthEvents = _calendar.EventsInRange(gridStart, gridEnd);
        var daysWithEvents = monthEvents.Select(e => e.Start.Date).ToHashSet();

        var grid = new UniformGrid { Columns = 7 };
        var accent = (Brush)FindResource("Accent");
        var chipBg = (Brush)FindResource("ChipBg");

        for (int i = 0; i < totalCells; i++)
        {
            var day = gridStart.AddDays(i);
            bool inMonth = day.Month == _calendarMonth.Month;
            bool isToday = day.Date == DateTime.Today;
            bool isSelected = day.Date == _calendarSelectedDay.Date;
            bool hasEvents = daysWithEvents.Contains(day.Date);

            var cellStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            cellStack.Children.Add(new TextBlock
            {
                Text = day.Day.ToString(),
                FontSize = 12,
                FontWeight = isToday || isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                Opacity = inMonth ? 1.0 : 0.35,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            cellStack.Children.Add(new Border
            {
                Width = 4,
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = hasEvents ? accent : Brushes.Transparent,
                Margin = new Thickness(0, 2, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
            });

            var cell = new Border
            {
                Height = 32,
                Margin = new Thickness(2),
                CornerRadius = new CornerRadius(9),
                Cursor = Cursors.Hand,
                Background = isToday ? accent : isSelected ? chipBg : Brushes.Transparent,
                BorderBrush = isSelected && !isToday ? accent : Brushes.Transparent,
                BorderThickness = new Thickness(isSelected ? 1.2 : 0),
                Child = cellStack,
            };
            var picked = day;
            cell.MouseLeftButtonUp += (_, _) =>
            {
                _calendarSelectedDay = picked;
                if (picked.Month != _calendarMonth.Month)
                    _calendarMonth = new DateTime(picked.Year, picked.Month, 1);
                RenderCalendarEnhanced();
            };
            grid.Children.Add(cell);
        }
        panel.Children.Add(grid);

        // Selected day agenda below the grid
        var sep = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 6), Opacity = 0.2 };
        sep.SetResourceReference(Border.BackgroundProperty, "Fg");
        panel.Children.Add(sep);

        var dayHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var addForDayBtn = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = "+ Напомнить",
            FontSize = 11,
            Padding = new Thickness(8, 2, 8, 2),
            ToolTip = "Подставить выбранную дату в поле напоминания ниже",
        };
        addForDayBtn.Click += (_, _) =>
        {
            ReminderWhenBox.Text = _calendarSelectedDay.ToString("dd.MM") + " 10:00";
            ReminderTitleBox.Focus();
        };
        DockPanel.SetDock(addForDayBtn, Dock.Right);
        dayHeader.Children.Add(addForDayBtn);

        dayHeader.Children.Add(new TextBlock
        {
            Text = _calendarSelectedDay.ToString("d MMMM, dddd", Loc.Culture),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        panel.Children.Add(dayHeader);

        var dayEvents = _calendar.EventsInRange(_calendarSelectedDay.Date, _calendarSelectedDay.Date.AddDays(1));
        if (dayEvents.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "На этот день ничего не запланировано",
                Style = (Style)FindResource("Muted"),
                FontSize = 12,
                Margin = new Thickness(0, 2, 0, 2),
            });
        }
        else
        {
            foreach (var e in dayEvents)
                panel.Children.Add(BuildCalendarEventRow(e, showDate: false));
        }

        return panel;
    }

    private UIElement BuildCalendarEventRow(CalendarService.Event e, bool showDate)
    {
        var when = showDate
            ? (e.Start.Date == DateTime.Today ? L.T("Сегодня") : e.Start.Date == DateTime.Today.AddDays(1) ? L.T("Завтра") : e.Start.ToString("ddd d MMM", Loc.Culture))
            : "";
        var timeText = e.AllDay
            ? (showDate ? when : "Весь день")
            : (showDate ? $"{when} {e.Start:HH:mm}" : e.Start.ToString("HH:mm"));

        var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(showDate ? 110 : 68) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        row.Children.Add(new TextBlock
        {
            Text = timeText,
            Style = (Style)FindResource("Muted"),
            VerticalAlignment = VerticalAlignment.Center,
        });

        var title = new TextBlock
        {
            Text = (e.IsReminder ? "🔔 " : "") + e.Title,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (!string.IsNullOrWhiteSpace(e.Link))
        {
            title.Cursor = Cursors.Hand;
            title.ToolTip = "Открыть ссылку встречи: " + e.Link;
            var link = e.Link;
            title.MouseLeftButtonUp += (_, _) => SafeShell.OpenUrl(link);
        }
        Grid.SetColumn(title, 1);
        row.Children.Add(title);

        if (e.IsReminder)
        {
            var del = new Button { Style = (Style)FindResource("IconButton"), Content = "\uE74D", Width = 26, Height = 26, FontSize = 11 };
            var ev = e;
            del.Click += (_, _) =>
            {
                int at = _settings.Reminders.FindIndex(r => r.Title == ev.Title && r.When == ev.Start);
                if (at >= 0) _settings.Reminders.RemoveAt(at);
                _settings.Save();
                RenderCalendarEnhanced();
            };
            Grid.SetColumn(del, 2);
            row.Children.Add(del);
        }
        return row;
    }

    // =========================================================================
    //  ENHANCED DESKTOP NOTE WIDGET (sticky colors, no white scrollbar, pager)
    // =========================================================================

    private Action NotesWidgetEnhanced(Grid body)
    {
        var size = _buildSize;
        Action? newNote = null;
        Action<int>? stepNote = null;
        Action? cycleColor = null;
        string shown = "-";
        var accentBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xD6, 0x0A));
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        if (size == WidgetSize.Large) root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.Children.Add(root);

        // Top thin colored sticky-note bar
        var topBar = new Border
        {
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            Background = accentBrush,
            Margin = new Thickness(0, 0, 0, 6),
        };
        root.Children.Add(topBar);

        // Header: color dot + "Заметка" + pager (‹ 1/N ›) + "+" button
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
        var rightControls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var prevBtn = WKey(Glyph("\uE76B", 9.5, Dim), Solid(0xFF, 0xFF, 0xFF, 0x16), null, () => stepNote?.Invoke(-1), 22, 22, 11, name: "Предыдущая заметка");
        prevBtn.Margin = new Thickness(0, 0, 3, 0);
        var pageText = W("", 10.5, null, Dim);
        pageText.VerticalAlignment = VerticalAlignment.Center;
        pageText.Margin = new Thickness(2, 0, 2, 0);
        var nextBtn = WKey(Glyph("\uE76C", 9.5, Dim), Solid(0xFF, 0xFF, 0xFF, 0x16), null, () => stepNote?.Invoke(1), 22, 22, 11, name: "Следующая заметка");
        nextBtn.Margin = new Thickness(3, 0, 5, 0);
        rightControls.Children.Add(prevBtn);
        rightControls.Children.Add(pageText);
        rightControls.Children.Add(nextBtn);

        if (size != WidgetSize.Small)
        {
            var add = WKey(Glyph("\uE710", 11, accentBrush), Solid(0xFF, 0xD6, 0x0A, 0x24), null, () => newNote?.Invoke(), 24, 24, 12, name: L.T("Новая заметка"));
            rightControls.Children.Add(add);
        }
        DockPanel.SetDock(rightControls, Dock.Right);
        head.Children.Add(rightControls);

        var leftHead = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var colorDot = new Border
        {
            Width = 9,
            Height = 9,
            CornerRadius = new CornerRadius(5),
            Background = accentBrush,
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Сменить цвет стикера",
        };
        colorDot.MouseLeftButtonDown += (_, e) =>
        {
            if (_widgetsEditing) return;
            e.Handled = true;
            cycleColor?.Invoke();
        };
        var title = W(L.T("Заметка"), 12.5, FontWeights.SemiBold, accentBrush);
        title.VerticalAlignment = VerticalAlignment.Center;
        leftHead.Children.Add(colorDot);
        leftHead.Children.Add(title);
        head.Children.Add(leftHead);
        Grid.SetRow(head, 1);
        root.Children.Add(head);

        // Clean borderless TextBox with HIDDEN scrollbar (still scrolls smoothly via mouse wheel!)
        var box = new TextBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            SelectionBrush = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xD6, 0x0A)),
            FontSize = size == WidgetSize.Small ? 14 : 13.5,
            FontWeight = size == WidgetSize.Small ? FontWeights.SemiBold : FontWeights.Normal,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            AcceptsTab = false,
            Padding = new Thickness(0),
            Margin = new Thickness(-2, 0, 0, 0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Cursor = Cursors.IBeam,
        };
        System.Windows.Automation.AutomationProperties.SetName(box, L.T("Текст заметки"));
        var hint = W(L.T("Нажмите и пишите — сохранится само"), size == WidgetSize.Small ? 12.5 : 13, null, Dim);
        hint.TextWrapping = TextWrapping.Wrap;
        hint.IsHitTestVisible = false;
        hint.VerticalAlignment = VerticalAlignment.Top;
        var page = new Grid { Children = { box, hint } };
        Grid.SetRow(page, 2);
        root.Children.Add(page);

        StackPanel? others = null;
        if (size == WidgetSize.Large)
        {
            others = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            Grid.SetRow(others, 3);
            root.Children.Add(others);
        }

        List<Note> OrderedNotes() => NotesStore.Notes
            .Select((n, idx) => (Note: n, Index: idx))
            .OrderByDescending(x => x.Note.Pinned)
            .ThenBy(x => x.Index)
            .Select(x => x.Note)
            .ToList();

        Note? current = StickyNote.Current(NotesStore.Notes, _settings.StickyNote);
        bool editing = false, filling = false;
        var save = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };

        void Commit()
        {
            save.Stop();
            current = StickyNote.Commit(NotesStore.Notes, current, box.Text, DateTime.Now);
            if (current != null && string.IsNullOrWhiteSpace(current.Color))
                current.Color = _newNoteColor;
            _settings.StickyNote = current?.Created;
            NotesStore.Save();
            if (!Settings.ReadOnly) _settings.Save();
        }
        save.Tick += (_, _) => Commit();

        box.TextChanged += (_, _) =>
        {
            hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (filling) return;
            save.Stop();
            save.Start();
        };

        Views.DesktopWidgetWindow? Host() => Window.GetWindow(body) as Views.DesktopWidgetWindow;
        box.PreviewMouseLeftButtonDown += (_, _) =>
        {
            if (_widgetsEditing || editing) return;
            if (Host() is { } h)
            {
                editing = true;
                h.Raised = true;
                Dispatcher.BeginInvoke(() => { box.Focus(); Keyboard.Focus(box); }, System.Windows.Threading.DispatcherPriority.Input);
            }
        };

        void StopEditing()
        {
            if (!editing) return;
            editing = false;
            if (save.IsEnabled) Commit();
            if (Host() is { } h && !_openWidgets.ContainsKey(h.Id)) h.Raised = false;
            Keyboard.ClearFocus();
            Refresh(force: true);
        }

        body.Loaded += (_, _) =>
        {
            if (Host() is not { } h) return;
            h.Deactivated += (_, _) => StopEditing();
            h.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && editing) { e.Handled = true; StopEditing(); } };
        };

        void NewNote()
        {
            if (save.IsEnabled) Commit();
            current = null;
            _settings.StickyNote = null;
            filling = true;
            box.Text = "";
            filling = false;
            hint.Visibility = Visibility.Visible;
            if (Host() is { } h && !_widgetsEditing)
            {
                editing = true;
                h.Raised = true;
                Dispatcher.BeginInvoke(() => { box.Focus(); Keyboard.Focus(box); }, System.Windows.Threading.DispatcherPriority.Input);
            }
        }

        void Pick(Note n)
        {
            if (save.IsEnabled) Commit();
            current = n;
            _settings.StickyNote = n.Created;
            if (!Settings.ReadOnly) _settings.Save();
            Refresh(force: true);
        }

        void Step(int delta)
        {
            var ordered = OrderedNotes();
            if (ordered.Count <= 1) return;
            int idx = current != null ? ordered.IndexOf(current) : 0;
            if (idx < 0) idx = 0;
            int nextIdx = (idx + delta + ordered.Count) % ordered.Count;
            Pick(ordered[nextIdx]);
        }

        void CycleNoteColor()
        {
            if (current == null) return;
            int idx = Math.Max(0, NotesStore.Notes.IndexOf(current));
            current.Color = NextStickyColor(current.Color, idx);
            NotesStore.Save();
            Refresh(force: true);
        }

        newNote = NewNote;
        stepNote = Step;
        cycleColor = CycleNoteColor;

        void Refresh(bool force = false)
        {
            if (editing && !force) return;
            var ordered = OrderedNotes();
            if (current != null && !ordered.Contains(current))
                current = ordered.FirstOrDefault();
            current ??= StickyNote.Current(NotesStore.Notes, _settings.StickyNote) ?? ordered.FirstOrDefault();

            var activeIdx = current != null ? Math.Max(0, ordered.IndexOf(current)) : 0;
            var pal = current != null ? ResolveStickyColor(current, activeIdx) : StickyPalette[0];
            var activeAccent = new SolidColorBrush(pal.Accent);
            activeAccent.Freeze();
            topBar.Background = activeAccent;
            colorDot.Background = activeAccent;
            title.Foreground = activeAccent;
            title.Text = current is { Pinned: true } ? "📌 " + L.T("Заметка") : L.T("Заметка");

            bool multi = ordered.Count > 1;
            prevBtn.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
            nextBtn.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
            pageText.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
            if (multi) pageText.Text = $"{activeIdx + 1}/{ordered.Count}";

            var text = current?.Text ?? "";
            if (text != box.Text)
            {
                filling = true;
                box.Text = text;
                filling = false;
            }
            hint.Visibility = text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (others == null) return;
            var rest = ordered.Where(n => n != current).Take(4).ToList();
            var key = string.Join("\n", rest.Select(n => $"{n.Created.Ticks}|{n.Color}|{n.Pinned}|{n.Text}"));
            if (key == shown && !force) return;
            shown = key;
            others.Children.Clear();
            if (rest.Count == 0) return;

            others.Children.Add(new Border { Height = 1, Background = Solid(0xFF, 0xFF, 0xFF, 0x22), Margin = new Thickness(0, 0, 0, 6) });
            for (int i = 0; i < rest.Count; i++)
            {
                var note = rest[i];
                var nPal = ResolveStickyColor(note, i + 1);
                var dot = new Border
                {
                    Width = 7,
                    Height = 7,
                    CornerRadius = new CornerRadius(3.5),
                    Background = new SolidColorBrush(nPal.Accent),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 6, 0),
                };
                var line = W((note.Pinned ? "📌 " : "") + StickyNote.Title(note.Text, 38), 12, FontWeights.SemiBold);
                line.TextTrimming = TextTrimming.CharacterEllipsis;
                var when = W(note.Created.ToString("d MMM", Loc.Culture), 10.5, null, Dim);
                when.Margin = new Thickness(8, 0, 0, 0);
                var row = new DockPanel { Background = Brushes.Transparent, Cursor = Cursors.Hand, Margin = new Thickness(0, 0, 0, 4) };
                DockPanel.SetDock(dot, Dock.Left);
                DockPanel.SetDock(when, Dock.Right);
                row.Children.Add(dot);
                row.Children.Add(when);
                row.Children.Add(line);
                row.MouseLeftButtonDown += (_, e) => { if (_widgetsEditing) return; e.Handled = true; Pick(note); };
                others.Children.Add(row);
            }
        }

        return () =>
        {
            box.IsHitTestVisible = !_widgetsEditing;
            Refresh();
        };
    }
}
