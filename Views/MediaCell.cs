using Safelight.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using static Safelight.Core.Loc;

namespace Safelight.Views;

/// <summary>One tile of the grid. Reused for different items while scrolling.</summary>
public sealed partial class MediaCell : UserControl
{
    readonly Grid _root = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    readonly Border _box = new() { CornerRadius = new(6) };
    readonly Image _img = new() { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly FontIcon _icon = new() { FontSize = 28, Opacity = 0.55 };
    readonly Border _badge = new() { CornerRadius = new(4), Padding = new(6, 1, 6, 2), Margin = new(6), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(160, 0, 0, 0)) };
    readonly TextBlock _badgeText = new() { FontSize = 11, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
    readonly FontIcon _heart = new() { Glyph = "\uEB52", FontSize = 14, Margin = new(8), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
    readonly Border _hover = new() { CornerRadius = new(6), IsHitTestVisible = false, Opacity = 0, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(28, 255, 255, 255)) };
    readonly Border _frame = new() { CornerRadius = new(6), IsHitTestVisible = false };
    readonly CheckBox _check = new() { MinWidth = 0, Width = 20, Height = 20, MinHeight = 0, Padding = new(0), Margin = new(8), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, IsTabStop = false, AllowFocusOnInteraction = false };
    readonly TextBlock _name = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new(4, 0, 4, 0) };
    readonly RowDefinition _captionRow = new() { Height = new(0) };
    CancellationTokenSource? _cts;
    bool _over, _selected, _large;

    public MediaItem? Item { get; private set; }
    public int Index { get; set; }
    public event Action<MediaCell, bool>? Checked;

    public MediaCell()
    {
        IsTabStop = false;
        _root.RowDefinitions.Add(new RowDefinition { Height = new(1, GridUnitType.Star) });
        _root.RowDefinitions.Add(_captionRow);
        _box.Child = _img;
        _badge.Child = _badgeText;
        Grid.SetRow(_name, 1);
        foreach (var e in new UIElement[] { _box, _icon, _hover, _badge, _heart, _frame, _check, _name }) _root.Children.Add(e);
        Content = _root;
        _check.Click += (_, _) => Checked?.Invoke(this, _check.IsChecked == true);
        // A tap on the box must not also open the photo.
        _check.Tapped += (_, e) => e.Handled = true;
        _check.DoubleTapped += (_, e) => e.Handled = true;
        _box.SizeChanged += (_, e) => { if (Item?.IsFolder == true) _icon.FontSize = FolderIcon(e.NewSize.Width); };
        PointerEntered += (_, _) => { _over = true; Visual(); };
        PointerExited += (_, _) => { _over = false; Visual(); };
        PointerCanceled += (_, _) => { _over = false; Visual(); };
        PointerCaptureLost += (_, _) => { _over = false; Visual(); };
        ActualThemeChanged += (_, _) => Visual();
    }

    static double FolderIcon(double w) => Math.Clamp(w * 0.55, 28, 160);
    static Brush Res(string k) => (Brush)Application.Current.Resources[k];

    /// <param name="pixels">Size of the tile on the screen.</param>
    public void Bind(MediaItem m, double caption, bool selected, bool current, double pixels)
    {
        Unbind();
        Item = m; _large = ThumbService.NeedsLarge(pixels);
        _captionRow.Height = new(caption);
        _name.Text = caption > 0 ? m.Name : "";
        _name.Visibility = caption > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(this, m.Name);
        ToolTipService.SetToolTip(this, caption > 0 && m.Name.Length < 22 ? null : m.Name);
        _icon.Glyph = m.IsFolder ? "\uE8D5" : m.IsVideo ? "\uE714" : "\uEB9F";

        _icon.FontSize = m.IsFolder ? FolderIcon(_box.ActualWidth) : 28;
        if (m.IsFolder) { _icon.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 248, 202, 78)); _icon.Opacity = 1; }
        else { _icon.ClearValue(IconElement.ForegroundProperty); _icon.Opacity = 0.4; }
        Mark(selected, current);
        Badges();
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
        _badge.Visibility = Item?.IsVideo == true ? Visibility.Visible : Visibility.Collapsed;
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
        _frame.BorderThickness = new(selected ? 3 : current ? 2 : 0);
        _frame.BorderBrush = Res(selected ? "AccentFillColorDefaultBrush" : "FocusStrokeColorOuterBrush");
        Visual();
    }

    void Visual()
    {
        _box.Background = Item?.IsFolder == true && !_over ? null : Res("ControlFillColorDefaultBrush");
        _hover.Opacity = _over ? 1 : 0;
        _check.Visibility = Item != null && (_over || _selected) ? Visibility.Visible : Visibility.Collapsed;
    }
}
