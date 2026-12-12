using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Local.QQMailWatcher;

public sealed record MailMessageData(
    long Uid,
    string From,
    string Subject,
    string Date,
    string Body);

public sealed class ImapIdleClient : IAsyncDisposable
{
    static ImapIdleClient()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    readonly TcpClient tcp = new();
    SslStream? ssl;
    int tagSeq;
    readonly List<byte> readBuf = new(4096);
    int readPos;

    public async Task ConnectAndLoginAsync(string host, int port, string email, string authCode, CancellationToken ct)
    {
        tcp.ReceiveTimeout = 0;
        tcp.SendTimeout = 30000;
        await tcp.ConnectAsync(host, port, ct);

        ssl = new SslStream(tcp.GetStream(), false);
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = host
        }, ct);

        // Read server greeting
        string greeting = await ReadLineAsync(ct);
        if (!greeting.StartsWith("* OK", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("IMAP 握手失败：" + greeting);

        var (ok, lines) = await SendCommandAsync($"LOGIN {Quote(email)} {Quote(authCode)}", ct);
        if (!ok)
            throw new InvalidOperationException("IMAP 登录失败（请检查邮箱和授权码）：" + (lines.LastOrDefault() ?? ""));
    }

    public async Task<(long UidNext, long Exists)> SelectInboxAsync(CancellationToken ct)
    {
        var (ok, lines) = await SendCommandAsync("SELECT INBOX", ct);
        if (!ok)
            throw new InvalidOperationException("打开收件箱失败：" + (lines.LastOrDefault() ?? ""));

        long uidNext = 0;
        long exists = 0;
        foreach (string line in lines)
        {
            var mNext = Regex.Match(line, @"\[UIDNEXT\s+(\d+)\]", RegexOptions.IgnoreCase);
            if (mNext.Success && long.TryParse(mNext.Groups[1].Value, out long n))
                uidNext = n;

            var mExists = Regex.Match(line, @"^\*\s+(\d+)\s+EXISTS\b", RegexOptions.IgnoreCase);
            if (mExists.Success && long.TryParse(mExists.Groups[1].Value, out long e))
                exists = e;
        }
        return (uidNext, exists);
    }

    /// <summary>
    /// Enters IMAP IDLE and blocks until the server pushes a new-mail notification (EXISTS/RECENT)
    /// or the keepalive interval expires. Returns true if new mail notification was received.
    /// </summary>
    public async Task<bool> IdleWaitAsync(TimeSpan keepalive, CancellationToken ct)
    {
        string tag = NextTag();
        await WriteAsciiAsync($"{tag} IDLE\r\n", ct);

        // Wait for "+ idling" continuation
        while (true)
        {
            string line = await ReadLineAsync(ct);
            if (line.StartsWith("+"))
                break;
            if (line.StartsWith(tag + " ", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("IMAP IDLE 被拒绝：" + line);
        }

        bool hasNewMail = false;
        using var timerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timerCts.CancelAfter(keepalive);

        try
        {
            while (true)
            {
                string line = await ReadLineAsync(timerCts.Token);
                if (Regex.IsMatch(line, @"^\*\s+\d+\s+(EXISTS|RECENT)\b", RegexOptions.IgnoreCase))
                {
                    hasNewMail = true;
                    break;
                }
                if (line.StartsWith(tag + " ", StringComparison.OrdinalIgnoreCase))
                    return hasNewMail;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Keepalive interval elapsed; exit IDLE cleanly to refresh.
        }

        await WriteAsciiAsync("DONE\r\n", ct);
        await ReadUntilTagAsync(tag, ct);
        return hasNewMail;
    }

    public async Task<List<long>> SearchUidsFromAsync(long minUid, CancellationToken ct)
    {
        var (ok, lines) = await SendCommandAsync($"UID SEARCH UID {Math.Max(1, minUid)}:*", ct);
        var result = new List<long>();
        if (!ok) return result;

        foreach (string line in lines)
        {
            if (!line.StartsWith("* SEARCH", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (string tok in line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(2))
            {
                if (long.TryParse(tok, out long uid) && uid >= minUid)
                    result.Add(uid);
            }
        }
        result.Sort();
        return result;
    }

    public async Task<string?> FetchHeaderFromAsync(long uid, CancellationToken ct)
    {
        var (ok, _, literals) = await SendCommandWithLiteralsAsync(
            $"UID FETCH {uid} (BODY.PEEK[HEADER.FIELDS (FROM)])", ct);
        if (!ok || literals.Count == 0) return null;
        return Encoding.UTF8.GetString(literals[0]);
    }

    public async Task<MailMessageData?> FetchFullMessageAsync(long uid, CancellationToken ct)
    {
        var (ok, _, literals) = await SendCommandWithLiteralsAsync(
            $"UID FETCH {uid} (BODY.PEEK[])", ct);
        if (!ok || literals.Count == 0) return null;
        return MimeParser.Parse(uid, literals[0]);
    }

    public async Task LogoutAsync()
    {
        if (ssl == null) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await SendCommandAsync("LOGOUT", cts.Token);
        }
        catch { }
    }

    string NextTag() => $"A{++tagSeq:D4}";

    static string Quote(string value)
        => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    async Task<(bool Ok, List<string> Lines)> SendCommandAsync(string cmd, CancellationToken ct)
    {
        var (ok, lines, _) = await SendCommandWithLiteralsAsync(cmd, ct);
        return (ok, lines);
    }

    async Task<(bool Ok, List<string> Lines, List<byte[]> Literals)> SendCommandWithLiteralsAsync(string cmd, CancellationToken ct)
    {
        string tag = NextTag();
        await WriteAsciiAsync($"{tag} {cmd}\r\n", ct);
        return await ReadUntilTagAsync(tag, ct);
    }

    async Task<(bool Ok, List<string> Lines, List<byte[]> Literals)> ReadUntilTagAsync(string tag, CancellationToken ct)
    {
        var lines = new List<string>();
        var literals = new List<byte[]>();

        while (true)
        {
            string line = await ReadLineAsync(ct);
            lines.Add(line);

            // Check for trailing IMAP literal {1234}
            var mLit = Regex.Match(line, @"\{(\d+)\}$");
            if (mLit.Success && int.TryParse(mLit.Groups[1].Value, out int len) && len >= 0)
            {
                byte[] data = await ReadExactBytesAsync(len, ct);
                literals.Add(data);
                // After literal, the server sends the rest of the response line (often just ")" + CRLF)
                string tail = await ReadLineAsync(ct);
                lines.Add(tail);
            }

            if (line.StartsWith(tag + " ", StringComparison.OrdinalIgnoreCase))
            {
                bool ok = line.StartsWith(tag + " OK", StringComparison.OrdinalIgnoreCase);
                return (ok, lines, literals);
            }
        }
    }

    async Task WriteAsciiAsync(string text, CancellationToken ct)
    {
        if (ssl == null) throw new InvalidOperationException("IMAP 未连接");
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        await ssl.WriteAsync(bytes, ct);
        await ssl.FlushAsync(ct);
    }

    async Task<string> ReadLineAsync(CancellationToken ct)
    {
        var lineBytes = new List<byte>(256);
        while (true)
        {
            if (readPos >= readBuf.Count)
                await FillBufferAsync(ct);

            byte b = readBuf[readPos++];
            if (b == (byte)'\n')
                break;
            if (b != (byte)'\r')
                lineBytes.Add(b);
        }
        return Encoding.UTF8.GetString(lineBytes.ToArray());
    }

    async Task<byte[]> ReadExactBytesAsync(int count, CancellationToken ct)
    {
        byte[] result = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            if (readPos >= readBuf.Count)
                await FillBufferAsync(ct);

            int avail = readBuf.Count - readPos;
            int take = Math.Min(avail, count - offset);
            readBuf.CopyTo(readPos, result, offset, take);
            readPos += take;
            offset += take;
        }
        return result;
    }

    async Task FillBufferAsync(CancellationToken ct)
    {
        if (ssl == null) throw new InvalidOperationException("IMAP 未连接");
        readBuf.Clear();
        readPos = 0;
        byte[] tmp = new byte[4096];
        int n = await ssl.ReadAsync(tmp, ct);
        if (n <= 0)
            throw new EndOfStreamException("IMAP 连接已被服务器关闭");
        for (int i = 0; i < n; i++)
            readBuf.Add(tmp[i]);
    }

    public async ValueTask DisposeAsync()
    {
        await LogoutAsync();
        if (ssl != null) await ssl.DisposeAsync();
        tcp.Dispose();
    }
}

internal static class MimeParser
{
    public static MailMessageData Parse(long uid, byte[] raw)
    {
        string rawAscii = Encoding.Latin1.GetString(raw);
        SplitHeadersAndBody(rawAscii, out string headerText, out string bodyText);

        var headers = ParseHeaders(headerText);
        string from = DecodeRfc2047(headers.GetValueOrDefault("from", ""));
        string subject = DecodeRfc2047(headers.GetValueOrDefault("subject", "(无主题)"));
        string date = headers.GetValueOrDefault("date", "");

        var (plain, html) = ExtractBody(headers, bodyText);
        string finalBody = !string.IsNullOrWhiteSpace(plain)
            ? plain.Trim()
            : StripHtml(html).Trim();

        if (string.IsNullOrWhiteSpace(finalBody))
            finalBody = "(邮件正文为空)";

        return new MailMessageData(uid, from, subject, date, finalBody);
    }

    static void SplitHeadersAndBody(string raw, out string headers, out string body)
    {
        int idx = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        int sepLen = 4;
        if (idx < 0)
        {
            idx = raw.IndexOf("\n\n", StringComparison.Ordinal);
            sepLen = 2;
        }
        if (idx < 0)
        {
            headers = raw;
            body = "";
            return;
        }
        headers = raw[..idx];
        body = raw[(idx + sepLen)..];
    }

    static Dictionary<string, string> ParseHeaders(string headerText)
    {
        var unfolded = new List<string>();
        foreach (string rawLine in headerText.Replace("\r\n", "\n").Split('\n'))
        {
            if ((rawLine.StartsWith(' ') || rawLine.StartsWith('\t')) && unfolded.Count > 0)
                unfolded[^1] += " " + rawLine.Trim();
            else
                unfolded.Add(rawLine);
        }

        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in unfolded)
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string name = line[..colon].Trim();
            string val = line[(colon + 1)..].Trim();
            dict[name] = val;
        }
        return dict;
    }

    static (string Plain, string Html) ExtractBody(Dictionary<string, string> headers, string bodyText)
    {
        string contentType = headers.GetValueOrDefault("content-type", "text/plain; charset=utf-8");
        string encoding = headers.GetValueOrDefault("content-transfer-encoding", "").Trim().ToLowerInvariant();

        var mBoundary = Regex.Match(contentType, @"boundary\s*=\s*(?:""([^""]+)""|([^\s;]+))", RegexOptions.IgnoreCase);
        if (contentType.Contains("multipart/", StringComparison.OrdinalIgnoreCase) && mBoundary.Success)
        {
            string boundary = mBoundary.Groups[1].Success ? mBoundary.Groups[1].Value : mBoundary.Groups[2].Value;
            string delimiter = "--" + boundary;
            string[] parts = bodyText.Split(new[] { delimiter }, StringSplitOptions.None);

            string bestPlain = "";
            string bestHtml = "";
            foreach (string part in parts.Skip(1))
            {
                if (part.StartsWith("--")) break;
                string trimmed = part.TrimStart('\r', '\n');
                SplitHeadersAndBody(trimmed, out string pHdrText, out string pBodyText);
                var pHdr = ParseHeaders(pHdrText);
                var (p, h) = ExtractBody(pHdr, pBodyText);
                if (string.IsNullOrWhiteSpace(bestPlain) && !string.IsNullOrWhiteSpace(p)) bestPlain = p;
                if (string.IsNullOrWhiteSpace(bestHtml) && !string.IsNullOrWhiteSpace(h)) bestHtml = h;
            }
            return (bestPlain, bestHtml);
        }

        string charset = "utf-8";
        var mCharset = Regex.Match(contentType, @"charset\s*=\s*(?:""([^""]+)""|([^\s;]+))", RegexOptions.IgnoreCase);
        if (mCharset.Success)
            charset = mCharset.Groups[1].Success ? mCharset.Groups[1].Value : mCharset.Groups[2].Value;

        string decoded = DecodeTransfer(bodyText, encoding, charset);
        if (contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
            return ("", decoded);
        return (decoded, "");
    }

    static string DecodeTransfer(string bodyText, string transferEncoding, string charset)
    {
        Encoding enc = GetEncodingSafe(charset);
        if (transferEncoding == "base64")
        {
            try
            {
                string clean = Regex.Replace(bodyText, @"\s+", "");
                byte[] bytes = Convert.FromBase64String(clean);
                return enc.GetString(bytes);
            }
            catch { }
        }
        else if (transferEncoding == "quoted-printable")
        {
            byte[] bytes = DecodeQuotedPrintable(bodyText);
            return enc.GetString(bytes);
        }

        byte[] rawBytes = Encoding.Latin1.GetBytes(bodyText);
        return enc.GetString(rawBytes);
    }

    static byte[] DecodeQuotedPrintable(string input)
    {
        string normalized = input.Replace("=\r\n", "").Replace("=\n", "");
        var ms = new MemoryStream(normalized.Length);
        for (int i = 0; i < normalized.Length; i++)
        {
            if (normalized[i] == '=' && i + 2 < normalized.Length &&
                int.TryParse(normalized.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out int val))
            {
                ms.WriteByte((byte)val);
                i += 2;
            }
            else
            {
                ms.WriteByte((byte)normalized[i]);
            }
        }
        return ms.ToArray();
    }

    public static string DecodeRfc2047(string input)
    {
        if (string.IsNullOrEmpty(input) || !input.Contains("=?")) return input;
        string cleaned = Regex.Replace(input, @"\?=\s+=\?", "?==?");
        return Regex.Replace(cleaned, @"=\?([^?]+)\?([BbQq])\?([^?]*)\?=", m =>
        {
            string charset = m.Groups[1].Value;
            string mode = m.Groups[2].Value.ToUpperInvariant();
            string payload = m.Groups[3].Value;
            Encoding enc = GetEncodingSafe(charset);
            try
            {
                if (mode == "B")
                    return enc.GetString(Convert.FromBase64String(payload));
                return enc.GetString(DecodeQuotedPrintable(payload.Replace('_', ' ')));
            }
            catch
            {
                return m.Value;
            }
        });
    }

    static Encoding GetEncodingSafe(string charset)
    {
        try { return Encoding.GetEncoding(charset.Trim().Trim('"')); }
        catch { return Encoding.UTF8; }
    }

    static string StripHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        string s = Regex.Replace(html, @"<(script|style)[^>]*>[\s\S]*?</\1>", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<br\s*/?>|</p>|</div>|</tr>|</li>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<[^>]+>", "");
        s = WebUtility.HtmlDecode(s);
        s = Regex.Replace(s, @"[ \t]+\n", "\n");
        s = Regex.Replace(s, @"\n{3,}", "\n\n");
        return s.Trim();
    }
}
