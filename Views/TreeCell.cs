using System.Collections.Specialized;
using Safelight.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Safelight.Views;

/// <summary>One line of the tree, a folder or a file. Used again for others while scrolling.</summary>
sealed partial class TreeCell : UserControl
{
    const double Arrow = 24;
    readonly Grid _root = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    readonly ColumnDefinition _pad = new(), _lead = new() { Width = GridLength.Auto };
    readonly Border _back = new() { CornerRadius = new(4), Margin = new(0, 1, 0, 1), Style = App.Look("LineHover"), Opacity = 0, IsHitTestVisible = false };
    readonly Border _pill = new() { CornerRadius = new(1.5), Width = 3, Height = 16, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Style = App.Look("LineSelected"), IsHitTestVisible = false };
    readonly FontIcon _arrow = new() { FontSize = 10, Width = Arrow, Opacity = 0.7 }, _icon = new() { FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
    readonly Border _box = new() { CornerRadius = new(4), VerticalAlignment = VerticalAlignment.Center, Style = App.Look("Tile") };
    readonly Image _img = new() { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly FontIcon _play = new() { Glyph = "\uF5B0", FontSize = 11, IsHitTestVisible = false, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
    readonly TextBlock _name = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new(8, 0, 6, 1) };
    readonly FontIcon _heart = new() { Glyph = "\uEB52", FontSize = 11, Margin = new(0, 0, 8, 0), Visibility = Visibility.Collapsed };
    readonly FontIcon _whole = new() { Glyph = "\uE81E", FontSize = 13, Opacity = 0.7, Margin = new(0, 0, 8, 0), Visibility = Visibility.Collapsed };
    CancellationTokenSource? _cts;
    double _step;
    bool _over, _marked;

    public object? Row { get; private set; }
    public int Index { get; set; }

    public TreeCell()
    {
        IsTabStop = false;
        foreach (var c in new ColumnDefinition[] { _pad, new() { Width = GridLength.Auto }, _lead, new() { Width = new(1, GridUnitType.Star) }, new() { Width = GridLength.Auto } })
            _root.ColumnDefinitions.Add(c);
        _box.Child = _img;
        foreach (var (e, column) in new (FrameworkElement, int)[] { (_back, 0), (_pill, 0), (_arrow, 1), (_box, 2), (_icon, 2), (_play, 2), (_name, 3), (_heart, 4), (_whole, 4) })
        {
            Grid.SetColumn(e, column);
            _root.Children.Add(e);
        }
        Grid.SetColumnSpan(_back, 5);
        Grid.SetColumnSpan(_pill, 5);
        Content = _root;
        SizeChanged += (_, e) =>
        {
            if (Row is TreeFile t)
            {
                Fit(e.NewSize.Height);
                if (Sharp > _size)
                    _ = Load(t.Item);
            }
        };
        _name.IsTextTrimmedChanged += (_, _) => Tip();
        PointerEntered += (_, _) =>
        {
            _over = true;
            Visual();
        };
        PointerExited += (_, _) =>
        {
            _over = false;
            Visual();
        };
        PointerCanceled += (_, _) =>
        {
            _over = false;
            Visual();
        };
        PointerCaptureLost += (_, _) =>
        {
            _over = false;
            Visual();
        };
    }

    void Fit(double height) => _box.Width = _box.Height = Math.Max(16, height - 6);
    void Tip() => ToolTipService.SetToolTip(this, _name.IsTextTrimmed ? _name.Text : null);

    void Visual()
    {
        _back.Opacity = _marked ? 1 : _over ? 0.7 : 0;
        _pill.Visibility = _marked ? Visibility.Visible : Visibility.Collapsed;
    }

    public bool OnArrow(double x) => x > _pad.Width.Value - 4 && x < _pad.Width.Value + Arrow + 2;

    /// <param name="opens">There is something inside.</param>
    /// <param name="whole">Shown with its subfolders.</param>
    public void State(bool opens, bool whole)
    {
        _whole.Visibility = whole ? Visibility.Visible : Visibility.Collapsed;
        if (Row is TreeFolder f)
        {
            _arrow.Glyph = f.IsOpen ? "\uE70D" : "\uE76C";
            _arrow.Opacity = opens ? 0.7 : 0;
        }
    }

    public void Mark(bool on)
    {
        _marked = on;
        Visual();
    }

    /// <summary>A file begins under the arrow of its folder's subfolders.</summary>
    public void Indent(double step)
    {
        _step = step;
        _pad.Width = new(Row is TreeFile t ? (t.In.Depth + 1) * step + 6 : ((Row as TreeFolder)?.Depth ?? 0) * step);
    }

    public void Bind(object row, bool marked, double step, bool opens, bool whole)
    {
        if (Row != row)
            Unbind();
        Row = row;
        Indent(step);
        Mark(marked);
        State(opens, whole);
        if (row is TreeFolder f)
        {
            CanDrag = false;
            _arrow.Visibility = Visibility.Visible;
            _icon.Glyph = f.Glyph;
            _icon.Opacity = 1;
            _icon.Visibility = Visibility.Visible;
            _box.Visibility = _play.Visibility = _heart.Visibility = Visibility.Collapsed;
            Name(f.Name);
            return;
        }
        var m = ((TreeFile)row).Item;
        CanDrag = true;
        _arrow.Visibility = Visibility.Collapsed;
        _box.Visibility = Visibility.Visible;
        Fit(ActualHeight > 0 ? ActualHeight : Settings.Current.SideRow);
        _play.Visibility = m.IsVideo ? Visibility.Visible : Visibility.Collapsed;
        _heart.Visibility = Settings.Current.Favorites.Contains(m.Path) ? Visibility.Visible : Visibility.Collapsed;
        Name(m.Name);
        _size = Sharp;
        if (ThumbService.Peek(m, _size) is { } img)
            Show(img);
        else
        {
            _icon.Glyph = m.IsVideo ? "\uE714" : "\uEB9F";
            _icon.Opacity = 0.4;
            _icon.Visibility = m.IsVideo ? Visibility.Collapsed : Visibility.Visible;
            _ = Load(m);
        }
    }

    new void Name(string s)
    {
        _name.Text = s;
        AutomationProperties.SetName(this, s);
        Tip();
    }

    void Show(ImageSource img)
    {
        _img.Source = img;
        _icon.Visibility = Visibility.Collapsed;
    }

    ThumbSize _size;
    ThumbSize Sharp => ThumbService.For(_box.Width * (XamlRoot?.RasterizationScale ?? 1));

    async Task Load(MediaItem m)
    {
        _cts?.Cancel();
        _size = Sharp;
        var cts = _cts = new CancellationTokenSource();
        try
        {
            var img = await ThumbService.GetAsync(m, cts.Token, _size);
            if (cts.IsCancellationRequested)
                return;
            if (img != null)
                Show(img);
            else if (!m.IsVideo)
                _icon.Glyph = "\uE7BA";
        }
        catch (Exception e) { Paths.LogError("tree", e); }
    }

    public void Unbind()
    {
        _cts?.Cancel();
        _cts = null;
        _img.Source = null;
        Row = null;
        _over = false;
    }
}
