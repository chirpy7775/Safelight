using static Safelight.Core.Loc;

namespace Safelight.Core;

/// <summary>A folder in the sidebar of the viewer. What is inside is read when it is opened.</summary>
public sealed class TreeFolder(string path, string name, string glyph, TreeFolder? parent, int order = 0)
{
    public string Path { get; } = path;
    public string Name { get; } = name;
    public string Glyph { get; } = glyph;
    public TreeFolder? Parent { get; } = parent;
    public int Depth { get; } = parent == null ? 0 : parent.Depth + 1;
    /// <summary>What is inside. When there are subfolders, the files are not looked for before it is opened.</summary>
    internal (bool folders, bool files) Has;
    public bool IsOpen { get; internal set; }
    public IReadOnlyList<TreeFolder> Folders { get; internal set; } = [];
    public IReadOnlyList<TreeFile> Files { get; internal set; } = [];
    public Sorting Sort { get; internal set; }

    /// <summary>The place among the roots.</summary>
    internal int Order { get; } = order;
    /// <summary>Opened only because the current file is in it: closes again when the viewer goes on to another folder.</summary>
    internal bool Passing;
    internal bool Known;
    internal int Asked;
}
