using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Local.QQMediaArchive;

public sealed record GroupCursor(long GroupId, long EarliestSeq, long EarliestTime, long LatestSeq, long LatestTime, bool HistoryExhausted);
public sealed record MediaCoverage(MediaKind Kind, long EarliestTime, long LatestTime, long EarliestSeq, long LatestSeq, long TotalSaved, long TotalBytes);

public sealed class ArchiveStore : IDisposable
{
    IntPtr db;
    readonly object gate = new();
    public string FilePath { get; }

    static string Q(string? s) => "'" + (s ?? "").Replace("'", "''") + "'";
    public static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public static string KindKey(MediaKind kind) => kind switch
    {
        MediaKind.Image => "image",
        MediaKind.Gif => "gif",
        MediaKind.EmojiPack => "emoji_pack",
        MediaKind.Video => "video",
        MediaKind.Forward => "forward",
        MediaKind.GroupFile => "group_file",
        _ => "image"
    };

    public static string KindFolder(MediaKind kind) => kind switch
    {
        MediaKind.Image => "图片",
        MediaKind.Gif => "动图",
        MediaKind.EmojiPack => "表情包",
        MediaKind.Video => "视频",
        MediaKind.Forward => "合并转发",
        MediaKind.GroupFile => "群文件",
        _ => "图片"
    };

    public static string KindLabel(MediaKind kind) => kind switch
    {
        MediaKind.Image => "普通图片",
        MediaKind.Gif => "动图",
        MediaKind.EmojiPack => "表情包",
        MediaKind.Video => "视频",
        MediaKind.Forward => "合并转发",
        MediaKind.GroupFile => "群文件",
        _ => "普通图片"
    };

    public ArchiveStore(string path)
    {
        FilePath = path;
        if (path != ":memory:") Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (sqlite3_open_v2(path, out db, 6, IntPtr.Zero) != 0) throw new IOException("无法打开留档数据库");
        sqlite3_busy_timeout(db, 3000);
        Exec(
            "PRAGMA journal_mode=WAL;" +
            "CREATE TABLE IF NOT EXISTS media_records(" +
            "  id INTEGER PRIMARY KEY AUTOINCREMENT," +
            "  sha256 TEXT NOT NULL," +
            "  proto_key TEXT NOT NULL," +
            "  group_id INTEGER NOT NULL," +
            "  media_type TEXT NOT NULL," +
            "  msg_id INTEGER NOT NULL," +
            "  msg_seq INTEGER NOT NULL," +
            "  msg_time INTEGER NOT NULL," +
            "  sender_id INTEGER NOT NULL," +
            "  file_name TEXT NOT NULL," +
            "  saved_path TEXT NOT NULL," +
            "  bytes INTEGER NOT NULL," +
            "  created_at INTEGER NOT NULL" +
            ");" +
            "CREATE INDEX IF NOT EXISTS idx_records_sha ON media_records(sha256);" +
            "CREATE TABLE IF NOT EXISTS media_aliases(" +
            "  proto_key TEXT PRIMARY KEY," +
            "  sha256 TEXT NOT NULL," +
            "  saved_path TEXT NOT NULL" +
            ");" +
            "CREATE TABLE IF NOT EXISTS coverage(" +
            "  group_id INTEGER NOT NULL," +
            "  media_type TEXT NOT NULL," +
            "  earliest_time INTEGER NOT NULL DEFAULT 0," +
            "  latest_time INTEGER NOT NULL DEFAULT 0," +
            "  earliest_seq INTEGER NOT NULL DEFAULT 0," +
            "  latest_seq INTEGER NOT NULL DEFAULT 0," +
            "  total_saved INTEGER NOT NULL DEFAULT 0," +
            "  total_bytes INTEGER NOT NULL DEFAULT 0," +
            "  PRIMARY KEY(group_id, media_type)" +
            ");" +
            "CREATE TABLE IF NOT EXISTS group_cursors(" +
            "  group_id INTEGER PRIMARY KEY," +
            "  earliest_seq INTEGER NOT NULL DEFAULT 0," +
            "  earliest_time INTEGER NOT NULL DEFAULT 0," +
            "  latest_seq INTEGER NOT NULL DEFAULT 0," +
            "  latest_time INTEGER NOT NULL DEFAULT 0," +
            "  history_exhausted INTEGER NOT NULL DEFAULT 0" +
            ");"
        );
        EnsureCoverageBytesColumn();
    }

    void EnsureCoverageBytesColumn()
    {
        var cols = Query("PRAGMA table_info(coverage);");
        if (!cols.Any(c => c.TryGetValue("name", out var n) && n == "total_bytes"))
        {
            Exec("ALTER TABLE coverage ADD COLUMN total_bytes INTEGER NOT NULL DEFAULT 0;");
        }
        var rows = Query("SELECT group_id, media_type, sum(bytes) AS total_b FROM media_records GROUP BY group_id, media_type;");
        foreach (var r in rows)
        {
            long gid = long.TryParse(r["group_id"], out var g) ? g : 0;
            long b = long.TryParse(r["total_b"], out var tb) ? tb : 0;
            string mt = r["media_type"];
            if (gid > 0 && b > 0)
                Exec($"UPDATE coverage SET total_bytes={b} WHERE group_id={gid} AND media_type={Q(mt)} AND total_bytes=0;");
        }
    }

    public bool IsAlreadyRecorded(IEnumerable<string> protoKeys, bool deduplicateByRecord, out string? existingPath)
    {
        existingPath = null;
        lock (gate)
        {
            foreach (string key in protoKeys.Where(k => !string.IsNullOrWhiteSpace(k)))
            {
                var row = Query($"SELECT saved_path FROM media_aliases WHERE proto_key={Q(key)} LIMIT 1;").FirstOrDefault();
                if (row == null) continue;
                string path = row["saved_path"];
                if (deduplicateByRecord || (!string.IsNullOrEmpty(path) && File.Exists(path)))
                {
                    existingPath = path;
                    return true;
                }
            }
            return false;
        }
    }

    public bool IsShaRecorded(string sha256, bool deduplicateByRecord, out string? existingPath)
    {
        existingPath = null;
        if (string.IsNullOrWhiteSpace(sha256)) return false;
        lock (gate)
        {
            var row = Query($"SELECT saved_path FROM media_records WHERE sha256={Q(sha256)} ORDER BY id DESC LIMIT 1;").FirstOrDefault();
            if (row == null) return false;
            string path = row["saved_path"];
            if (deduplicateByRecord || (!string.IsNullOrEmpty(path) && File.Exists(path)))
            {
                existingPath = path;
                return true;
            }
            return false;
        }
    }

    public void RegisterAliases(IEnumerable<string> protoKeys, string sha256, string savedPath)
    {
        lock (gate)
        {
            foreach (string key in protoKeys.Where(k => !string.IsNullOrWhiteSpace(k)))
            {
                Exec($"INSERT OR REPLACE INTO media_aliases(proto_key,sha256,saved_path) VALUES({Q(key)},{Q(sha256)},{Q(savedPath)});");
            }
        }
    }

    public void RecordSaved(
        string sha256,
        IEnumerable<string> protoKeys,
        long groupId,
        MediaKind kind,
        long msgId,
        long msgSeq,
        long msgTime,
        long senderId,
        string fileName,
        string savedPath,
        long bytes)
    {
        string kindKey = KindKey(kind);
        string[] keys = protoKeys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct().ToArray();
        string primaryKey = keys.FirstOrDefault() ?? ("sha256:" + sha256);
        lock (gate)
        {
            Exec(
                $"INSERT INTO media_records(sha256,proto_key,group_id,media_type,msg_id,msg_seq,msg_time,sender_id,file_name,saved_path,bytes,created_at) " +
                $"VALUES({Q(sha256)},{Q(primaryKey)},{groupId},{Q(kindKey)},{msgId},{msgSeq},{msgTime},{senderId},{Q(fileName)},{Q(savedPath)},{bytes},{Now});"
            );
            foreach (string key in keys)
            {
                Exec($"INSERT OR REPLACE INTO media_aliases(proto_key,sha256,saved_path) VALUES({Q(key)},{Q(sha256)},{Q(savedPath)});");
            }
            Exec(
                $"INSERT INTO coverage(group_id,media_type,earliest_time,latest_time,earliest_seq,latest_seq,total_saved,total_bytes) " +
                $"VALUES({groupId},{Q(kindKey)},{msgTime},{msgTime},{msgSeq},{msgSeq},1,{bytes}) " +
                $"ON CONFLICT(group_id,media_type) DO UPDATE SET " +
                $"total_saved=total_saved+1," +
                $"total_bytes=total_bytes+{bytes}," +
                $"earliest_time=CASE WHEN earliest_time=0 OR ({msgTime}>0 AND {msgTime}<earliest_time) THEN {msgTime} ELSE earliest_time END," +
                $"latest_time=CASE WHEN {msgTime}>latest_time THEN {msgTime} ELSE latest_time END," +
                $"earliest_seq=CASE WHEN earliest_seq=0 OR ({msgSeq}>0 AND {msgSeq}<earliest_seq) THEN {msgSeq} ELSE earliest_seq END," +
                $"latest_seq=CASE WHEN {msgSeq}>latest_seq THEN {msgSeq} ELSE latest_seq END;"
            );
        }
    }

    public void UpdateCoverageWindow(long groupId, IEnumerable<MediaKind> enabledKinds, long msgTime, long msgSeq)
    {
        if (msgTime <= 0 && msgSeq <= 0) return;
        lock (gate)
        {
            foreach (var kind in enabledKinds)
            {
                string kindKey = KindKey(kind);
                Exec(
                    $"INSERT INTO coverage(group_id,media_type,earliest_time,latest_time,earliest_seq,latest_seq,total_saved) " +
                    $"VALUES({groupId},{Q(kindKey)},{msgTime},{msgTime},{msgSeq},{msgSeq},0) " +
                    $"ON CONFLICT(group_id,media_type) DO UPDATE SET " +
                    $"earliest_time=CASE WHEN earliest_time=0 OR ({msgTime}>0 AND {msgTime}<earliest_time) THEN {msgTime} ELSE earliest_time END," +
                    $"latest_time=CASE WHEN {msgTime}>latest_time THEN {msgTime} ELSE latest_time END," +
                    $"earliest_seq=CASE WHEN earliest_seq=0 OR ({msgSeq}>0 AND {msgSeq}<earliest_seq) THEN {msgSeq} ELSE earliest_seq END," +
                    $"latest_seq=CASE WHEN {msgSeq}>latest_seq THEN {msgSeq} ELSE latest_seq END;"
                );
            }
        }
    }

    public GroupCursor GetCursor(long groupId)
    {
        lock (gate)
        {
            var row = Query($"SELECT * FROM group_cursors WHERE group_id={groupId} LIMIT 1;").FirstOrDefault();
            if (row == null) return new GroupCursor(groupId, 0, 0, 0, 0, false);
            return new GroupCursor(
                groupId,
                long.TryParse(row["earliest_seq"], out var es) ? es : 0,
                long.TryParse(row["earliest_time"], out var et) ? et : 0,
                long.TryParse(row["latest_seq"], out var ls) ? ls : 0,
                long.TryParse(row["latest_time"], out var lt) ? lt : 0,
                row["history_exhausted"] == "1"
            );
        }
    }

    public void UpdateCursor(long groupId, long? earliestSeq = null, long? earliestTime = null, long? latestSeq = null, long? latestTime = null, bool? exhausted = null)
    {
        lock (gate)
        {
            var cur = GetCursor(groupId);
            long es = earliestSeq.HasValue && earliestSeq.Value > 0 && (cur.EarliestSeq == 0 || earliestSeq.Value < cur.EarliestSeq) ? earliestSeq.Value : cur.EarliestSeq;
            long et = earliestTime.HasValue && earliestTime.Value > 0 && (cur.EarliestTime == 0 || earliestTime.Value < cur.EarliestTime) ? earliestTime.Value : cur.EarliestTime;
            long ls = latestSeq.HasValue && latestSeq.Value > cur.LatestSeq ? latestSeq.Value : cur.LatestSeq;
            long lt = latestTime.HasValue && latestTime.Value > cur.LatestTime ? latestTime.Value : cur.LatestTime;
            int ex = exhausted.HasValue ? (exhausted.Value ? 1 : 0) : (cur.HistoryExhausted ? 1 : 0);
            Exec(
                $"INSERT INTO group_cursors(group_id,earliest_seq,earliest_time,latest_seq,latest_time,history_exhausted) " +
                $"VALUES({groupId},{es},{et},{ls},{lt},{ex}) " +
                $"ON CONFLICT(group_id) DO UPDATE SET earliest_seq={es},earliest_time={et},latest_seq={ls},latest_time={lt},history_exhausted={ex};"
            );
        }
    }

    public void SyncDiskStats(long groupId, Dictionary<MediaKind, (long Count, long Bytes)> stats)
    {
        lock (gate)
        {
            foreach (MediaKind kind in new[] { MediaKind.Image, MediaKind.Gif, MediaKind.EmojiPack, MediaKind.Video, MediaKind.Forward, MediaKind.GroupFile })
            {
                string kindKey = KindKey(kind);
                var (cnt, b) = stats.TryGetValue(kind, out var val) ? val : (0L, 0L);
                Exec(
                    $"INSERT INTO coverage(group_id,media_type,earliest_time,latest_time,earliest_seq,latest_seq,total_saved,total_bytes) " +
                    $"VALUES({groupId},{Q(kindKey)},0,0,0,0,{cnt},{b}) " +
                    $"ON CONFLICT(group_id,media_type) DO UPDATE SET total_saved={cnt}, total_bytes={b};"
                );
            }
        }
    }

    public List<MediaCoverage> GetCoverageSummary(long groupId)
    {
        lock (gate)
        {
            var rows = Query($"SELECT * FROM coverage WHERE group_id={groupId};");
            var map = rows.ToDictionary(r => r["media_type"], r => r);
            var list = new List<MediaCoverage>();
            foreach (MediaKind kind in new[] { MediaKind.Image, MediaKind.Gif, MediaKind.EmojiPack, MediaKind.Video, MediaKind.Forward, MediaKind.GroupFile })
            {
                string key = KindKey(kind);
                if (map.TryGetValue(key, out var r))
                {
                    list.Add(new MediaCoverage(
                        kind,
                        long.TryParse(r["earliest_time"], out var et) ? et : 0,
                        long.TryParse(r["latest_time"], out var lt) ? lt : 0,
                        long.TryParse(r["earliest_seq"], out var es) ? es : 0,
                        long.TryParse(r["latest_seq"], out var ls) ? ls : 0,
                        long.TryParse(r["total_saved"], out var ts) ? ts : 0,
                        r.TryGetValue("total_bytes", out var tbStr) && long.TryParse(tbStr, out var tb) ? tb : 0
                    ));
                }
                else
                {
                    list.Add(new MediaCoverage(kind, 0, 0, 0, 0, 0, 0));
                }
            }
            return list;
        }
    }

    public List<Dictionary<string, string>> Query(string sql)
    {
        lock (gate)
        {
            if (sqlite3_prepare_v2(db, sql, -1, out var stmt, IntPtr.Zero) != 0)
                throw new IOException("留档数据库查询失败：" + Error());
            try
            {
                var rows = new List<Dictionary<string, string>>();
                int rc;
                while ((rc = sqlite3_step(stmt)) == 100)
                {
                    var row = new Dictionary<string, string>();
                    for (int i = 0; i < sqlite3_column_count(stmt); i++)
                    {
                        string name = Marshal.PtrToStringUTF8(sqlite3_column_name(stmt, i)) ?? "";
                        string val = Marshal.PtrToStringUTF8(sqlite3_column_text(stmt, i)) ?? "";
                        row[name] = val;
                    }
                    rows.Add(row);
                }
                if (rc != 101) throw new IOException("留档数据库读取失败：" + Error());
                return rows;
            }
            finally { sqlite3_finalize(stmt); }
        }
    }

    void Exec(string sql)
    {
        lock (gate)
        {
            if (sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, out var error) != 0)
            {
                string message = Marshal.PtrToStringUTF8(error) ?? Error();
                sqlite3_free(error);
                throw new IOException(message);
            }
        }
    }

    string Error() => Marshal.PtrToStringUTF8(sqlite3_errmsg(db)) ?? "SQLite error";

    public void Dispose()
    {
        lock (gate)
        {
            if (db != IntPtr.Zero)
            {
                sqlite3_close_v2(db);
                db = IntPtr.Zero;
            }
        }
    }

    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, IntPtr vfs);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_close_v2(IntPtr db);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr cb, IntPtr arg, out IntPtr error);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern void sqlite3_free(IntPtr p);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr sqlite3_errmsg(IntPtr db);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_prepare_v2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int length, out IntPtr stmt, IntPtr tail);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_step(IntPtr stmt);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_column_count(IntPtr stmt);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr sqlite3_column_text(IntPtr stmt, int column);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr sqlite3_column_name(IntPtr stmt, int column);
}
