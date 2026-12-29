using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Safelight.Core;

public sealed record Thumb(byte[] Data, int Width, int Height, double Duration);

/// <summary>One database file with thumbnails and shooting dates.</summary>
public static class Cache
{
    static readonly string Conn = new SqliteConnectionStringBuilder { DataSource = Paths.Cache, Pooling = true, DefaultTimeout = 10 }.ToString();
    static readonly object WriteLock = new();
    static readonly bool Ok = Init();

    static bool Init()
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                Paths.Ensure();
                using var c = Open();
                Exec(c, "PRAGMA journal_mode=WAL");
                Exec(c, "CREATE TABLE IF NOT EXISTS thumb(key INTEGER PRIMARY KEY, w INT, h INT, dur REAL, data BLOB)");
                Exec(c, "CREATE TABLE IF NOT EXISTS seen(key INTEGER PRIMARY KEY, day INT)");   // when a thumbnail was used last
                Exec(c, "CREATE TABLE IF NOT EXISTS meta(path TEXT PRIMARY KEY COLLATE NOCASE, size INT, mtime INT, taken INT, w INT, h INT, dur REAL)");
                var version = Ask(c, "PRAGMA user_version");
                // Before version 2 a date could come from the name of the file, and a video could have the thumbnail of another one
                if (version < 2)
                    Exec(c, "DELETE FROM meta; DELETE FROM thumb WHERE dur>0; DELETE FROM seen WHERE key NOT IN (SELECT key FROM thumb)");
                // Before version 3 the day and the month of a video could be the wrong way round, and some videos had no date
                if (version < 3)
                    Exec(c, $"DELETE FROM meta WHERE {string.Join(" OR ", Formats.VideoExtensions.Select(e => $"path LIKE '%{e}'"))}");
                // Before version 4 a file that could not be opened at that moment had no date for ever
                if (version < 4)
                    Exec(c, "DELETE FROM meta WHERE taken IS NULL; PRAGMA user_version=4");
                return true;
            }
            catch (SqliteException e) when (e.SqliteErrorCode is 11 or 26) // damaged: it is only a cache
            {
                SqliteConnection.ClearAllPools();
                try
                {
                    File.Delete(Paths.Cache);
                }
                catch { }
            }
            catch (Exception e)
            {
                Paths.LogError("cache", e);
                return false;
            }
        }
        return false;
    }

    static SqliteConnection Open()
    {
        var c = new SqliteConnection(Conn);
        c.Open();
        Exec(c, "PRAGMA synchronous=NORMAL");
        return c;
    }

    static int Exec(SqliteConnection c, string sql)
    {
        using var q = c.CreateCommand();
        q.CommandText = sql;
        return q.ExecuteNonQuery();
    }

    static long Ask(SqliteConnection c, string sql)
    {
        using var q = c.CreateCommand();
        q.CommandText = sql;
        return Convert.ToInt64(q.ExecuteScalar());
    }

    static long Today => DateTime.UtcNow.Ticks / TimeSpan.TicksPerDay;

    public static long Key(MediaItem m)
    {
        var (path, size, modified) = (m.Path, m.Size, m.Modified);
        if (m.Key is { } k && ReferenceEquals(k.Path, path) && k.Size == size && k.Modified == modified)
            return k.Value;
        var key = BitConverter.ToInt64(MD5.HashData(Encoding.UTF8.GetBytes($"{path.ToLowerInvariant()}|{size}|{modified.ToUniversalTime().Ticks}")));
        m.Key = new(path, size, modified, key);
        return key;
    }

    public static Thumb? GetThumb(long key)
    {
        if (!Ok)
            return null;
        try
        {
            using var c = Open();
            using var q = c.CreateCommand();
            q.CommandText = "SELECT data,w,h,dur FROM thumb WHERE key=$k";
            q.Parameters.AddWithValue("$k", key);
            using var r = q.ExecuteReader();
            if (!r.Read())
                return null;
            Touch(key);
            return new Thumb((byte[])r[0], r.GetInt32(1), r.GetInt32(2), r.GetDouble(3));
        }
        catch { return null; }
    }

    static readonly HashSet<long> Touched = [], Noted = [];

    /// <summary>Remembers that the thumbnail is still needed. Written in portions: reading must stay fast.</summary>
    static void Touch(long key)
    {
        long[] write;
        lock (Touched)
        {
            if (!Noted.Add(key))
                return;
            Touched.Add(key);
            if (Touched.Count < 200)
                return;
            write = [.. Touched];
            Touched.Clear();
        }
        Seen(write);
    }

    static void Seen(long[] keys)
    {
        if (keys.Length == 0)
            return;
        try
        {
            lock (WriteLock)
            {
                using var c = Open();
                Exec(c, $"INSERT OR REPLACE INTO seen VALUES{string.Join(',', keys.Select(k => $"({k},{Today})"))}");
            }
        }
        catch (Exception e) { Paths.LogError("thumb", e); }
    }

    /// <summary>Forgets thumbnails that nobody has looked at for a long time, and the oldest ones when there are too many:
    /// files are edited, moved and deleted, and their thumbnails would stay for ever.</summary>
    public static void Tidy(long limit = 1L << 30, int days = 180)
    {
        if (!Ok)
            return;
        try
        {
            long[] write;
            lock (Touched)
            {
                write = [.. Touched];
                Touched.Clear();
            }
            Seen(write);
            lock (WriteLock)
            {
                using var c = Open();
                Exec(c, $"INSERT OR IGNORE INTO seen SELECT key,{Today} FROM thumb");   // from before this table existed
                Drop(c, $"SELECT key FROM seen WHERE day<{Today - days}");
                long page = Ask(c, "PRAGMA page_size"), used = (Ask(c, "PRAGMA page_count") - Ask(c, "PRAGMA freelist_count")) * page;
                if (used > limit)
                    Drop(c, $"SELECT key FROM seen ORDER BY day LIMIT {(long)(Ask(c, "SELECT count(*) FROM seen") * (1 - limit * 0.8 / used))}");
                // The file itself becomes smaller only after this, and it takes a while: not for trifles
                long free = Ask(c, "PRAGMA freelist_count"), all = Ask(c, "PRAGMA page_count");
                if (free * 4 > all && free * page > Math.Min(limit / 4, 64 << 20))
                {
                    Exec(c, "VACUUM");
                    Exec(c, "PRAGMA wal_checkpoint(TRUNCATE)");
                }
            }
        }
        catch (Exception e) { Paths.LogError("cache", e); }
    }

    static void Drop(SqliteConnection c, string keys)
    {
        using var tx = c.BeginTransaction();
        string[] steps =
        [
            $"CREATE TEMP TABLE old AS {keys}",
            "DELETE FROM thumb WHERE key IN (SELECT key FROM old)",
            "DELETE FROM seen WHERE key IN (SELECT key FROM old)",
            "DROP TABLE old"
        ];
        foreach (var sql in steps)
        {
            using var q = c.CreateCommand();
            q.Transaction = tx;
            q.CommandText = sql;
            q.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public static void PutThumb(long key, Thumb t)
    {
        if (!Ok)
            return;
        try
        {
            lock (WriteLock)
            {
                using var c = Open();
                using var q = c.CreateCommand();
                q.CommandText = $"INSERT OR REPLACE INTO thumb VALUES($k,$w,$h,$d,$b); INSERT OR REPLACE INTO seen VALUES($k,{Today})";
                q.Parameters.AddWithValue("$k", key);
                q.Parameters.AddWithValue("$w", t.Width);
                q.Parameters.AddWithValue("$h", t.Height);
                q.Parameters.AddWithValue("$d", t.Duration);
                q.Parameters.AddWithValue("$b", t.Data);
                q.ExecuteNonQuery();
            }
        }
        catch (Exception e) { Paths.LogError("thumb", e); }
    }

    /// <summary>Takes the date and the size of the picture from the records, if the file is still the same.</summary>
    public static bool Fill(MediaItem m, Dictionary<string, (long size, long mtime, long? taken, int w, int h, double dur)> known)
    {
        if (!known.TryGetValue(m.Path, out var k) || k.size != m.Size || k.mtime != m.Modified.ToUniversalTime().Ticks)
            return false;
        m.Taken = k.taken is { } t ? new DateTime(t) : null;
        m.Width = k.w;
        m.Height = k.h;
        m.Duration = k.dur;
        return m.Read = true;
    }

    /// <param name="folder">Only for the files in it and in its subfolders.</param>
    public static Dictionary<string, (long size, long mtime, long? taken, int w, int h, double dur)> LoadMeta(string? folder = null)
    {
        var d = new Dictionary<string, (long, long, long?, int, int, double)>(StringComparer.OrdinalIgnoreCase);
        if (!Ok)
            return d;
        try
        {
            using var c = Open();
            using var q = c.CreateCommand();
            q.CommandText = "SELECT path,size,mtime,taken,w,h,dur FROM meta";
            if (folder != null)
            {
                q.CommandText += " WHERE path>$a AND path<$b";   // "]" comes right after "\\"
                q.Parameters.AddWithValue("$a", folder.TrimEnd('\\') + "\\");
                q.Parameters.AddWithValue("$b", folder.TrimEnd('\\') + "]");
            }
            using var r = q.ExecuteReader();
            while (r.Read())
                d[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetInt64(3), r.GetInt32(4), r.GetInt32(5), r.GetDouble(6));
        }
        catch (Exception e) { Paths.LogError("meta", e); }
        return d;
    }

    /// <summary>Only of those that have been read.</summary>
    public static void PutMeta(IReadOnlyCollection<MediaItem> items)
    {
        if (!Ok || items.Count == 0)
            return;
        try
        {
            lock (WriteLock)
            {
                using var c = Open();
                using var tx = c.BeginTransaction();
                using var q = c.CreateCommand();
                q.Transaction = tx;
                q.CommandText = "INSERT OR REPLACE INTO meta VALUES($p,$s,$m,$t,$w,$h,$d)";
                foreach (var n in new[] { "$p", "$s", "$m", "$t", "$w", "$h", "$d" })
                    q.Parameters.Add(new SqliteParameter(n, null));
                foreach (var i in items.Where(i => i.Read))
                {
                    q.Parameters[0].Value = i.Path;
                    q.Parameters[1].Value = i.Size;
                    q.Parameters[2].Value = i.Modified.ToUniversalTime().Ticks;
                    q.Parameters[3].Value = (object?)i.Taken?.Ticks ?? DBNull.Value;
                    q.Parameters[4].Value = i.Width;
                    q.Parameters[5].Value = i.Height;
                    q.Parameters[6].Value = i.Duration;
                    q.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }
        catch (Exception e) { Paths.LogError("meta", e); }
    }

    /// <summary>The files have new names: their records and thumbnails need not be made again.</summary>
    public static void Renamed(IReadOnlyCollection<(MediaItem from, MediaItem to)> files)
    {
        if (!Ok || files.Count == 0)
            return;
        try
        {
            lock (WriteLock)
            {
                using var c = Open();
                using var tx = c.BeginTransaction();
                using var q = c.CreateCommand();
                q.Transaction = tx;
                q.CommandText = "UPDATE OR REPLACE thumb SET key=$n WHERE key=$o; UPDATE OR REPLACE seen SET key=$n WHERE key=$o";
                foreach (var p in new[] { "$n", "$o" })
                    q.Parameters.Add(new SqliteParameter(p, null));
                foreach (var (a, b) in files)
                    foreach (var large in new[] { false, true })
                    {
                        q.Parameters[0].Value = ThumbService.Key(b, large);
                        q.Parameters[1].Value = ThumbService.Key(a, large);
                        q.ExecuteNonQuery();
                    }
                tx.Commit();
            }
            DropMeta([.. files.Select(x => x.from.Path)]);
            PutMeta([.. files.Select(x => x.to)]);
        }
        catch (Exception e) { Paths.LogError("cache", e); }
    }

    public static void DropMeta(IReadOnlyCollection<string> paths)
    {
        if (!Ok || paths.Count == 0)
            return;
        try
        {
            lock (WriteLock)
            {
                using var c = Open();
                using var tx = c.BeginTransaction();
                using var q = c.CreateCommand();
                q.Transaction = tx;
                q.CommandText = "DELETE FROM meta WHERE path=$p";
                q.Parameters.Add(new SqliteParameter("$p", null));
                foreach (var p in paths)
                {
                    q.Parameters[0].Value = p;
                    q.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }
        catch (Exception e) { Paths.LogError("meta", e); }
    }

    public static long Bytes => new[] { "", "-wal" }.Sum(s =>
    {
        try
        {
            return new FileInfo(Paths.Cache + s).Length;
        }
        catch { return 0L; }
    });

    public static void Clear()
    {
        try
        {
            lock (WriteLock)
            {
                using var c = Open();
                Exec(c, "DELETE FROM thumb");
                Exec(c, "DELETE FROM seen");
                Exec(c, "DELETE FROM meta");
                Exec(c, "VACUUM");
                Exec(c, "PRAGMA wal_checkpoint(TRUNCATE)");
            }
        }
        catch (Exception e) { Paths.LogError("cache", e); }
    }
}
