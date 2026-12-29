using Safelight.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using static Safelight.Core.Loc;

namespace Safelight.Views;

public sealed partial class FolderNode(string path, string name, string glyph, int order = 0)
{
    public int Order { get; } = order;
    /// <summary>The subfolders are being read.</summary>
    public Task? Filling;
    public string Path { get; } = path;
    public string Name { get; } = name;
    public string Glyph { get; } = glyph;
    public override string ToString() => Name;
}

/// <summary>Pictures, videos, downloads, the desktop and the drives with all their folders. Shared by the folder page and the divided sidebar of the viewer.</summary>
public sealed partial class FolderTree : UserControl
{
    string? _shown;
    int _select;
    bool _closed;

    /// <summary>The user has chosen a folder.</summary>
    public event Action<string>? Picked;

    public FolderTree()
    {
        InitializeComponent();
        Tree.LayoutUpdated += WheelInTree;
        // When less of the tree is to be seen, the chosen folder stays in sight, unless it was scrolled away
        SizeChanged += (_, _) =>
        {
            if (Tree.SelectedNode is { } n && Inner<ListViewBase>(Tree) is { } l && l.ContainerFromItem(n) != null)
                l.ScrollIntoView(n);
        };
        BuildRoots();
    }

    public void Close() => _closed = true;

    /// <summary>Opens the way to a folder and selects it.</summary>
    public void Show(string path)
    {
        if (_shown != null && Place.Same(_shown, path))
            return;
        _shown = path;
        Select(path);
    }

    void BuildRoots()
    {
        var i = 0;
        foreach (var p in Place.All())
            _ = Add(p, Math.Max(i++, p.Order), false);
    }

    /// <summary>Each one appears when its drive has answered: a sleeping drive must not hold the others or the window.</summary>
    async Task Add(Place p, int order, bool late)
    {
        var (there, title, more) = await Task.Run(() => p.There(late) ? (true, p.Name(), FileScan.HasSubfolders(p.Path)) : (false, "", false));
        if (!there || _closed || RootOf(p.Path) != null)
            return;
        var at = Tree.RootNodes.Count(n => ((FolderNode)n.Content).Order < order);
        Tree.RootNodes.Insert(at, new TreeViewNode { Content = new FolderNode(p.Path, title, p.Glyph, order), HasUnrealizedChildren = more });
        if (_shown != null && Place.Inside(_shown, p.Path))
            Select(_shown);
    }

    TreeViewNode? RootOf(string path) => Tree.RootNodes.FirstOrDefault(n => Place.Same(((FolderNode)n.Content).Path, path));

    /// <summary>A drive has been connected or removed.</summary>
    public Task DriveChanged(string path, bool there)
    {
        // Also the old one with the same letter: it can be another disk now
        if (RootOf(path) is { } old)
        {
            _select++;
            Tree.RootNodes.Remove(old);
        }
        return there && Place.Drive(new(path)) is var p ? Add(p, p.Order, true) : Task.CompletedTask;
    }

    /// <summary>Something has been moved to this folder, which may be new: its line is made again.</summary>
    public void Trashed(string trash)
    {
        if (RootOf(Path.GetPathRoot(trash)!) is not { HasUnrealizedChildren: false } drive)
            return;
        var lines = drive.Children;
        if (lines.FirstOrDefault(n => Place.Same(((FolderNode)n.Content).Path, trash)) is { } old)
            lines.Remove(old);
        var at = lines.Count(n => NaturalComparer.Instance.Compare(((FolderNode)n.Content).Name, Trash.Name) < 0);
        lines.Insert(at, new TreeViewNode { Content = new FolderNode(trash, Trash.Name, "\uE8B7"), HasUnrealizedChildren = true });
    }

    /// <summary>What Windows has not told, such as a drive that has been unlocked.</summary>
    public Task CheckDrives()
    {
        var now = DriveInfo.GetDrives().Select(d => d.Name).ToList();
        foreach (var n in Tree.RootNodes.Select(n => ((FolderNode)n.Content).Path).Where(p => p.Length == 3 && !now.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList())
            _ = DriveChanged(n, false);
        return Task.WhenAll(now.Where(d => RootOf(d) == null).Select(d => Place.Drive(new(d))).Select(p => Add(p, p.Order, false)).ToList());
    }

    static Task Realize(TreeViewNode n)
    {
        if (!n.HasUnrealizedChildren)
            return Task.CompletedTask;
        var f = (FolderNode)n.Content;
        return f.Filling ??= Fill();
        async Task Fill()
        {
            var inside = await Task.Run(() => FileScan.Folders(f.Path).AsParallel().AsOrdered().WithDegreeOfParallelism(4).Select(x => (x.Path, x.Name, More: FileScan.HasSubfolders(x.Path))).ToList());
            foreach (var x in inside)
                n.Children.Add(new TreeViewNode { Content = new FolderNode(x.Path, x.Name, "\uE8B7"), HasUnrealizedChildren = x.More });
            n.HasUnrealizedChildren = false;
        }
    }

    void Item_Loaded(object s, RoutedEventArgs e) => Arrow((TreeViewItem)s);
    void Item_Entered(object s, PointerRoutedEventArgs e) => Arrow((TreeViewItem)s);

    /// <summary>Without subfolders the arrow cannot be seen, but it would still take the clicks that are meant for the folder.</summary>
    static void Arrow(TreeViewItem i)
    {
        if (i.DataContext is TreeViewNode n && Inner<Grid>(i, "ExpandCollapseChevron") is { } a)
            a.IsHitTestVisible = n.HasChildren || n.HasUnrealizedChildren;
    }

    void Tree_Expanding(TreeView s, TreeViewExpandingEventArgs e) => _ = Realize(e.Node);

    void Tree_ItemInvoked(TreeView s, TreeViewItemInvokedEventArgs e)
    {
        if (e.InvokedItem is not TreeViewNode { Content: FolderNode f })
            return;
        _select++;
        _shown = f.Path;
        Picked?.Invoke(f.Path);
    }

    async void Select(string path)
    {
        var ticket = ++_select;
        var node = Tree.RootNodes.Where(n => Place.Inside(path, ((FolderNode)n.Content).Path)).MaxBy(n => ((FolderNode)n.Content).Path.Length);
        while (node != null && !Place.Same(((FolderNode)node.Content).Path, path))
        {
            await Realize(node);
            if (ticket != _select || _closed)
                return;
            node.IsExpanded = true;
            var next = node.Children.FirstOrDefault(n => Place.Inside(path, ((FolderNode)n.Content).Path));
            if (next == null)
                break;
            node = next;
        }
        if (node == null)
        {
            Tree.SelectedNode = null;
            return;
        }
        Tree.SelectedNode = node;
        _ = ScrollTree(node);
    }

    /// <summary>The list inside the tree appears and fills with a delay.</summary>
    async Task ScrollTree(TreeViewNode node)
    {
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(60);
            if (Tree.SelectedNode != node)
                return;
            if (Inner<ListViewBase>(Tree) is not { ActualHeight: > 0 } l || !l.Items.Contains(node))
                continue;
            l.UpdateLayout();
            l.ScrollIntoView(node, ScrollIntoViewAlignment.Leading);
            return;
        }
    }

    /// <summary>The list inside the tree is there only after the first layout.</summary>
    void WheelInTree(object? s, object e)
    {
        if (Inner<ListViewBase>(Tree) is not { ItemsPanelRoot: { } rows } l || Inner<ScrollViewer>(l) is not { } v)
            return;
        Tree.LayoutUpdated -= WheelInTree;
        var wheel = new Wheel(() => v.VerticalOffset, () => v.ScrollableHeight, y => v.ChangeView(null, y, null, true));
        rows.PointerWheelChanged += (_, a) => a.Handled = wheel.Turn(a.GetCurrentPoint(rows), v.ViewportHeight, 32);
        // The very first click of the wheel does not come here when the mouse has not moved yet. Without inertia it is not smooth either; only a finger needs that
        v.IsScrollInertiaEnabled = false;
        PointerEventHandler who = (_, a) => v.IsScrollInertiaEnabled = a.Pointer.PointerDeviceType == PointerDeviceType.Touch;
        v.AddHandler(PointerEnteredEvent, who, true);
        v.AddHandler(PointerPressedEvent, who, true);
    }

    internal static T? Inner<T>(DependencyObject o, string? name = null) where T : class
    {
        for (int i = 0, n = VisualTreeHelper.GetChildrenCount(o); i < n; i++)
        {
            var c = VisualTreeHelper.GetChild(o, i);
            if (c is T t && (name == null || c is FrameworkElement { Name: var x } && x == name))
                return t;
            if (Inner<T>(c, name) is { } l)
                return l;
        }
        return null;
    }
}
