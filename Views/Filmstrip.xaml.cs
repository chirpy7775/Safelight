using Safelight.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Safelight.Views;

/// <summary>The files of the list in a row under the picture, the open one in the middle.</summary>
public sealed partial class Filmstrip : UserControl
{
    const double TileSize = 60, Space = 4;

    int _index = -1;
    MediaItem? _current;
    readonly HashSet<Tile> _tiles = [];   // in use. To ask the repeater for each file takes a second with tens of thousands of them

    public event Action<MediaItem>? Picked;
    public event Action? HideAsked;

    public Filmstrip()
    {
        InitializeComponent();
        Tiles.ItemTemplate = new TileFactory(this);
        Scroll.SizeChanged += (_, _) => CenterSoon();
        Tiles.SizeChanged += (_, _) => CenterSoon();   // the pictures of the folder come after the first one
    }

    public void Show(IReadOnlyList<MediaItem> files, int index)
    {
        Mark(files, index);
        Tiles.ItemsSource = files;
        CenterSoon();
    }

    /// <summary>Another file of the same list is open.</summary>
    public void Point(IReadOnlyList<MediaItem> files, int index)
    {
        Mark(files, index);
        Center(true);
    }

    /// <summary>The picture in the file is not the same any more.</summary>
    public void Changed(MediaItem m) => _tiles.FirstOrDefault(t => t.Item == m)?.Bind(m, m == _current);

    public void CenterSoon() => DispatcherQueue.TryEnqueue(() => Center(false));

    public void Close()
    {
        foreach (var t in _tiles)
            t.Unbind();
        Tiles.ItemsSource = null;
    }

    void Mark(IReadOnlyList<MediaItem> files, int index)
    {
        _index = index;
        _current = index >= 0 && index < files.Count ? files[index] : null;
        foreach (var t in _tiles)
            t.Mark(t.Item == _current);
    }

    void Center(bool animate)
    {
        if (Visibility == Visibility.Collapsed || _index < 0)
            return;
        // The first and the last file can be in the middle too
        var side = Math.Max(0, Scroll.ActualWidth / 2 - TileSize / 2);
        if (Tiles.Margin.Left != side)
        {
            Tiles.Margin = new(side, 0, side, 0);
            Scroll.UpdateLayout();
        }
        Scroll.ChangeView(_index * (TileSize + Space), null, null, !animate);
    }

    void Hide_Click(object s, RoutedEventArgs e) => HideAsked?.Invoke();

    sealed partial class Tile : UserControl
    {
        readonly Border _box = new() { CornerRadius = new(6), Width = TileSize, Height = TileSize };
        readonly Image _image = new() { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        readonly FontIcon _play = new() { Glyph = "\uF5B0", FontSize = 14, IsHitTestVisible = false, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
        readonly Border _frame = new() { CornerRadius = new(6), IsHitTestVisible = false, BorderThickness = new(2) };
        CancellationTokenSource? _loading;

        public MediaItem? Item { get; private set; }

        public Tile()
        {
            IsTabStop = false;
            _box.Child = _image;
            _box.Style = App.Look("Tile");
            var all = new Grid();
            all.Children.Add(_box);
            all.Children.Add(_play);
            all.Children.Add(_frame);
            Content = all;
        }

        public void Mark(bool on)
        {
            _frame.Style = on ? App.Look("SelectedFrame") : null;
            _box.Opacity = on ? 1 : 0.75;
        }

        public async void Bind(MediaItem m, bool on)
        {
            Item = m;
            Mark(on);
            _play.Visibility = m.IsVideo ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(this, m.Name);
            var loading = _loading = new CancellationTokenSource();
            try
            {
                var size = ThumbService.For(TileSize * (XamlRoot?.RasterizationScale ?? 1));
                var image = await ThumbService.GetAsync(m, loading.Token, size);
                if (Item == m && !loading.IsCancellationRequested)
                    _image.Source = image;
            }
            catch (Exception e) { Paths.LogError("strip", e); }
        }

        public void Unbind()
        {
            _loading?.Cancel();
            _image.Source = null;
            Item = null;
        }
    }

    sealed partial class TileFactory(Filmstrip strip) : IElementFactory
    {
        readonly Stack<Tile> _free = new();

        public UIElement GetElement(ElementFactoryGetArgs a)
        {
            if (!_free.TryPop(out var tile))
            {
                tile = new();
                tile.Tapped += (s, _) => strip.Picked?.Invoke(((Tile)s).Item!);
            }
            var m = (MediaItem)a.Data;
            tile.Bind(m, m == strip._current);
            strip._tiles.Add(tile);
            return tile;
        }

        public void RecycleElement(ElementFactoryRecycleArgs a)
        {
            if (a.Element is not Tile tile)
                return;
            tile.Unbind();
            strip._tiles.Remove(tile);
            _free.Push(tile);
        }
    }
}
