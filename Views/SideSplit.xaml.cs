using Safelight.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Safelight.Views;

/// <summary>The divided sidebar: the folders, and below them the files that are being flipped through.</summary>
public sealed partial class SideSplit : UserControl, ISide
{
    static Settings S => Settings.Current;

    public event Action<string, Task<(List<MediaItem>, (SortBy, bool))>?>? FolderPicked;
    public event Action<MediaItem, TreeFolder?>? Opened;
    public event Action<MediaItem, TreeFolder?, FrameworkElement, Point>? MenuAsked;
    public event Action<TreeFolder>? Refreshed { add { } remove { } }

    public SideSplit()
    {
        InitializeComponent();
        Share(S.SideFolders);
        Files.Tile = S.SideTile;
        Files.TileChanged += v => S.SideTile = v;
        Files.Opened += m => Opened?.Invoke(m, null);
        Files.MenuAsked += (m, e, p) => MenuAsked?.Invoke(m, null, e, p);
        Tree.Picked += p => FolderPicked?.Invoke(p, null);
        Middle.ManipulationDelta += (_, e) => Share((FoldersRow.ActualHeight + e.Delta.Translation.Y) / Math.Max(1, FoldersRow.ActualHeight + FilesRow.ActualHeight));
        Middle.PointerEntered += (_, _) => ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
        Middle.PointerExited += (_, _) => ProtectedCursor = null;
    }

    void Share(double folders)
    {
        S.SideFolders = folders = Math.Clamp(folders, 0.1, 0.9);
        FoldersRow.Height = new(folders, GridUnitType.Star);
        FilesRow.Height = new(1 - folders, GridUnitType.Star);
    }

    string? _whole;

    public void Include(string? folder)
    {
        _whole = folder;
        if (folder != null)
            Tree.Show(folder);
    }
    public bool AsInTree => false;

    public void SetFiles(string? folder, List<MediaItem> files, (SortBy, bool) sort)
    {
        CountText.Text = ShellView.Count(files);
        Files.SetItems(files, false);
    }

    public void Point(int i, MediaItem? m) => Files.Point(i);
    public void ShowPlace(string folder, MediaItem? m) => Tree.Show(_whole ?? folder);
    public void Changed(MediaItem m) => Files.Repaint();
    // The viewer sends the new list after these
    public void Gone(string path)
    {
    }
    public void Renamed(IReadOnlyDictionary<string, MediaItem> now)
    {
    }
    public void DriveChanged(string path, bool there) => _ = Tree.DriveChanged(path, there);
    public void Close()
    {
        Tree.Close();
        Files.Stop();
    }
}
