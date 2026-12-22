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
                Exec(c, "CREATE TABLE IF NOT EXISTS meta(path TEXT PRIMARY KEY COLLATE NOCASE, size INT, mtime INT, taken INT, w INT, h INT, dur REAL)");
                return true;
            }
            catch (SqliteException e) when (e.SqliteErrorCode is 11 or 26) // damaged: it is only a cache
            {
                SqliteConnection.ClearAllPools();
                try { File.Delete(Paths.Cache); } catch { }
            }
            catch (Exception e) { Paths.LogError("cache", e); return false; }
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

    static void Exec(SqliteConnection c, string sql) { using var q = c.CreateCommand(); q.CommandText = sql; q.ExecuteNonQuery(); }

    public static long Key(MediaItem m) =>
        BitConverter.ToInt64(MD5.HashData(Encoding.UTF8.GetBytes($"{m.Path.ToLowerInvariant()}|{m.Size}|{m.Modified.ToUniversalTime().Ticks}")));

    public static Thumb? GetThumb(long key)
    {
        if (!Ok) return null;
        try
        {
            using var c = Open();
            using var q = c.CreateCommand();
            q.CommandText = "SELECT data,w,h,dur FROM thumb WHERE key=$k";
            q.Parameters.AddWithValue("$k", key);
            using var r = q.ExecuteReader();
            return r.Read() ? new Thumb((byte[])r[0], r.GetInt32(1), r.GetInt32(2), r.GetDouble(3)) : null;
        }
        catch { return null; }
    }

    public static void PutThumb(long key, Thumb t)
    {
        if (!Ok) return;
        try
        {
            lock (WriteLock)
            {
                using var c = Open();
                using var q = c.CreateCommand();
                q.CommandText = "INSERT OR REPLACE INTO thumb VALUES($k,$w,$h,$d,$b)";
                q.Parameters.AddWithValue("$k", key); q.Parameters.AddWithValue("$w", t.Width); q.Parameters.AddWithValue("$h", t.Height);
                q.Parameters.AddWithValue("$d", t.Duration); q.Parameters.AddWithValue("$b", t.Data);
                q.ExecuteNonQuery();
            }
        }
        catch (Exception e) { Paths.LogError("thumb", e); }
    }

    public static Dictionary<string, (long size, long mtime, long? taken, int w, int h, double dur)> LoadMeta()
    {
        var d = new Dictionary<string, (long, long, long?, int, int, double)>(StringComparer.OrdinalIgnoreCase);
        if (!Ok) return d;
        try
        {
            using var c = Open();
            using var q = c.CreateCommand();
            q.CommandText = "SELECT path,size,mtime,taken,w,h,dur FROM meta";
            using var r = q.ExecuteReader();
            while (r.Read()) d[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetInt64(3), r.GetInt32(4), r.GetInt32(5), r.GetDouble(6));
        }
        catch (Exception e) { Paths.LogError("meta", e); }
        return d;
    }

    public static void PutMeta(IReadOnlyCollection<MediaItem> items)
    {
        if (!Ok || items.Count == 0) return;
        try
        {
            lock (WriteLock)
            {
                using var c = Open();
                using var tx = c.BeginTransaction();
                using var q = c.CreateCommand();
                q.Transaction = tx;
                q.CommandText = "INSERT OR REPLACE INTO meta VALUES($p,$s,$m,$t,$w,$h,$d)";
                foreach (var n in new[] { "$p", "$s", "$m", "$t", "$w", "$h", "$d" }) q.Parameters.Add(new SqliteParameter(n, null));
                foreach (var i in items)
                {
                    q.Parameters[0].Value = i.Path; q.Parameters[1].Value = i.Size; q.Parameters[2].Value = i.Modified.ToUniversalTime().Ticks;
                    q.Parameters[3].Value = (object?)i.Taken?.Ticks ?? DBNull.Value;
                    q.Parameters[4].Value = i.Width; q.Parameters[5].Value = i.Height; q.Parameters[6].Value = i.Duration;
                    q.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }
        catch (Exception e) { Paths.LogError("meta", e); }
    }

    public static long Bytes => new[] { "", "-wal" }.Sum(s => { try { return new FileInfo(Paths.Cache + s).Length; } catch { return 0L; } });

    public static void Clear()
    {
        try { lock (WriteLock) { using var c = Open(); Exec(c, "DELETE FROM thumb"); Exec(c, "DELETE FROM meta"); Exec(c, "VACUUM"); Exec(c, "PRAGMA wal_checkpoint(TRUNCATE)"); } }
        catch (Exception e) { Paths.LogError("cache", e); }
    }
}
