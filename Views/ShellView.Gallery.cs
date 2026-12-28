using Safelight.Core;
using static Safelight.Core.Loc;

namespace Safelight.Views;

/// <summary>The gallery and the favourites.</summary>
public sealed partial class ShellView
{
    static bool Match(MediaItem m, string q) => q.Length == 0 || m.Path.Contains(q, StringComparison.CurrentCultureIgnoreCase);
    bool Pass(MediaItem m) => m.IsFolder || _filter == 0 || m.IsVideo == (_filter == 2);

    // Favourites from outside the gallery folders, or the gallery has not come to them yet
    List<MediaItem> _outside = [];
    HashSet<string> _asked = [];

    /// <summary>They may be on a drive that is not connected, and that takes long to find out.</summary>
    async Task FindOutside(HashSet<string> paths)
    {
        _asked = paths;
        var found = await Task.Run(async () =>
        {
            List<MediaItem> there = [.. paths.AsParallel().WithDegreeOfParallelism(8).Select(MediaItem.FromFile).OfType<MediaItem>()];
            await FolderReader.ReadDates(there);
            return there;
        });
        if (_asked != paths)
            return;
        MediaItem.Keep(found, _outside);
        _outside = found;
        if (_page == "Favorites")
            FillGallery(false);
    }

    void FillGallery(bool reset)
    {
        if (_closed)
            return;
        var q = Search.Text.Trim();
        var all = _lib.Items;
        IEnumerable<MediaItem> src = all;
        if (_page == "Favorites")
        {
            var inside = all.Where(m => m.Read && S.Favorites.Contains(m.Path)).ToList();
            var have = inside.Select(m => m.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var outside = S.Favorites.Where(p => !have.Contains(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (reset || !outside.SetEquals(_asked))
                _ = FindOutside(outside);
            src = inside.Concat(_outside.Where(m => outside.Contains(m.Path))).OrderByDescending(m => m.Date);
        }
        var list = src.Where(m => Pass(m) && Match(m, q)).ToList();
        Gallery.EmptyMessage = q.Length > 0 ? Tr("Nothing found")
            : _page == "Favorites" ? Tr("Click the heart below a photo and it will appear here")
            : _lib.Loading ? Tr("Collecting photos and videos…")
            : Tr("No photos or videos in the selected folders. You can add folders in Settings.");
        Gallery.SetItems(list, reset);
        Busy.IsActive = _page == "Gallery" && _lib.Loading;
        CountText.Text = list.Count == 0 ? "" : Count(list);
    }

    internal static string Count(IReadOnlyCollection<MediaItem> l)
    {
        int photos = l.Count(m => m.Kind == MediaKind.Image), videos = l.Count(m => m.IsVideo);
        var parts = new List<string>();
        if (photos > 0)
            parts.Add(Tr(photos == 1 ? "{0:N0} photo" : "{0:N0} photos", photos));
        if (videos > 0)
            parts.Add(Tr(videos == 1 ? "{0:N0} video" : "{0:N0} videos", videos));
        return string.Join(", ", parts);
    }
}
