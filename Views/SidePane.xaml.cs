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
    /// <summary>The picture or the heart.</summary>
    void Changed(MediaItem m);
    void Gone(string path);
    void Renamed(IReadOnlyDictionary<string, MediaItem> now);
    void Close();
}

/// <summary>The frame of the sidebar with the edge that can be dragged.</summary>
public sealed partial class SidePane : UserControl
{
    internal ISide Inside { get; }
    /// <summary>The edge is being dragged by so much.</summary>
    public event Action<double>? Stretched;

    public SidePane()
    {
        InitializeComponent();
        Inside = Settings.Current.SideFilesInFolders ? new SideTree() : new SideSplit();
        Body.Child = (UIElement)Inside;
        Edge.ManipulationDelta += (_, e) => Stretched?.Invoke(e.Delta.Translation.X);
        Edge.PointerEntered += (_, _) => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        Edge.PointerExited += (_, _) => ProtectedCursor = null;
    }
}
