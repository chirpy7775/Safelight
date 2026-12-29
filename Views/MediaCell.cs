using Safelight.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using static Safelight.Core.Loc;

namespace Safelight.Views;

/// <summary>One tile of the grid, or one line of the list. Reused for different items while scrolling.
/// Hundreds of them are on the screen and move with every turn of the wheel, so a tile is a grey box with a picture,
/// and everything else is made when it is needed for the first time. It is not a control itself:
/// the system asks a control written in C# several questions each time it is moved.</summary>
sealed class MediaCell
{
    public readonly UserControl Root = new() { IsTabStop = false, CanDrag = true };
    readonly Grid _all = new() { Background = White(0) };
    // Only the ground takes the mouse. If the parts did, two clicks on different ones, or on one that has just changed, would not be a double click
    readonly Border _box = new() { IsHitTestVisible = false }, _picture = new() { Opacity = 0 };
    readonly ImageBrush _brush = new() { Stretch = Stretch.UniformToFill };
    readonly ToolTip _tip = new();
    readonly bool _line, _plain;
    double _caption;   // the height of the name under a tile
    readonly TextBlock? _name;
    readonly TextBlock[] _more = [];   // date, type and size in the list
    FontIcon? _icon, _heart;
    Border? _badge, _hover, _frame;
    CheckBox? _check;
    bool _large;       // the name, as it is for a folder

    Rect _at = new(0, 0, 0, 0);
    ThumbSize _size;
    CancellationTokenSource? _cts;
    bool _shown, _asked, _ahead, _over, _selected, _current, _resting;

    public MediaItem? Item { get; private set; }
    public int Index { get; set; }
    /// <summary>Of the layout this tile has its place from.</summary>
    public int Version { get; set; }
    /// <summary>The mouse is here. It is shown when there is time for it.</summary>
    public bool Over { get; set; }
    public event Action<MediaCell, bool>? Checked;

    /// <param name="line">A line of the list, not a tile.</param>
    /// <param name="names">Under the tiles. A line always has one.</param>
    /// <param name="plain">Without the box for selecting.</param>
    public MediaCell(bool line, bool names, bool plain)
    {
        (_line, _plain) = (line, plain);
        _picture.Background = _brush;
        _box.Child = _picture;
        _box.Style = Blank;
        _box.CornerRadius = new(line ? 3 : 6);
        _box.Margin = line ? new(2, 4, 6, 4) : Above(0);
        _all.Children.Add(_box);
        if (line)
        {
            SetColumns(_all, 1000);
            Grid.SetColumn(_box, 1);
            _name = new()
            {
                IsHitTestVisible = false,
                FontSize = 13,
                Margin = new(4, 0, 30, 0),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(_name, 2);
            _more = [new() { IsHitTestVisible = false }, new() { IsHitTestVisible = false }, new() { IsHitTestVisible = false }];
            for (var i = 0; i < 3; i++)
            {
                _more[i].Style = App.Look("Label");
                _more[i].VerticalAlignment = VerticalAlignment.Center;
                _more[i].TextTrimming = TextTrimming.CharacterEllipsis;
                Grid.SetColumn(_more[i], 3 + i);
                _all.Children.Add(_more[i]);
            }
            _more[2].HorizontalAlignment = HorizontalAlignment.Right;
            _more[2].Margin = new(0, 0, 12, 0);
        }
        else if (names)
            _name = new()
            {
                IsHitTestVisible = false,
                FontSize = 12,
                Margin = new(4, 0, 4, 0),
                Padding = new(0, 6, 0, 0),
                VerticalAlignment = VerticalAlignment.Bottom,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
        if (_name != null)
            _all.Children.Add(_name);
        Root.Content = _all;
        ToolTipService.SetToolTip(Root, _tip);
    }

    static SolidColorBrush White(byte alpha) => new(Windows.UI.Color.FromArgb(alpha, 255, 255, 255));
    static readonly Style Blank = App.Look("Blank"), Tile = App.Look("Tile"), Chosen = App.Look("SelectedFrame"), Focused = App.Look("CurrentFrame"),
        LineHover = App.Look("LineHover"), LineSelected = App.Look("LineSelected");

    const double HeartEdge = 8, BadgeEdge = 6;
    /// <summary>The margin of what is on the picture of a tile, above the name.</summary>
    Thickness Above(double m) => new(m, m, m, m + _caption);

    T Add<T>(T e, int column = 0, int span = 1) where T : FrameworkElement
    {
        if (_line)
        {
            Grid.SetColumn(e, column);
            Grid.SetColumnSpan(e, span);
        }
        _all.Children.Add(e);
        return e;
    }

    static void See(UIElement? e, bool on)
    {
        if (e != null)
            e.Opacity = on ? 1 : 0;
    }

    /// <summary>The columns of the list: the check box, the picture, the name, the date, the type and the size. In a narrow window some go away, the name stays.</summary>
    public static void SetColumns(Grid g, double width)
    {
        Span<double> want = [32, 44, -1, width < 420 ? 0 : 140, width < 620 ? 0 : 72, width < 520 ? 0 : 92];
        while (g.ColumnDefinitions.Count < want.Length)
            g.ColumnDefinitions.Add(new());
        for (var i = 0; i < want.Length; i++)
        {
            GridLength w = want[i] < 0 ? new(1, GridUnitType.Star) : new(want[i]);
            if (g.ColumnDefinitions[i].Width != w)
                g.ColumnDefinitions[i].Width = w;
        }
    }

    // ---- place ----

    /// <param name="caption">The part of the height that the name takes.</param>
    public void Place(Rect r, double caption)
    {
        _resting = false;
        if (!_line && caption != _caption)
            Leave(caption);
        if (r.X != _at.X)
            Canvas.SetLeft(Root, r.X);
        if (r.Y != _at.Y)
            Canvas.SetTop(Root, r.Y);
        if (r.Height != _at.Height)
            Root.Height = r.Height;
        if (r.Width != _at.Width)
        {
            Root.Width = r.Width;
            if (_line)
                SetColumns(_all, r.Width);
        }
        _at = r;
        if (Item?.IsFolder == true)
            FolderSize();
    }

    /// <summary>The place for the name: everything else is above it.</summary>
    void Leave(double caption)
    {
        _caption = caption;
        if (_name != null)
            _name.Height = caption;
        _box.Margin = Above(0);
        foreach (var e in new FrameworkElement?[] { _icon, _hover, _frame })
            if (e != null)
                e.Margin = Above(0);
        if (_heart != null)
            _heart.Margin = Above(HeartEdge);
        if (_badge != null)
            _badge.Margin = Above(BadgeEdge);
    }

    /// <summary>A folder has no picture, so its name is what is looked for.</summary>
    void NameSize(bool large)
    {
        if (_name == null || _line || _large == large)
            return;
        _large = large;
        _name.FontSize = large ? 14 : 12;
        _name.TextWrapping = large ? TextWrapping.Wrap : TextWrapping.NoWrap;
        _name.MaxLines = large ? 2 : 1;
    }

    /// <summary>Not needed now, until the next use.</summary>
    public void Rest()
    {
        if (_resting)
            return;
        Clear();
        _brush.ImageSource = null;
        AutomationProperties.SetName(Root, "");
        Place(new(_at.X, -5000, _at.Width, _at.Height), _caption);
        _resting = true;
    }

    /// <summary>A grey tile without a file.</summary>
    public void Clear()
    {
        Cancel();
        if (Item == null)
            return;
        Item = null;
        Over = false;
        if (_shown)
        {
            _shown = false;
            _picture.Opacity = 0;
        }
        See(_icon, false);
        See(_heart, false);
        See(_badge, false);
        if (_name != null)
            _name.Text = "";
        foreach (var t in _more)
            t.Text = "";
        Mark(false, false);
        Visual();
    }

    /// <summary>The picture is being made.</summary>
    public bool Loading => _cts != null;

    public void Cancel()
    {
        _cts?.Cancel();
        _cts = null;
        _asked = _ahead = false;
    }

    // ---- file ----

    /// <param name="pixels">Size of the tile on the screen.</param>
    /// <param name="by">What the list is sorted by.</param>
    public void Bind(MediaItem m, bool selected, bool current, double pixels, SortBy by)
    {
        if (Item != m)
        {
            Clear();
            Item = m;
            AutomationProperties.SetName(Root, m.Name);
            NameSize(m.IsFolder);
            if (_name != null)
                _name.Text = m.Name;
            _box.Style = m.IsFolder ? null : Blank;
            if (m.IsFolder)
            {
                Icon("\uE8D5");
                FolderSize();
            }
        }
        Sharpen(pixels);
        if (!_shown && _cts == null)
            _asked = _ahead = false;   // it may work now
        Mark(selected, current);
        Badges();
        Details(by);
    }

    /// <summary>A larger tile may need a sharper picture.</summary>
    public void Sharpen(double pixels)
    {
        var size = ThumbService.For(pixels);
        if (size > _size)
            Cancel();
        _size = size;
    }

    /// <summary>The date the photo was taken may become known later than the rest.</summary>
    public void Details(SortBy by)
    {
        if (!_line || Item is not { } m)
            return;
        _more[0].Text = m.IsFolder || m.Read || m.Offline || by is SortBy.Created or SortBy.Modified ? m.DateFor(by).ToString("dd.MM.yyyy HH:mm") : "";
        _more[1].Text = m.IsFolder ? Tr("Folder") : Path.GetExtension(m.Path).TrimStart('.').ToUpperInvariant();
        _more[2].Text = m.IsFolder ? "" : ViewerView.SizeText(m.Size);
    }

    void Icon(string glyph)
    {
        _icon ??= Add(new FontIcon { IsHitTestVisible = false, Margin = Above(0) }, 1);
        _icon.Glyph = glyph;
        if (Item?.IsFolder == true)
        {
            _icon.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 248, 202, 78));
            _icon.Opacity = 1;
        }
        else
        {
            _icon.ClearValue(IconElement.ForegroundProperty);
            _icon.Opacity = 0.4;
            _icon.FontSize = _line ? 18 : 28;
        }
    }

    void FolderSize()
    {
        if (_icon != null)
            _icon.FontSize = _line ? 18 : Math.Clamp(_at.Width * 0.55, 28, 160);
    }

    void Badges()
    {
        if (Item is not { } m)
            return;
        var liked = Settings.Current.Favorites.Contains(m.Path);
        if (liked && _heart == null)
        {
            _heart = Add(new FontIcon { Glyph = "\uEB52", FontSize = _line ? 12 : 14, IsHitTestVisible = false }, 2);
            (_heart.HorizontalAlignment, _heart.VerticalAlignment) = _line ? (HorizontalAlignment.Right, VerticalAlignment.Center) : (HorizontalAlignment.Left, VerticalAlignment.Bottom);
            _heart.Margin = Above(HeartEdge);
            if (!_line)
                _heart.Foreground = White(255);
        }
        See(_heart, liked);
        if (_line || !m.IsVideo)
            return;
        _badge ??= Add(new Border
        {
            CornerRadius = new(4),
            Padding = new(6, 1, 6, 2),
            Margin = Above(BadgeEdge),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(160, 0, 0, 0)),
            Child = new TextBlock { FontSize = 11, Foreground = White(255) }
        });
        var t = TimeSpan.FromSeconds(m.Duration);
        ((TextBlock)_badge.Child).Text = m.Duration <= 0 ? Tr("Video") : t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t:mm\\:ss}" : $"{t.Minutes}:{t:ss}";
        See(_badge, true);
    }

    // ---- picture ----

    /// <param name="ahead">Not in sight yet: only what has been made before.</param>
    /// <param name="load">Otherwise only what is in the memory.</param>
    /// <returns>It is there or on its way.</returns>
    public bool Picture(bool ahead, bool load)
    {
        if (Item is not { IsFolder: false } m)
            return true;
        if (_ahead != ahead && (_ahead || Loading))
            Cancel();   // it has come into sight, or has gone out of it
        if (_asked)
            return true;
        if (ThumbService.Peek(m, _size) is { } img)
        {
            Show(img);
            _asked = true;
            Badges();
            return true;
        }   // now the duration is known
        // Until the sharp one is ready
        if (!_shown && ThumbService.Near(m) is { } other)
            Show(other);
        if (!load)
            return false;
        _asked = true;
        _ahead = ahead;
        _ = LoadAsync(m, ahead);
        return true;
    }

    async Task LoadAsync(MediaItem m, bool ahead)
    {
        var cts = _cts = new CancellationTokenSource();
        try
        {
            var img = await ThumbService.GetAsync(m, cts.Token, _size, ahead);
            if (cts.IsCancellationRequested || Item != m)
                return;
            _cts = null;
            if (img != null)
            {
                Show(img);
                _ahead = false;
            }
            else if (!_shown && !ahead)
                Icon(m.IsVideo ? "\uE714" : "\uE7BA");
            Badges();
        }
        catch (Exception e) { Paths.LogError("cell", e); }
    }

    void Show(BitmapImage img)
    {
        _brush.ImageSource = img;
        if (_shown)
            return;
        _shown = true;
        _picture.Opacity = 1;
        See(_icon, false);
    }

    // ---- marks ----

    public void Mark(bool selected, bool current)
    {
        if (_selected == selected && _current == current)
            return;
        (_selected, _current) = (selected, current);
        if (selected || current)
        {
            _frame ??= Under(new Border { CornerRadius = new(_line ? 4 : 6), IsHitTestVisible = false });
            _frame.BorderThickness = new(selected ? _line ? 0 : 3 : _line ? 1 : 2);
            _frame.Style = !selected ? Focused : _line ? LineSelected : Chosen;
            _frame.Opacity = selected && _line ? 0.22 : 1;
        }
        else
            See(_frame, false);
        if (_check != null)
            Check();
    }

    /// <summary>In a line it is behind the text.</summary>
    Border Under(Border b)
    {
        b.Margin = _line ? new(0, 1, 0, 1) : Above(0);
        if (_line)
            Canvas.SetZIndex(b, -1);
        return Add(b, 0, 6);
    }

    /// <summary>The box for selecting is still to be made. It takes longer than the whole tile.</summary>
    public bool Late => _over != Over || _selected && _check == null && !_plain && Item != null;

    /// <summary>Shows the mouse and the box for selecting.</summary>
    public void Visual()
    {
        if (_over != Over)
        {
            _over = Over;
            if (_over)
            {
                _hover ??= Under(_line ? new Border { CornerRadius = new(4), IsHitTestVisible = false, Style = LineHover } : new Border { CornerRadius = new(6), IsHitTestVisible = false, Background = White(28) });
                Tip();
            }
            See(_hover, _over);
            if (Item?.IsFolder == true)
                _box.Style = _over ? Tile : null;
        }
        if (_check != null || !_plain && Item != null && (_over || _selected))
            Check();
    }

    void Check()
    {
        if (_check == null)
        {
            _check = Add(new CheckBox
            {
                MinWidth = 0,
                Width = 20,
                Height = 20,
                MinHeight = 0,
                Padding = new(0),
                Margin = new(_line ? 6 : 8),
                IsTabStop = false,
                AllowFocusOnInteraction = false,
                HorizontalAlignment = _line ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                VerticalAlignment = _line ? VerticalAlignment.Center : VerticalAlignment.Top
            });
            _check.Click += (_, _) => Checked?.Invoke(this, _check.IsChecked == true);
            // A tap on the box must not also open the photo.
            _check.Tapped += (_, e) => e.Handled = true;
        }
        _check.IsChecked = _selected;
        _check.Visibility = Item != null && (_over || _selected) ? Visibility.Visible : Visibility.Collapsed;
    }

    void Tip()
    {
        if (Item is not { } m)
            return;
        _tip.Content = m.Name;
        _tip.Visibility = _name is { IsTextTrimmed: false } ? Visibility.Collapsed : Visibility.Visible;
    }
}
