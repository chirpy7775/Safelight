using Safelight.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using static Safelight.Core.Loc;

namespace Safelight.Views;

/// <summary>One tile of the grid, or one line of the list. Reused for different items while scrolling.</summary>
public sealed partial class MediaCell : UserControl
{
    readonly Grid _root = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    readonly Border _box = new() { CornerRadius = new(6) };
    readonly Image _img = new() { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly FontIcon _icon = new() { FontSize = 28, Opacity = 0.55 };
    readonly Border _badge = new() { CornerRadius = new(4), Padding = new(6, 1, 6, 2), Margin = new(6), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(160, 0, 0, 0)) };
    readonly TextBlock _badgeText = new() { FontSize = 11, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
    readonly FontIcon _heart = new() { Glyph = "\uEB52", FontSize = 14, Margin = new(8), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Foreground = White(255) };
    readonly Border _hover = new() { CornerRadius = new(6), IsHitTestVisible = false, Opacity = 0, Background = White(28) };
    readonly Border _frame = new() { CornerRadius = new(6), IsHitTestVisible = false };
    readonly CheckBox _check = new() { MinWidth = 0, Width = 20, Height = 20, MinHeight = 0, Padding = new(0), Margin = new(8), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, IsTabStop = false, AllowFocusOnInteraction = false };
    readonly TextBlock _name = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new(4, 0, 4, 0) };
    readonly RowDefinition _captionRow = new() { Height = new(0) };
    readonly ToolTip _tip = new();
    TextBlock[]? _more;   // date, type and size in the list
    bool _line;
    CancellationTokenSource? _cts;
    bool _over, _selected, _large;

    public MediaItem? Item { get; private set; }
    public int Index { get; set; }
    public event Action<MediaCell, bool>? Checked;
    /// <summary>Without the box for selecting.</summary>
    public bool Plain { get; init; }

    public MediaCell()
    {
        IsTabStop = false;
        _root.RowDefinitions.Add(new RowDefinition { Height = new(1, GridUnitType.Star) });
        _root.RowDefinitions.Add(_captionRow);
        _box.Child = _img;
        _badge.Child = _badgeText;
        Grid.SetRow(_name, 1);
        foreach (var e in new UIElement[] { _box, _icon, _hover, _badge, _heart, _frame, _check, _name }) _root.Children.Add(e);
        // A tile has only one column, and then these numbers do not matter
        foreach (var (e, column) in new (FrameworkElement, int)[] { (_box, 1), (_icon, 1), (_name, 2), (_heart, 2) }) Grid.SetColumn(e, column);
        Grid.SetColumnSpan(_hover, 6); Grid.SetColumnSpan(_frame, 6);
        Content = _root;
        _check.Click += (_, _) => Checked?.Invoke(this, _check.IsChecked == true);
        // A tap on the box must not also open the photo.
        _check.Tapped += (_, e) => e.Handled = true;
        _check.DoubleTapped += (_, e) => e.Handled = true;
        _box.SizeChanged += (_, e) => { if (Item?.IsFolder == true && !_line) _icon.FontSize = FolderIcon(e.NewSize.Width); };
        SizeChanged += (_, e) => { if (_line) SetColumns(_root, e.NewSize.Width); };
        ToolTipService.SetToolTip(this, _tip);
        PointerEntered += (_, _) => { _over = true; Visual(); Tip(); };
        PointerExited += (_, _) => { _over = false; Visual(); };
        PointerCanceled += (_, _) => { _over = false; Visual(); };
        PointerCaptureLost += (_, _) => { _over = false; Visual(); };
    }

    static SolidColorBrush White(byte alpha) => new(Windows.UI.Color.FromArgb(alpha, 255, 255, 255));

    /// <summary>The columns of the list: the check box, the picture, the name, the date, the type and the size. In a narrow window some go away, the name stays.</summary>
    public static void SetColumns(Grid g, double width)
    {
        Span<double> want = [32, 44, -1, width < 420 ? 0 : 140, width < 620 ? 0 : 72, width < 520 ? 0 : 92];
        while (g.ColumnDefinitions.Count < want.Length) g.ColumnDefinitions.Add(new());
        for (var i = 0; i < want.Length; i++)
        {
            GridLength w = want[i] < 0 ? new(1, GridUnitType.Star) : new(want[i]);
            if (g.ColumnDefinitions[i].Width != w) g.ColumnDefinitions[i].Width = w;
        }
    }

    /// <summary>A tile and a line have the same parts in different places.</summary>
    void Shape(bool line)
    {
        if (_line == line) return;
        _line = line;
        if (line) SetColumns(_root, ActualWidth); else _root.ColumnDefinitions.Clear();
        _box.CornerRadius = new(line ? 3 : 6); _box.Margin = line ? new(2, 4, 6, 4) : new(0);
        _frame.CornerRadius = _hover.CornerRadius = new(line ? 4 : 6);
        _frame.Margin = _hover.Margin = line ? new(0, 1, 0, 1) : new(0);
        Canvas.SetZIndex(_frame, line ? -1 : 0); Canvas.SetZIndex(_hover, line ? -1 : 0);
        if (line) { _hover.ClearValue(Border.BackgroundProperty); _hover.Style = LineHover; _heart.ClearValue(IconElement.ForegroundProperty); }
        else { _hover.Background = White(28); _heart.Foreground = White(255); }
        _check.Margin = new(line ? 6 : 8);
        _check.HorizontalAlignment = line ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        _check.VerticalAlignment = line ? VerticalAlignment.Center : VerticalAlignment.Top;
        _heart.HorizontalAlignment = line ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        _heart.VerticalAlignment = line ? VerticalAlignment.Center : VerticalAlignment.Bottom;
        _heart.FontSize = line ? 12 : 14;
        Grid.SetRow(_name, line ? 0 : 1);
        _name.FontSize = line ? 13 : 12; _name.Margin = line ? new(4, 0, 30, 0) : new(4, 0, 4, 0);
        _name.TextAlignment = line ? TextAlignment.Left : TextAlignment.Center;
        _name.HorizontalAlignment = line ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        if (line && _more == null)
        {
            _more = [new(), new(), new()];
            for (var i = 0; i < 3; i++)
            {
                _more[i].Style = App.Look("Label"); _more[i].VerticalAlignment = VerticalAlignment.Center; _more[i].TextTrimming = TextTrimming.CharacterEllipsis;
                Grid.SetColumn(_more[i], 3 + i); _root.Children.Add(_more[i]);
            }
            _more[2].HorizontalAlignment = HorizontalAlignment.Right; _more[2].Margin = new(0, 0, 12, 0);
        }
        foreach (var t in _more ?? []) t.Visibility = line ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The date the photo was taken may become known later than the rest.</summary>
    public void Details()
    {
        if (!_line || Item is not { } m) return;
        _more![0].Text = m.IsFolder || m.Read || m.Offline ? m.Date.ToString("dd.MM.yyyy HH:mm") : "";
        _more[1].Text = m.IsFolder ? Tr("Folder") : Path.GetExtension(m.Path).TrimStart('.').ToUpperInvariant();
        _more[2].Text = m.IsFolder ? "" : ViewerView.SizeText(m.Size);
    }

    /// <summary>Only when the mouse comes: while scrolling this would be half of the work for a tile.</summary>
    void Tip()
    {
        if (Item is not { } m) return;
        _tip.Content = m.Name;
        _tip.Visibility = _name.Visibility == Visibility.Visible && m.Name.Length < (_line ? 40 : 22) ? Visibility.Collapsed : Visibility.Visible;
    }

    static double FolderIcon(double w) => Math.Clamp(w * 0.55, 28, 160);
    static readonly Style Tile = App.Look("Tile"), Chosen = App.Look("SelectedFrame"), Focused = App.Look("CurrentFrame"),
        LineHover = App.Look("LineHover"), LineSelected = App.Look("LineSelected");

    /// <param name="pixels">Size of the tile on the screen.</param>
    /// <param name="line">A line of the list, not a tile.</param>
    public void Bind(MediaItem m, double caption, bool line, bool selected, bool current, double pixels)
    {
        Unbind();
        Shape(line);
        if (line) caption = 0;
        Item = m; _large = ThumbService.NeedsLarge(pixels);
        _captionRow.Height = new(caption);
        var named = line || caption > 0;
        _name.Text = named ? m.Name : "";
        _name.Visibility = named ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(this, m.Name);
        _icon.Glyph = m.IsFolder ? "\uE8D5" : m.IsVideo ? "\uE714" : "\uEB9F";

        _icon.FontSize = line ? 18 : m.IsFolder ? FolderIcon(_box.ActualWidth) : 28;
        if (m.IsFolder) { _icon.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 248, 202, 78)); _icon.Opacity = 1; }
        else { _icon.ClearValue(IconElement.ForegroundProperty); _icon.Opacity = 0.4; }
        Mark(selected, current);
        Badges();
        Details();
        if (m.IsFolder) return;
        if (ThumbService.Peek(m, _large) is { } img) { Show(img); Badges(); } // now the duration is known
        else
        {
            if (_large && ThumbService.Peek(m) is { } small) { Show(small); Badges(); }   // until the sharp one is ready
            _ = LoadAsync(m);
        }
    }

    /// <summary>The tiles have become larger: a sharper picture may be needed.</summary>
    public void Sharpen(double pixels)
    {
        if (_large || Item is not { IsFolder: false } m || !ThumbService.NeedsLarge(pixels)) return;
        _large = true;
        _cts?.Cancel();
        _ = LoadAsync(m);
    }

    void Show(BitmapImage img) { _img.Source = img; _icon.Visibility = Visibility.Collapsed; }

    void Badges()
    {
        _heart.Visibility = Item != null && Settings.Current.Favorites.Contains(Item.Path) ? Visibility.Visible : Visibility.Collapsed;
        _badge.Visibility = Item?.IsVideo == true && !_line ? Visibility.Visible : Visibility.Collapsed;
        if (Item?.IsVideo == true)
        {
            var t = TimeSpan.FromSeconds(Item.Duration);
            _badgeText.Text = Item.Duration <= 0 ? Tr("Video") : t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t:mm\\:ss}" : $"{t.Minutes}:{t:ss}";
        }
    }

    async Task LoadAsync(MediaItem m)
    {
        var cts = _cts = new CancellationTokenSource();
        try
        {
            var img = await ThumbService.GetAsync(m, cts.Token, _large);
            if (cts.IsCancellationRequested || Item != m) return;
            if (img != null) Show(img); else if (!m.IsVideo) _icon.Glyph = "\uE7BA";
            Badges();
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Paths.LogError("cell", e); }
    }

    public void Unbind()
    {
        _cts?.Cancel(); _cts = null;
        _img.Source = null; _icon.Visibility = Visibility.Visible;
        Item = null; _over = false;
    }

    public void Mark(bool selected, bool current)
    {
        _selected = selected;
        _check.IsChecked = selected;
        _frame.BorderThickness = new(selected ? _line ? 0 : 3 : current ? _line ? 1 : 2 : 0);
        _frame.Style = !selected ? Focused : _line ? LineSelected : Chosen;
        _frame.Opacity = selected && _line ? 0.22 : 1;
        Visual();
    }

    void Visual()
    {
        _box.Style = Item?.IsFolder == true && !_over ? null : Tile;
        _hover.Opacity = _over ? 1 : 0;
        _check.Visibility = Item != null && !Plain && (_over || _selected) ? Visibility.Visible : Visibility.Collapsed;
    }
}
