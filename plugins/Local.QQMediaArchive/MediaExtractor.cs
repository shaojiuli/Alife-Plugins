using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using QQSuite.Core;

namespace Local.QQMediaArchive;

public sealed record ExtractedMedia(
    MediaKind Kind,
    string Url,
    string File,
    string FileId,
    string FileUnique,
    string FileName,
    string[] ProtoKeys
);

public static class MediaExtractor
{
    static readonly Regex CqPattern = new(@"\[CQ:(?<type>\w+)(?<data>(?:[^\[\]]|\[[^\[\]]*\])*)\]", RegexOptions.Compiled);
    static readonly Regex Md5Hex = new(@"^(?<md5>[a-fA-F0-9]{32})(?:\.[a-zA-Z0-9]+)?$", RegexOptions.Compiled);

    public static List<MediaKind> EnabledKinds(ArchiveConfig cfg)
    {
        var list = new List<MediaKind>(6);
        if (cfg.SaveImages) list.Add(MediaKind.Image);
        if (cfg.SaveGifs) list.Add(MediaKind.Gif);
        if (cfg.SaveEmojiPacks) list.Add(MediaKind.EmojiPack);
        if (cfg.SaveVideos) list.Add(MediaKind.Video);
        if (cfg.SaveForwards) list.Add(MediaKind.Forward);
        if (cfg.SaveGroupFiles) list.Add(MediaKind.GroupFile);
        return list;
    }

    public static bool IsKindEnabled(ArchiveConfig cfg, MediaKind kind) => kind switch
    {
        MediaKind.Image => cfg.SaveImages,
        MediaKind.Gif => cfg.SaveGifs,
        MediaKind.EmojiPack => cfg.SaveEmojiPacks,
        MediaKind.Video => cfg.SaveVideos,
        MediaKind.Forward => cfg.SaveForwards,
        MediaKind.GroupFile => cfg.SaveGroupFiles,
        _ => false
    };

    static readonly HashSet<string> MediaExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".heic",
        ".mp4", ".mov", ".mkv", ".avi", ".webm", ".flv", ".m4v", ".3gp"
    };

    public static bool IsMediaFileName(string name)
    {
        string ext = Path.GetExtension(name ?? "");
        return ext.Length > 0 && MediaExts.Contains(ext);
    }

    public static async Task<List<ExtractedMedia>> ExtractFromEventAsync(
        OneBotMessageEvent ev,
        OneBotClient? client,
        ArchiveConfig cfg,
        CancellationToken ct)
    {
        var result = new List<ExtractedMedia>();
        if (ev.Message is JsonElement je)
        {
            await ExtractFromJsonAsync(je, client, cfg, result, false, 0, ct);
        }
        else if (ev.Message is string msgStr && !string.IsNullOrWhiteSpace(msgStr))
        {
            await ExtractFromCqStringAsync(msgStr, client, cfg, result, false, 0, ct);
        }
        else if (!string.IsNullOrWhiteSpace(ev.RawMessage))
        {
            await ExtractFromCqStringAsync(ev.RawMessage, client, cfg, result, false, 0, ct);
        }
        return result;
    }

    public static async Task<List<ExtractedMedia>> ExtractFromHistoryMessageAsync(
        JsonElement msgObj,
        OneBotClient? client,
        ArchiveConfig cfg,
        CancellationToken ct)
    {
        var result = new List<ExtractedMedia>();
        if (msgObj.TryGetProperty("message", out var msgProp))
        {
            if (msgProp.ValueKind == JsonValueKind.Array)
                await ExtractFromJsonAsync(msgProp, client, cfg, result, false, 0, ct);
            else if (msgProp.ValueKind == JsonValueKind.String)
                await ExtractFromCqStringAsync(msgProp.GetString() ?? "", client, cfg, result, false, 0, ct);
        }
        else if (msgObj.TryGetProperty("raw_message", out var rawProp) && rawProp.ValueKind == JsonValueKind.String)
        {
            await ExtractFromCqStringAsync(rawProp.GetString() ?? "", client, cfg, result, false, 0, ct);
        }
        return result;
    }

    static async Task ExtractFromJsonAsync(
        JsonElement arr,
        OneBotClient? client,
        ArchiveConfig cfg,
        List<ExtractedMedia> output,
        bool insideForward,
        int depth,
        CancellationToken ct)
    {
        if (arr.ValueKind != JsonValueKind.Array) return;
        foreach (var seg in arr.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (seg.ValueKind != JsonValueKind.Object) continue;
            string type = GetStr(seg, "type");
            if (!seg.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) continue;

            if (type == "forward")
            {
                if (!cfg.SaveForwards || client == null || depth >= 3) continue;
                string fid = GetStr(data, "id");
                if (string.IsNullOrWhiteSpace(fid)) continue;
                await ExpandForwardAsync(fid, client, cfg, output, depth + 1, ct);
                continue;
            }

            var item = ParseSegmentFields(
                type,
                GetStr(data, "url"),
                GetStr(data, "file"),
                GetStr(data, "file_id"),
                GetStr(data, "file_unique"),
                GetStr(data, "sub_type").Length > 0 ? GetStr(data, "sub_type") : GetStr(data, "subType"),
                GetStr(data, "name"),
                GetStr(data, "emoji_id"),
                GetStr(data, "emoji_package_id"),
                insideForward);

            if (item != null && (insideForward ? cfg.SaveForwards : IsKindEnabled(cfg, item.Kind)))
                output.Add(item);
        }
    }

    static async Task ExtractFromCqStringAsync(
        string text,
        OneBotClient? client,
        ArchiveConfig cfg,
        List<ExtractedMedia> output,
        bool insideForward,
        int depth,
        CancellationToken ct)
    {
        foreach (Match m in CqPattern.Matches(text))
        {
            ct.ThrowIfCancellationRequested();
            string type = m.Groups["type"].Value;
            string data = m.Groups["data"].Value;

            if (type == "forward")
            {
                if (!cfg.SaveForwards || client == null || depth >= 3) continue;
                string fid = CqField(data, "id");
                if (string.IsNullOrWhiteSpace(fid)) continue;
                await ExpandForwardAsync(fid, client, cfg, output, depth + 1, ct);
                continue;
            }

            string subType = CqField(data, "sub_type");
            if (subType.Length == 0) subType = CqField(data, "subType");

            var item = ParseSegmentFields(
                type,
                CqField(data, "url"),
                CqField(data, "file"),
                CqField(data, "file_id"),
                CqField(data, "file_unique"),
                subType,
                CqField(data, "name"),
                CqField(data, "emoji_id"),
                CqField(data, "emoji_package_id"),
                insideForward);

            if (item != null && (insideForward ? cfg.SaveForwards : IsKindEnabled(cfg, item.Kind)))
                output.Add(item);
        }
    }

    static async Task ExpandForwardAsync(
        string forwardId,
        OneBotClient client,
        ArchiveConfig cfg,
        List<ExtractedMedia> output,
        int depth,
        CancellationToken ct)
    {
        try
        {
            JsonElement raw = await client.CallActionRawAsync("get_forward_msg", new { id = forwardId }, 20);
            if (!raw.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return;
            if (!data.TryGetProperty("messages", out var msgs) || msgs.ValueKind != JsonValueKind.Array) return;
            foreach (var msg in msgs.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (msg.TryGetProperty("content", out var content))
                {
                    if (content.ValueKind == JsonValueKind.Array)
                        await ExtractFromJsonAsync(content, client, cfg, output, true, depth, ct);
                    else if (content.ValueKind == JsonValueKind.String)
                        await ExtractFromCqStringAsync(content.GetString() ?? "", client, cfg, output, true, depth, ct);
                }
                else if (msg.TryGetProperty("message", out var inner))
                {
                    if (inner.ValueKind == JsonValueKind.Array)
                        await ExtractFromJsonAsync(inner, client, cfg, output, true, depth, ct);
                    else if (inner.ValueKind == JsonValueKind.String)
                        await ExtractFromCqStringAsync(inner.GetString() ?? "", client, cfg, output, true, depth, ct);
                }
            }
        }
        catch
        {
            // Ignore forward expansion failures so other media in the same batch still proceed.
        }
    }

    static ExtractedMedia? ParseSegmentFields(
        string type,
        string url,
        string file,
        string fileId,
        string fileUnique,
        string subType,
        string name,
        string emojiId,
        string emojiPkg,
        bool insideForward)
    {
        if (type is not ("image" or "mface" or "video")) return null;

        MediaKind kind;
        if (insideForward)
        {
            kind = MediaKind.Forward;
        }
        else if (type == "video")
        {
            kind = MediaKind.Video;
        }
        else if (type == "mface" || subType == "1")
        {
            kind = MediaKind.EmojiPack;
        }
        else if (file.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) || url.Contains(".gif", StringComparison.OrdinalIgnoreCase))
        {
            kind = MediaKind.Gif;
        }
        else
        {
            kind = MediaKind.Image;
        }

        string fileName = !string.IsNullOrWhiteSpace(name) ? Path.GetFileName(name) : GuessName(file, url, type);
        var keys = new List<string>();
        if (fileUnique.Length > 0) keys.Add("unique:" + fileUnique);
        if (fileId.Length > 0) keys.Add("fid:" + fileId);
        if (emojiId.Length > 0) keys.Add("emoji:" + emojiPkg + ":" + emojiId);

        string baseName = Path.GetFileName(file);
        var m = Md5Hex.Match(baseName);
        if (m.Success) keys.Add("md5:" + m.Groups["md5"].Value.ToLowerInvariant());
        else if (file.Length > 0 && !file.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            keys.Add("file:" + baseName);

        if (url.Length > 0)
        {
            string stableUrl = StripVolatileQuery(url);
            if (stableUrl.Length > 0) keys.Add("url:" + stableUrl);
        }

        return new ExtractedMedia(kind, url, file, fileId, fileUnique, fileName, keys.Distinct().ToArray());
    }

    static string StripVolatileQuery(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
        if (uri.Host.Contains("multimedia.nt.qq.com.cn", StringComparison.OrdinalIgnoreCase))
        {
            var parts = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
            // Video URLs (appid=1415) identify the file only inside rkey and have no fileid;
            // stripping rkey would collide every video onto the same URL key.
            if (!parts.Any(p => p.StartsWith("fileid=", StringComparison.OrdinalIgnoreCase)))
                return "";
            var q = parts.Where(p => !p.StartsWith("rkey=", StringComparison.OrdinalIgnoreCase));
            return uri.GetLeftPart(UriPartial.Path) + "?" + string.Join("&", q);
        }
        return url;
    }

    static string GuessName(string file, string url, string type)
    {
        if (!string.IsNullOrWhiteSpace(file))
        {
            string n = Path.GetFileName(file.Split('?')[0]);
            if (n.Length > 0 && n.Length <= 80) return n;
        }
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            string n = Path.GetFileName(uri.AbsolutePath);
            if (n.Length > 0 && n != "download" && n.Length <= 80) return n;
        }
        return type switch { "video" => "video.mp4", "mface" => "sticker.gif", _ => "image.jpg" };
    }

    public static string GetStr(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var val)) return "";
        return val.ValueKind switch
        {
            JsonValueKind.String => val.GetString() ?? "",
            JsonValueKind.Number => val.GetRawText(),
            _ => ""
        };
    }

    public static long GetLong(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var val)) return 0;
        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out var n)) return n;
        if (val.ValueKind == JsonValueKind.String && long.TryParse(val.GetString(), out var s)) return s;
        return 0;
    }

    static string CqField(string data, string key)
    {
        var m = Regex.Match(data, @"(?:^|,)" + Regex.Escape(key) + @"=(?<v>[^,\]]*)");
        return m.Success ? WebUtility.HtmlDecode(m.Groups["v"].Value) : "";
    }

    public static async Task<(byte[]? Bytes, string ResolvedName)> FetchBytesAsync(
        ExtractedMedia item,
        OneBotClient? client,
        HttpClient http,
        long maxBytes,
        CancellationToken ct)
    {
        string url = item.Url;
        string localFile = item.File;
        string resolvedName = item.FileName;

        // 1. Direct local file if already present on disk
        if (TryReadLocal(localFile, maxBytes, out var localBytes))
            return (localBytes, resolvedName);

        // 2. Try HTTP URL if present
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            var bytes = await DownloadHttpAsync(uri, http, maxBytes, ct);
            if (bytes != null) return (bytes, resolvedName);
        }

        // 3. Fallback: ask OneBot via get_image / get_file
        if (client != null)
        {
            string? resolved = null;
            if (item.Kind is MediaKind.Image or MediaKind.Gif or MediaKind.EmojiPack || (item.Kind == MediaKind.Forward && !item.FileName.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)))
            {
                if (!string.IsNullOrWhiteSpace(item.File))
                    resolved = await ResolveMediaPathOrUrl(client, "get_image", new { file = item.File });
            }
            if (resolved == null && (!string.IsNullOrWhiteSpace(item.FileId) || !string.IsNullOrWhiteSpace(item.File)))
            {
                object p = !string.IsNullOrWhiteSpace(item.FileId) ? new { file_id = item.FileId } : new { file = item.File };
                resolved = await ResolveMediaPathOrUrl(client, "get_file", p);
            }
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                if (TryReadLocal(resolved, maxBytes, out var diskBytes))
                    return (diskBytes, Path.GetFileName(resolved).Length > 0 ? Path.GetFileName(resolved) : resolvedName);
                if (Uri.TryCreate(resolved, UriKind.Absolute, out var rUri) && rUri.Scheme is "http" or "https")
                {
                    var bytes = await DownloadHttpAsync(rUri, http, maxBytes, ct);
                    if (bytes != null) return (bytes, resolvedName);
                }
            }
        }

        return (null, resolvedName);
    }

    static async Task<string?> ResolveMediaPathOrUrl(OneBotClient client, string action, object args)
    {
        try
        {
            JsonElement raw = await client.CallActionRawAsync(action, args, 15);
            if (!raw.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return null;
            string u = GetStr(data, "url");
            if (u.Length > 0) return u;
            string f = GetStr(data, "file");
            if (f.Length > 0) return f;
        }
        catch { }
        return null;
    }

    static bool TryReadLocal(string path, long maxBytes, out byte[]? bytes)
    {
        bytes = null;
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            if (Uri.TryCreate(path, UriKind.Absolute, out var u) && u.IsFile) path = u.LocalPath;
            if (!File.Exists(path)) return false;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > maxBytes) return false;
            bytes = File.ReadAllBytes(path);
            return true;
        }
        catch { return false; }
    }

    public static async Task<string?> GetGroupFileUrlAsync(OneBotClient client, long groupId, string fileId, long busid)
    {
        try
        {
            var args = new { group_id = groupId, file_id = fileId, busid = busid > 0 ? busid : 102 };
            JsonElement raw = await client.CallActionRawAsync("get_group_file_url", args, 20);
            if (!raw.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return null;
            string u = GetStr(data, "url");
            return u.Length > 0 ? u : null;
        }
        catch { return null; }
    }

    public static Task<byte[]?> DownloadDirectAsync(Uri uri, HttpClient http, long maxBytes, CancellationToken ct)
        => DownloadHttpAsync(uri, http, maxBytes, ct);

    static async Task<byte[]?> DownloadHttpAsync(Uri uri, HttpClient http, long maxBytes, CancellationToken ct)
    {
        try
        {
            using var resp = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return null;
            if (resp.Content.Headers.ContentLength > maxBytes) return null;
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            byte[] buf = new byte[65536];
            int n;
            while ((n = await stream.ReadAsync(buf, ct)) > 0)
            {
                if (ms.Length + n > maxBytes) return null;
                ms.Write(buf, 0, n);
            }
            return ms.Length > 0 ? ms.ToArray() : null;
        }
        catch { return null; }
    }

    public static string DetectExtension(byte[] bytes, string fallbackName, MediaKind kind)
    {
        if (bytes.Length >= 12)
        {
            if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return ".jpg";
            if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return ".png";
            if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46) return ".gif";
            if (bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
                bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50) return ".webp";
            if (bytes[4] == 0x66 && bytes[5] == 0x74 && bytes[6] == 0x79 && bytes[7] == 0x70) return ".mp4";
        }
        string ext = Path.GetExtension(fallbackName);
        if (!string.IsNullOrWhiteSpace(ext) && ext.Length <= 8) return ext.ToLowerInvariant();
        return kind == MediaKind.Video ? ".mp4" : ".jpg";
    }
}
