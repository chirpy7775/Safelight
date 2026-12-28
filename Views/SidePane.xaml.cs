using Safelight.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Safelight.Views;

/// <summary>What the viewer tells the sidebar and hears from it. Where a <see cref="TreeFolder"/> comes with a file, the file is to be opened as one of that folder, otherwise as one of the list in the viewer.</summary>
interface ISide
{
    /// <summary>With the files, when they are being read already.</summary>
    event Action<string, Task<(List<MediaItem>, (SortBy, bool))>?>? FolderPicked;
    event Action<MediaItem, TreeFolder?>? Opened;
    event Action<MediaItem, TreeFolder?, FrameworkElement, Point>? MenuAsked;
    event Action<TreeFolder>? Refreshed;

    /// <param name="folder">Null when the files come from different folders or are not all.</param>
    void SetFiles(string? folder, List<MediaItem> files, (SortBy, bool) sort);
    void Point(int i, MediaItem? m);
    void ShowPlace(string folder, MediaItem? m);
    /// <param name="folder">Its files and those of all its subfolders are shown in the viewer. Null: those of one folder.</param>
    void Include(string? folder);
    /// <summary>The files of the subfolders are listed here folder after folder. Otherwise they come in the order of the page with the folders.</summary>
    bool AsInTree
    {
        get;
    }
    /// <summary>The picture or the heart.</summary>
    void Changed(MediaItem m);
    void Gone(string path);
    void Renamed(IReadOnlyDictionary<string, MediaItem> now);
    void DriveChanged(string path, bool there);
    void Close();
}

/// <summary>The frame of the sidebar with the switch for the subfolders and the edge that can be dragged.</summary>
public sealed partial class SidePane : UserControl
{
    internal ISide Inside
    {
        get;
    }
    /// <summary>The edge is being dragged by so much.</summary>
    public event Action<double>? Stretched;
    /// <summary>The switch has been clicked.</summary>
    public event Action<bool>? DeepAsked;
    public bool Deep
    {
        set => DeepBtn.IsChecked = value;
    }
    /// <summary>The files are being looked for.</summary>
    public bool Busy
    {
        set => Ring.IsActive = value;
    }

    public SidePane()
    {
        InitializeComponent();
        Inside = Settings.Current.SideShows == SideShows.FilesBelow ? new SideSplit() : new SideTree(Settings.Current.SideShows == SideShows.OnlyFolders);
        Body.Child = (UIElement)Inside;
        Edge.ManipulationDelta += (_, e) => Stretched?.Invoke(e.Delta.Translation.X);
        Edge.PointerEntered += (_, _) => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        Edge.PointerExited += (_, _) => ProtectedCursor = null;
    }

    void Deep_Click(object s, RoutedEventArgs e) => DeepAsked?.Invoke(DeepBtn.IsChecked == true);
}
