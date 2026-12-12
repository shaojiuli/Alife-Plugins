using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Local.GroupAISurvival;

// Uses the Windows SQLite runtime. No Python, external service or model is involved.
public sealed class ImageLibrary : IDisposable
{
    IntPtr db;
    readonly object gate=new();
    public string FilePath {get;}
    static string Q(string? s)=>"'"+(s??"").Replace("'","''")+"'";
    public static string Digest(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    static string Key(string s)=>Digest(Encoding.UTF8.GetBytes(s));
    static long Now=>DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public ImageLibrary(string path)
    {
        FilePath=path;if(path!=":memory:")Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if(sqlite3_open_v2(path,out db,6,IntPtr.Zero)!=0)throw new IOException("无法打开图片数据库");
        sqlite3_busy_timeout(db,3000);
        Exec("PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; "+
            "CREATE TABLE IF NOT EXISTS assets(hash TEXT PRIMARY KEY,md5 TEXT NOT NULL,bytes INTEGER NOT NULL,kind TEXT NOT NULL,state TEXT NOT NULL,description TEXT NOT NULL DEFAULT '',description_source TEXT NOT NULL DEFAULT '',first_seen INTEGER NOT NULL,last_seen INTEGER NOT NULL,seen_count INTEGER NOT NULL DEFAULT 0,prepared_until INTEGER NOT NULL DEFAULT 0,original_path TEXT NOT NULL DEFAULT '');"+
            "CREATE TABLE IF NOT EXISTS aliases(kind TEXT NOT NULL,key TEXT NOT NULL,asset_hash TEXT NOT NULL REFERENCES assets(hash),PRIMARY KEY(kind,key,asset_hash));"+
            "CREATE TABLE IF NOT EXISTS sightings(group_id INTEGER,user_id INTEGER,message_id INTEGER,asset_hash TEXT REFERENCES assets(hash),seen_at INTEGER,PRIMARY KEY(group_id,message_id,asset_hash));");
    }
    public List<Dictionary<string,string>> Query(string sql)
    {
        lock(gate)
        {
            if(sqlite3_prepare_v2(db,sql,-1,out var stmt,IntPtr.Zero)!=0)throw new IOException("图片库查询失败："+Error());
            try
            {
                var rows=new List<Dictionary<string,string>>();int rc;
                while((rc=sqlite3_step(stmt))==100)
                {
                    var row=new Dictionary<string,string>();
                    for(int i=0;i<sqlite3_column_count(stmt);i++) row[Marshal.PtrToStringUTF8(sqlite3_column_name(stmt,i))??""]=Marshal.PtrToStringUTF8(sqlite3_column_text(stmt,i))??"";
                    rows.Add(row);
                }
                if(rc!=101)throw new IOException("图片库读取失败："+Error());
                return rows;
            }
            finally {sqlite3_finalize(stmt);}
        }
    }
    void Exec(string sql)
    {
        lock(gate)if(sqlite3_exec(db,sql,IntPtr.Zero,IntPtr.Zero,out var error)!=0)
        {string message=Marshal.PtrToStringUTF8(error)??Error();sqlite3_free(error);throw new IOException(message);}
    }
    string Error()=>Marshal.PtrToStringUTF8(sqlite3_errmsg(db))??"SQLite error";
    public Dictionary<string,string>? Find(string hash)=>Query("SELECT * FROM assets WHERE hash="+Q(hash)).FirstOrDefault();
    public string? Resolve(string kind,string value)=>Query("SELECT asset_hash FROM aliases WHERE kind="+Q(kind)+" AND key="+Q(Key(value))+" LIMIT 1").FirstOrDefault()?.GetValueOrDefault("asset_hash");
    public string? ResolveMd5(string value)=>System.Text.RegularExpressions.Regex.IsMatch(value,@"^[a-fA-F0-9]{32}$")?
        Query("SELECT hash FROM assets WHERE md5="+Q(value.ToLowerInvariant())+" LIMIT 1").FirstOrDefault()?.GetValueOrDefault("hash"):null;
    public void Alias(string kind,string value,string hash)
    {if(value.Length>0)Exec($"INSERT OR IGNORE INTO aliases VALUES({Q(kind)},{Q(Key(value))},{Q(hash)});");}
    public string Register(byte[] bytes,string kind,string source,string path="",string description="",string descriptionSource="")
    {
        lock(gate)
        {
            string hash=Digest(bytes),md5=Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();long now=Now;
            Exec($"INSERT OR IGNORE INTO assets(hash,md5,bytes,kind,state,description,description_source,first_seen,last_seen,original_path) VALUES({Q(hash)},{Q(md5)},{bytes.Length},{Q(kind)},'new',{Q(description)},{Q(descriptionSource)},{now},{now},{Q(path)});");
            Alias("source",source,hash);
            if(description.Length>0)Exec($"UPDATE assets SET description={Q(description)},description_source={Q(descriptionSource)} WHERE hash={Q(hash)} AND description='';");
            if(path.Length>0) {Alias("path",path,hash);Exec($"UPDATE assets SET original_path={Q(path)} WHERE hash={Q(hash)} AND original_path='';");}
            if(kind=="sticker") Exec($"UPDATE assets SET kind='sticker' WHERE hash={Q(hash)};");
            return hash;
        }
    }
    public bool Observe(string hash,long group,long user,long message)
    {
        lock(gate)
        {
            var a=Find(hash)??throw new IOException("图片指纹不存在");
            // Re-entering conversion for the same QQ message must be idempotent.
            bool same=Query($"SELECT 1 FROM sightings WHERE group_id={group} AND message_id={message} AND asset_hash={Q(hash)};").Count>0;
            bool reuse=a["state"]=="seen" || a["description"].Length>0 || a["kind"]=="sticker" ||
                !same && a["state"]=="prepared" && long.Parse(a["prepared_until"])>Now;
            Exec($"INSERT OR IGNORE INTO sightings VALUES({group},{user},{message},{Q(hash)},{Now});");
            Exec($"UPDATE assets SET last_seen={Now},seen_count=(SELECT count(*) FROM sightings WHERE asset_hash={Q(hash)}) WHERE hash={Q(hash)};");
            if(!reuse)Exec($"UPDATE assets SET state='prepared',prepared_until={Now+300} WHERE hash={Q(hash)};");
            return reuse;
        }
    }
    public void Prepared(string source,string compressedPath,byte[] compressed)
    {
        lock(gate)
        {
            string? hash=Resolve("source",source);if(hash==null)return;
            Alias("path",compressedPath,hash);Alias("compressed",Digest(compressed),hash);
        }
    }
    public string[] PathsIn(string text)
    {
        var paths=System.Text.RegularExpressions.Regex.Matches(text,@"\[图片:\s*([^\]\r\n]+)\]").Select(m=>m.Groups[1].Value.Trim());
        return paths.Select(p=>Resolve("path",p)).Where(h=>h!=null).Cast<string>().Distinct().ToArray();
    }
    public string[] ConfirmRead(IEnumerable<string> compressedDigests,ISet<string> expected)
    {
        lock(gate)
        {
            var confirmed=new HashSet<string>();
            foreach(string digest in compressedDigests)
                foreach(var a in Query("SELECT asset_hash FROM aliases WHERE kind='compressed' AND key="+Q(Key(digest))))
                    if(expected.Contains(a["asset_hash"]))confirmed.Add(a["asset_hash"]);
            foreach(string hash in confirmed)Exec($"UPDATE assets SET state='seen',prepared_until=0 WHERE hash={Q(hash)};");
            return confirmed.ToArray();
        }
    }
    public void SaveDescription(string hash,string text,string source)
    {
        text=EmotionParts.Clean(text,400).Trim();if(text.Length==0) return;
        Exec($"UPDATE assets SET description={Q(text)},description_source={Q(source)},state='seen',prepared_until=0 WHERE hash={Q(hash)};");
    }
    public void Release(IEnumerable<string> hashes)
    {foreach(string hash in hashes)Exec($"UPDATE assets SET state='retry',prepared_until=0 WHERE hash={Q(hash)} AND state='prepared';");}
    public void ResetPending()=>Exec("UPDATE assets SET state='retry',prepared_until=0 WHERE state='prepared';");
    public string Statistics()
    {
        var r=Query("SELECT count(*) total,sum(description<>'') described,sum(state='seen') seen,sum(kind='sticker') stickers FROM assets")[0];
        return $"{r["total"]} 张原图 · {r["described"]} 张有描述 · {r["stickers"]} 张表情包";
    }
    public List<Dictionary<string,string>> Recent()=>Query("SELECT hash,kind,state,description,description_source,seen_count,original_path FROM assets ORDER BY last_seen DESC LIMIT 12");
    public string? FindPreviewPathOrUrl(string hash)
    {
        lock(gate)
        {
            var row=Find(hash);
            if(row!=null && row.TryGetValue("original_path",out var orig) && orig.Length>0 && File.Exists(orig))
                return orig;
            foreach(var a in Query($"SELECT key FROM aliases WHERE asset_hash={Q(hash)} AND kind='path'"))
                if(File.Exists(a["key"])) return a["key"];
            foreach(var a in Query($"SELECT key FROM aliases WHERE asset_hash={Q(hash)} AND kind='source'"))
                if(a["key"].StartsWith("http://",StringComparison.OrdinalIgnoreCase) || a["key"].StartsWith("https://",StringComparison.OrdinalIgnoreCase))
                    return a["key"];
            return null;
        }
    }
    public void Dispose(){lock(gate){if(db!=IntPtr.Zero){sqlite3_close_v2(db);db=IntPtr.Zero;}}}
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)]string path,out IntPtr db,int flags,IntPtr vfs);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_close_v2(IntPtr db);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_busy_timeout(IntPtr db,int ms);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_exec(IntPtr db,[MarshalAs(UnmanagedType.LPUTF8Str)]string sql,IntPtr cb,IntPtr arg,out IntPtr error);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)]static extern void sqlite3_free(IntPtr p);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)]static extern IntPtr sqlite3_errmsg(IntPtr db);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_prepare_v2(IntPtr db,[MarshalAs(UnmanagedType.LPUTF8Str)]string sql,int length,out IntPtr stmt,IntPtr tail);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_step(IntPtr stmt);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_column_count(IntPtr stmt);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)]static extern IntPtr sqlite3_column_text(IntPtr stmt,int column);
    [DllImport("winsqlite3",CallingConvention=CallingConvention.Cdecl)]static extern IntPtr sqlite3_column_name(IntPtr stmt,int column);
}
