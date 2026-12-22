namespace Safelight.Core;

/// <summary>Finds the Explorer window showing a folder and reads its sort order, so that
/// "next photo" means the same as in Explorer - this is what the Windows Photos app does.</summary>
public static class ExplorerSort
{
    public static (SortBy by, bool desc)? For(string folder)
    {
        (SortBy, bool)? result = null;
        var t = new Thread(() =>
        {
            try
            {
                var type = Type.GetTypeFromProgID("Shell.Application");
                if (type == null) return;
                dynamic shell = Activator.CreateInstance(type)!;
                foreach (dynamic w in shell.Windows())
                {
                    try
                    {
                        if (w == null) continue;
                        dynamic doc = w.Document;
                        string path = doc.Folder.Self.Path;
                        if (!string.Equals(path.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) continue;
                        result = Parse((string)doc.SortColumns);
                        if (result != null) return;
                    }
                    catch { }
                }
            }
            catch { }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(1500);
        return result;
    }

    // e.g. "prop:-System.DateModified;System.ItemNameDisplay;"
    static (SortBy, bool)? Parse(string s)
    {
        var first = s.Replace("prop:", "").Split(';')[0];
        var desc = first.StartsWith('-');
        SortBy? by = first.TrimStart('-', '+') switch
        {
            "System.ItemNameDisplay" => SortBy.Name,
            "System.DateModified" or "System.ItemDate" or "System.DateCreated" or "System.Photo.DateTaken" => SortBy.Date,
            "System.Size" => SortBy.Size,
            "System.ItemTypeText" => SortBy.Type,
            _ => null
        };
        return by is { } b ? (b, desc) : null;
    }
}
