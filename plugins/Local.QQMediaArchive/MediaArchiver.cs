using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Alife.Foundation;
using Alife.Framework;
using Microsoft.Extensions.Logging;
using QQSuite.Core;

namespace Local.QQMediaArchive;

public sealed record ArchiveOverview(
    bool Enabled,
    bool Connected,
    bool Scanning,
    string Status,
    string LastDedupTime,
    string LastDedupSummary,
    string NextDedupTime,
    GroupArchiveStatus[] Groups,
    string[] Logs,
    string SaveRoot,
    string DbPath
);

public sealed record GroupArchiveStatus(
    long GroupId,
    GroupCursor Cursor,
    MediaCoverage[] Coverages
);

[Module("群媒体追溯留档", "实时留档并支持向前追溯与重启补录指定群的图片、动图、视频及合并转发媒体。", defaultCategory: "QQ 独立扩展", editorUI: typeof(ArchiveUI))]
public sealed class MediaArchiver(ILogger<MediaArchiver> logger) : ChatBehaviour, IConfigurable<ArchiveConfig>
{
    public ArchiveConfig Configuration { get; set; } = new();

    sealed record LiveJob(OneBotMessageEvent? Event, OneBotNoticeEvent? Notice, OneBotClient Client);

    readonly object gate = new();
    readonly List<string> logs = new();
    readonly Channel<LiveJob> liveQueue = Channel.CreateBounded<LiveJob>(new BoundedChannelOptions(256)
    {
        FullMode = BoundedChannelFullMode.DropOldest
    });
    readonly CancellationTokenSource destroyCts = new();
    static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        AutomaticDecompression = DecompressionMethods.All,
        UseProxy = false,
        Proxy = null
    })
    { Timeout = TimeSpan.FromSeconds(45) };

    ArchiveStore? store;
    IDisposable? routeLease;
    QChatService? chat;
    OneBotClient? observedClient;
    Task? liveWorker;
    Task? scanTask;
    CancellationTokenSource? scanCts;
    bool resolving, destroyed, wasConnected;
    DateTimeOffset nextDeduplicateAt = DateTimeOffset.MinValue;
    DateTimeOffset lastDeduplicateAt = DateTimeOffset.MinValue;
    string lastDeduplicateSummary = "尚未执行";
    string currentStatus = "等待 QQ 连接";

    static long[] ParseIds(string text) => (text ?? "")
        .Split(new[] { ',', '，', ';', '；', ' ', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
        .Select(s => long.TryParse(s.Trim(), out var n) ? n : 0)
        .Where(n => n > 0)
        .Distinct()
        .ToArray();

    void Log(string msg)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {msg}";
        logger.LogInformation("[群媒体追溯留档] {Msg}", msg);
        lock (gate)
        {
            logs.Add(line);
            if (logs.Count > 200) logs.RemoveAt(0);
        }
    }

    void SetStatus(string status)
    {
        lock (gate) currentStatus = status;
    }

    public bool IsScanning
    {
        get { lock (gate) return scanTask != null && !scanTask.IsCompleted; }
    }

    public ArchiveOverview Inspect()
    {
        var ids = ParseIds(Configuration.Groups);
        var groupList = new List<GroupArchiveStatus>();
        if (store != null)
        {
            foreach (long gid in ids)
            {
                groupList.Add(new GroupArchiveStatus(gid, store.GetCursor(gid), store.GetCoverageSummary(gid).ToArray()));
            }
        }
        lock (gate)
        {
            int dedupHours = Math.Clamp(Configuration.DeduplicateIntervalHours, 0, 720);
            string lastTime = lastDeduplicateAt == DateTimeOffset.MinValue
                ? "尚未执行"
                : lastDeduplicateAt.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss");
            string nextTime = !Configuration.Enabled || dedupHours == 0
                ? "已关闭定时（仅手动）"
                : nextDeduplicateAt == DateTimeOffset.MinValue
                    ? "等待计算"
                    : nextDeduplicateAt.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss");
            return new ArchiveOverview(
                Configuration.Enabled,
                chat?.IsConnected == true,
                scanTask != null && !scanTask.IsCompleted,
                currentStatus,
                lastTime,
                lastDeduplicateSummary,
                nextTime,
                groupList.ToArray(),
                logs.ToArray(),
                Configuration.SaveRoot ?? "",
                store?.FilePath ?? ""
            );
        }
    }

    public void OpenSaveFolder()
    {
        string root = string.IsNullOrWhiteSpace(Configuration.SaveRoot)
            ? Path.Combine(AlifePath.StorageFolderPath, Character.StorageKey, "QQMediaArchive", "Files")
            : Configuration.SaveRoot.Trim();
        Directory.CreateDirectory(root);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(root) { UseShellExecute = true });
    }

    protected override Task OnAwake()
    {
        string root = string.IsNullOrWhiteSpace(Configuration.SaveRoot)
            ? Path.Combine(AlifePath.StorageFolderPath, Character.StorageKey, "QQMediaArchive", "Files")
            : Configuration.SaveRoot.Trim();
        string dbPath = Path.Combine(root, "数据库", "archive.db");
        store = new ArchiveStore(dbPath);
        routeLease = QqIngressPipeline.ForActivity(ChatActivity).RegisterRoute("Local.QQMediaArchive", OnLiveMessage);
        liveWorker = Task.Run(() => LiveWorkerLoop(destroyCts.Token));
        Log("模块已启动，等待 QQ 协议端连接");
        return Task.CompletedTask;
    }

    bool OnLiveMessage(OneBotMessageEvent ev, OneBotClient client)
    {
        if (!destroyed && Configuration.Enabled && ev.GroupId > 0 && ParseIds(Configuration.Groups).Contains(ev.GroupId))
        {
            liveQueue.Writer.TryWrite(new LiveJob(ev, null, client));
        }
        // Passive observer: never consume or block normal chat pipeline.
        return false;
    }

    void OnOneBotEvent(OneBotBaseEvent ev)
    {
        if (destroyed || !Configuration.Enabled || !Configuration.SaveGroupFiles) return;
        if (ev is OneBotNoticeEvent notice && notice.NoticeType == "group_upload" && notice.GroupId > 0 && notice.File != null)
        {
            var client = chat?.Client;
            if (client != null && ParseIds(Configuration.Groups).Contains(notice.GroupId))
                liveQueue.Writer.TryWrite(new LiveJob(null, notice, client));
        }
    }

    void AttachClientEvents()
    {
        var current = chat?.Client;
        if (ReferenceEquals(current, observedClient)) return;
        if (observedClient != null) observedClient.EventReceived -= OnOneBotEvent;
        observedClient = current;
        if (observedClient != null) observedClient.EventReceived += OnOneBotEvent;
    }

    protected override Task OnUpdate()
    {
        if (destroyed) return Task.CompletedTask;
        if (chat == null)
        {
            if (!resolving)
            {
                resolving = true;
                _ = Task.Run(() =>
                {
                    try { chat = ChatActivity.Container.Instances.OfType<QChatService>().FirstOrDefault(); }
                    catch (Exception ex) { logger.LogWarning("[群媒体追溯留档] 等待 QQ 服务：{Err}", ex.Message); }
                    finally { resolving = false; }
                });
            }
            return Task.CompletedTask;
        }

        AttachClientEvents();
        bool connected = chat.IsConnected;
        if (connected && !wasConnected)
        {
            wasConnected = true;
            SetStatus("QQ 已连接，监听中");
            if (Configuration.Enabled && Configuration.AutoCatchupOnStartup)
            {
                StartCatchup(isAuto: true);
            }
        }
        else if (!connected && wasConnected)
        {
            wasConnected = false;
            SetStatus("QQ 连接断开，等待重连");
        }

        int dedupHours = Math.Clamp(Configuration.DeduplicateIntervalHours, 0, 720);
        if (Configuration.Enabled && dedupHours > 0 && !IsScanning)
        {
            var now = DateTimeOffset.UtcNow;
            if (nextDeduplicateAt == DateTimeOffset.MinValue)
                nextDeduplicateAt = now.AddHours(dedupHours);
            else if (now >= nextDeduplicateAt)
            {
                nextDeduplicateAt = now.AddHours(dedupHours);
                StartDiskDeduplicate(isAuto: true);
            }
        }
        return Task.CompletedTask;
    }

    public void StartBackwardTrace(long? targetGroup = null)
    {
        StartScanTask("向前历史追溯", ct => RunBackwardTraceAsync(targetGroup, ct), requireQq: true);
    }

    public void StartCatchup(bool isAuto = false, long? targetGroup = null)
    {
        StartScanTask(isAuto ? "启动自动增量补录" : "手动增量补录", ct => RunCatchupAsync(targetGroup, ct), requireQq: true);
    }

    public void StartDiskDeduplicate(bool isAuto = false)
    {
        StartScanTask(isAuto ? "定时低开销去重" : "手动低开销去重", ct => RunDiskDeduplicateAsync(ct), requireQq: false);
    }

    public void StartGroupFilesSync()
    {
        StartScanTask("全量同步群文件", ct => RunGroupFilesOnlyAsync(ct), requireQq: true);
    }

    public void StopScan()
    {
        lock (gate)
        {
            if (scanCts != null && !scanCts.IsCancellationRequested)
            {
                scanCts.Cancel();
                Log("已请求停止当前追溯/补录任务");
            }
        }
    }

    void StartScanTask(string label, Func<CancellationToken, Task> runner, bool requireQq = true)
    {
        lock (gate)
        {
            if (destroyed) return;
            if (scanTask != null && !scanTask.IsCompleted)
            {
                Log($"已有任务运行中，跳过启动「{label}」");
                return;
            }
            if (requireQq && (chat == null || !chat.IsConnected || chat.Client == null))
            {
                SetStatus("QQ 未连接，无法执行" + label);
                Log($"QQ 未连接，无法执行「{label}」");
                return;
            }
            scanCts?.Dispose();
            scanCts = CancellationTokenSource.CreateLinkedTokenSource(destroyCts.Token);
            var token = scanCts.Token;
            SetStatus($"正在执行：{label}");
            scanTask = Task.Run(async () =>
            {
                try
                {
                    await runner(token);
                }
                catch (OperationCanceledException)
                {
                    Log($"「{label}」已取消");
                    SetStatus("任务已取消，监听中");
                }
                catch (Exception ex)
                {
                    Log($"「{label}」异常：{ex.Message}");
                    SetStatus("任务异常，监听中");
                }
            }, token);
        }
    }

    async Task LiveWorkerLoop(CancellationToken ct)
    {
        var reader = liveQueue.Reader;
        try
        {
            while (await reader.WaitToReadAsync(ct))
            {
                while (reader.TryRead(out var job))
                {
                    if (!Configuration.Enabled || store == null) continue;
                    if (job.Notice != null)
                    {
                        var notice = job.Notice;
                        var f = notice.File!;
                        try
                        {
                            long uploadTime = notice.Time > 0 ? notice.Time : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                            if (await SaveGroupFileEntryAsync(job.Client, notice.GroupId, f.Id, f.BusId, f.Name, f.Size, uploadTime, notice.UserId, f.Url, ct))
                                Log($"实时监听：群 {notice.GroupId} 新上传群文件「{f.Name}」已留档");
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                        catch (Exception ex) { Log($"实时群文件处理异常：{ex.Message}"); }
                        continue;
                    }
                    if (job.Event == null) continue;
                    try
                    {
                        var items = await MediaExtractor.ExtractFromEventAsync(job.Event, job.Client, Configuration, ct);
                        long msgTime = job.Event.Time > 0 ? job.Event.Time : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        var chatKinds = MediaExtractor.EnabledKinds(Configuration).Where(k => k != MediaKind.GroupFile).ToArray();
                        store.UpdateCoverageWindow(job.Event.GroupId, chatKinds, msgTime, 0);
                        store.UpdateCursor(job.Event.GroupId, latestTime: msgTime);

                        if (items.Count == 0) continue;
                        int saved = 0;
                        foreach (var item in items)
                        {
                            if (await SaveItemAsync(item, job.Client, job.Event.GroupId, job.Event.MessageId, 0, msgTime, job.Event.UserId, ct))
                                saved++;
                        }
                        if (saved > 0)
                            Log($"实时监听：群 {job.Event.GroupId} 新留档 {saved} 个媒体");
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                    catch (Exception ex)
                    {
                        Log($"实时处理群 {job.Event.GroupId} 异常：{ex.Message}");
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    async Task RunCatchupAsync(long? targetGroup, CancellationToken ct)
    {
        var client = chat?.Client;
        if (client == null || store == null) return;
        long[] groups = targetGroup.HasValue ? new[] { targetGroup.Value } : ParseIds(Configuration.Groups);
        if (groups.Length == 0)
        {
            Log("未配置监听群号，跳过增量补录");
            SetStatus("未配置群号");
            return;
        }

        int pageSize = Math.Clamp(Configuration.HistoryPageSize, 5, 50);
        int delayMs = Math.Clamp(Configuration.HistoryPageDelayMs, 100, 5000);
        var enabledKinds = MediaExtractor.EnabledKinds(Configuration).Where(k => k != MediaKind.GroupFile).ToArray();
        int totalSaved = 0;

        foreach (long gid in groups)
        {
            ct.ThrowIfCancellationRequested();
            var cursor = store.GetCursor(gid);
            long stopSeq = cursor.LatestSeq;
            long stopTime = cursor.LatestTime;
            long? nextSeq = null;
            long maxSeqSeen = stopSeq;
            long maxTimeSeen = stopTime;
            int pages = 0;
            int groupSaved = 0;

            Log($"群 {gid} 开始增量补录（上次最新位置 seq={stopSeq}）");
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var msgs = await FetchHistoryPageAsync(client, gid, nextSeq, pageSize);
                if (msgs.Count == 0) break;
                pages++;

                long pageMinSeq = long.MaxValue;
                bool reachedKnown = false;

                foreach (var msg in msgs)
                {
                    ct.ThrowIfCancellationRequested();
                    long seq = ExtractSeq(msg);
                    long mTime = MediaExtractor.GetLong(msg, "time");
                    long msgId = MediaExtractor.GetLong(msg, "message_id");
                    long senderId = MediaExtractor.GetLong(msg, "user_id");

                    if (seq > 0 && seq < pageMinSeq) pageMinSeq = seq;
                    if (seq > maxSeqSeen) maxSeqSeen = seq;
                    if (mTime > maxTimeSeen) maxTimeSeen = mTime;

                    if (stopSeq > 0 && seq > 0 && seq <= stopSeq)
                    {
                        reachedKnown = true;
                        continue;
                    }
                    if (stopSeq == 0 && stopTime > 0 && mTime > 0 && mTime < stopTime)
                    {
                        reachedKnown = true;
                        continue;
                    }

                    store.UpdateCoverageWindow(gid, enabledKinds, mTime, seq);
                    var items = await MediaExtractor.ExtractFromHistoryMessageAsync(msg, client, Configuration, ct);
                    foreach (var item in items)
                    {
                        if (await SaveItemAsync(item, client, gid, msgId, seq, mTime, senderId, ct))
                        {
                            groupSaved++;
                            totalSaved++;
                        }
                    }
                }

                if (maxSeqSeen > 0 || maxTimeSeen > 0)
                    store.UpdateCursor(gid, latestSeq: maxSeqSeen, latestTime: maxTimeSeen);

                if (groupSaved > 0 || pages % 5 == 0)
                    Log($"群 {gid} 增量补录第 {pages} 页：本页 {msgs.Count} 条消息，本群累计新增 {groupSaved} 个媒体");

                if (reachedKnown || pageMinSeq == long.MaxValue || (nextSeq.HasValue && pageMinSeq >= nextSeq.Value) || pages >= 200)
                    break;

                nextSeq = pageMinSeq;
                SetStatus($"增量补录中：群 {gid} 第 {pages} 页，已存 {totalSaved} 个");
                await Task.Delay(delayMs, ct);
            }

            Log($"群 {gid} 增量补录完成：共扫描 {pages} 页，新增留档 {groupSaved} 个");
            if (Configuration.SaveGroupFiles)
            {
                int gfSaved = await SyncGroupFilesAsync(client, gid, ct);
                totalSaved += gfSaved;
            }
        }

        SetStatus($"增量补录完成（新增 {totalSaved} 个），监听中");
    }

    async Task RunBackwardTraceAsync(long? targetGroup, CancellationToken ct)
    {
        var client = chat?.Client;
        if (client == null || store == null) return;
        long[] groups = targetGroup.HasValue ? new[] { targetGroup.Value } : ParseIds(Configuration.Groups);
        if (groups.Length == 0)
        {
            Log("未配置追溯群号，请先填写群号并保存");
            SetStatus("未配置群号");
            return;
        }

        int pageSize = Math.Clamp(Configuration.HistoryPageSize, 5, 50);
        int maxPages = Math.Clamp(Configuration.HistoryMaxPages, 0, 5000);
        int delayMs = Math.Clamp(Configuration.HistoryPageDelayMs, 100, 5000);
        var enabledKinds = MediaExtractor.EnabledKinds(Configuration).Where(k => k != MediaKind.GroupFile).ToArray();
        int totalSaved = 0;

        foreach (long gid in groups)
        {
            ct.ThrowIfCancellationRequested();
            var cursor = store.GetCursor(gid);
            long? nextSeq = cursor.EarliestSeq > 0 ? cursor.EarliestSeq : null;
            int pages = 0;
            int groupSaved = 0;
            bool exhausted = false;

            Log($"群 {gid} 开始向前历史追溯（起点 seq={(nextSeq?.ToString() ?? "最新")}）");
            while (maxPages == 0 || pages < maxPages)
            {
                ct.ThrowIfCancellationRequested();
                var msgs = await FetchHistoryPageAsync(client, gid, nextSeq, pageSize);
                if (msgs.Count == 0)
                {
                    exhausted = true;
                    break;
                }
                pages++;

                long pageMinSeq = long.MaxValue;
                long pageMinTime = long.MaxValue;
                long pageMaxSeq = 0;
                long pageMaxTime = 0;
                int newMsgsInPage = 0;

                foreach (var msg in msgs)
                {
                    ct.ThrowIfCancellationRequested();
                    long seq = ExtractSeq(msg);
                    long mTime = MediaExtractor.GetLong(msg, "time");
                    long msgId = MediaExtractor.GetLong(msg, "message_id");
                    long senderId = MediaExtractor.GetLong(msg, "user_id");

                    if (nextSeq.HasValue && seq > 0 && seq >= nextSeq.Value)
                        continue;

                    newMsgsInPage++;
                    if (seq > 0 && seq < pageMinSeq) pageMinSeq = seq;
                    if (mTime > 0 && mTime < pageMinTime) pageMinTime = mTime;
                    if (seq > pageMaxSeq) pageMaxSeq = seq;
                    if (mTime > pageMaxTime) pageMaxTime = mTime;

                    store.UpdateCoverageWindow(gid, enabledKinds, mTime, seq);
                    var items = await MediaExtractor.ExtractFromHistoryMessageAsync(msg, client, Configuration, ct);
                    foreach (var item in items)
                    {
                        if (await SaveItemAsync(item, client, gid, msgId, seq, mTime, senderId, ct))
                        {
                            groupSaved++;
                            totalSaved++;
                        }
                    }
                }

                if (pageMinSeq != long.MaxValue || pageMinTime != long.MaxValue)
                {
                    store.UpdateCursor(
                        gid,
                        earliestSeq: pageMinSeq == long.MaxValue ? null : pageMinSeq,
                        earliestTime: pageMinTime == long.MaxValue ? null : pageMinTime,
                        latestSeq: pageMaxSeq > 0 ? pageMaxSeq : null,
                        latestTime: pageMaxTime > 0 ? pageMaxTime : null
                    );
                }

                string pageRange = pageMinSeq != long.MaxValue ? $"seq {pageMinSeq}~{pageMaxSeq}" : $"{msgs.Count} 条";
                Log($"群 {gid} 向前追溯第 {pages} 页（{pageRange}）：本群累计新增 {groupSaved} 个媒体");
                SetStatus($"历史追溯中：群 {gid} 第 {pages} 页，已存 {totalSaved} 个");

                if (newMsgsInPage == 0 || pageMinSeq == long.MaxValue)
                {
                    exhausted = true;
                    break;
                }

                nextSeq = pageMinSeq;
                await Task.Delay(delayMs, ct);
            }

            if (exhausted)
                store.UpdateCursor(gid, exhausted: true);

            Log($"群 {gid} 向前追溯结束：扫描 {pages} 页，新增留档 {groupSaved} 个{(exhausted ? "（已到当前可拉取尽头）" : "")}");
        }

        SetStatus($"历史追溯完成（新增 {totalSaved} 个），监听中");
    }

    static long ExtractSeq(JsonElement msg)
    {
        long seq = MediaExtractor.GetLong(msg, "message_seq");
        if (seq > 0) return seq;
        seq = MediaExtractor.GetLong(msg, "real_seq");
        if (seq > 0) return seq;
        return MediaExtractor.GetLong(msg, "message_id");
    }

    async Task<List<JsonElement>> FetchHistoryPageAsync(OneBotClient client, long groupId, long? messageSeq, int count)
    {
        object args = messageSeq is null or <= 0
            ? new { group_id = groupId, count }
            : new { group_id = groupId, message_seq = messageSeq.Value, count };

        JsonElement raw = await client.CallActionRawAsync("get_group_msg_history", args, 30);
        if (!raw.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return new List<JsonElement>();
        if (!data.TryGetProperty("messages", out var msgs) || msgs.ValueKind != JsonValueKind.Array)
            return new List<JsonElement>();

        var list = new List<JsonElement>();
        foreach (var item in msgs.EnumerateArray()) list.Add(item.Clone());
        return list;
    }

    async Task<bool> SaveItemAsync(
        ExtractedMedia item,
        OneBotClient client,
        long groupId,
        long msgId,
        long msgSeq,
        long msgTime,
        long senderId,
        CancellationToken ct)
    {
        if (store == null) return false;
        bool dedup = Configuration.DeduplicateByRecord;
        if (store.IsAlreadyRecorded(item.ProtoKeys, dedup, out _))
            return false;

        long maxBytes = Math.Clamp(Configuration.MaxFileMb, 1, 1024) * 1024L * 1024L;
        var (bytes, resolvedName) = await MediaExtractor.FetchBytesAsync(item, client, Http, maxBytes, ct);
        if (bytes == null || bytes.Length == 0)
        {
            Log($"[跳过] 群 {groupId} {ArchiveStore.KindLabel(item.Kind)}（msg={msgId}）：无法下载或超过上限 {Configuration.MaxFileMb} MB");
            return false;
        }

        string sha = ArchiveStore.Sha256Hex(bytes);
        if (store.IsShaRecorded(sha, dedup, out var existingPath))
        {
            if (existingPath != null)
                store.RegisterAliases(item.ProtoKeys, sha, existingPath);
            return false;
        }

        string root = string.IsNullOrWhiteSpace(Configuration.SaveRoot)
            ? Path.Combine(AlifePath.StorageFolderPath, Character.StorageKey, "QQMediaArchive", "Files")
            : Configuration.SaveRoot.Trim();

        string ext = MediaExtractor.DetectExtension(bytes, resolvedName, item.Kind);
        MediaKind actualKind = item.Kind;
        if (actualKind == MediaKind.Image && ext == ".gif")
        {
            actualKind = MediaKind.Gif;
            if (!Configuration.SaveGifs) return false;
        }

        string folder = Path.Combine(root, groupId.ToString(), ArchiveStore.KindFolder(actualKind));
        Directory.CreateDirectory(folder);

        string timePart = msgTime > 0
            ? DateTimeOffset.FromUnixTimeSeconds(msgTime).ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMdd_HHmmss")
            : DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string fileName = $"{timePart}_{senderId}_{msgId}_{sha[..8]}{ext}";
        string targetPath = Path.Combine(folder, fileName);

        string tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(tempPath, bytes, ct);
            File.Move(tempPath, targetPath, true);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }

        store.RecordSaved(sha, item.ProtoKeys, groupId, actualKind, msgId, msgSeq, msgTime, senderId, resolvedName, targetPath, bytes.Length);
        AppendDumpManifest(folder, groupId, actualKind, msgId, msgSeq, msgTime, senderId, resolvedName, sha, bytes.Length, fileName);
        double kb = bytes.Length / 1024.0;
        string sizeStr = kb >= 1024 ? $"{kb / 1024.0:F2} MB" : $"{kb:F1} KB";
        Log($"[已存] 群 {groupId} | {ArchiveStore.KindLabel(actualKind)} | {fileName}（{sizeStr}）");
        return true;
    }

    static void AppendDumpManifest(
        string folder,
        long groupId,
        MediaKind kind,
        long msgId,
        long msgSeq,
        long msgTime,
        long senderId,
        string originalName,
        string sha256,
        long bytes,
        string savedFile)
    {
        try
        {
            string timeText = msgTime > 0
                ? DateTimeOffset.FromUnixTimeSeconds(msgTime).ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss")
                : "";
            string line = JsonSerializer.Serialize(new
            {
                saved_file = savedFile,
                group_id = groupId,
                media_type = ArchiveStore.KindLabel(kind),
                msg_time = timeText,
                msg_timestamp = msgTime,
                msg_id = msgId,
                msg_seq = msgSeq,
                sender_id = senderId,
                original_name = originalName,
                sha256,
                bytes,
                dumped_at = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss")
            }, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

            File.AppendAllText(Path.Combine(folder, "转存信息.jsonl"), line + Environment.NewLine, Encoding.UTF8);
        }
        catch
        {
            // Manifest write failure must not abort media archiving.
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:F1} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:F1} MB";
        return $"{mb / 1024.0:F2} GB";
    }

    long ResolvePrimaryGroup()
    {
        var p = ParseIds(Configuration.PrimaryGroup);
        if (p.Length > 0) return p[0];
        var all = ParseIds(Configuration.Groups);
        return all.Length > 0 ? all[0] : 0;
    }

    static bool TryParseLocation(string root, string filePath, out long groupId, out MediaKind kind)
    {
        groupId = 0;
        kind = MediaKind.Image;
        string rel = Path.GetRelativePath(root, filePath);
        string[] parts = rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || !long.TryParse(parts[0], out groupId)) return false;
        kind = parts[1] switch
        {
            "图片" => MediaKind.Image,
            "动图" => MediaKind.Gif,
            "表情包" => MediaKind.EmojiPack,
            "视频" => MediaKind.Video,
            "合并转发" => MediaKind.Forward,
            "群文件" => MediaKind.GroupFile,
            _ => MediaKind.Image
        };
        return true;
    }

    async Task RunDiskDeduplicateAsync(CancellationToken ct)
    {
        string root = string.IsNullOrWhiteSpace(Configuration.SaveRoot)
            ? Path.Combine(AlifePath.StorageFolderPath, Character.StorageKey, "QQMediaArchive", "Files")
            : Configuration.SaveRoot.Trim();

        if (!Directory.Exists(root))
        {
            Log("保存目录尚不存在，无需去重");
            SetStatus(chat?.IsConnected == true ? "QQ 已连接，监听中" : "等待 QQ 连接");
            return;
        }

        long primaryGroup = ResolvePrimaryGroup();
        Log($"开始低开销去重（主群优先：{(primaryGroup > 0 ? primaryGroup.ToString() : "无")}，同群非转发及最早发送优先）：先按大小初筛，再流式比对 SHA256");

        var bySize = new Dictionary<long, List<(FileInfo Info, long GroupId, MediaKind Kind)>>();
        int scanned = 0;
        long totalBytesBefore = 0;

        foreach (string filePath in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(filePath);
            if (name.Equals("转存信息.jsonl", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("archive.db", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists || info.Length <= 0) continue;
                TryParseLocation(root, filePath, out long gid, out var kind);
                if (!bySize.TryGetValue(info.Length, out var list))
                    bySize[info.Length] = list = new List<(FileInfo, long, MediaKind)>();
                list.Add((info, gid, kind));
                scanned++;
                totalBytesBefore += info.Length;
            }
            catch { }
        }

        int candidates = 0;
        int removed = 0;
        long freedBytes = 0;

        foreach (var kv in bySize)
        {
            if (kv.Value.Count < 2) continue;
            candidates += kv.Value.Count;

            // Priority: 1. Primary group -> 2. Non-forward original -> 3. Earliest timestamp (filename prefix) -> 4. Creation time
            var ordered = kv.Value
                .OrderBy(x => primaryGroup > 0 && x.GroupId == primaryGroup ? 0 : 1)
                .ThenBy(x => x.Kind == MediaKind.Forward ? 1 : 0)
                .ThenBy(x => x.Info.Name, StringComparer.Ordinal)
                .ThenBy(x => x.Info.CreationTimeUtc)
                .ToList();

            var seenHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in ordered)
            {
                ct.ThrowIfCancellationRequested();
                string? sha = await ComputeFileSha256Async(item.Info.FullName, ct);
                if (sha == null) continue;

                if (seenHashes.TryGetValue(sha, out var keptPath))
                {
                    try
                    {
                        long len = item.Info.Length;
                        item.Info.Delete();
                        removed++;
                        freedBytes += len;
                        store?.RegisterAliases(Array.Empty<string>(), sha, keptPath);
                    }
                    catch { }
                }
                else
                {
                    seenHashes[sha] = item.Info.FullName;
                }
                await Task.Delay(5, ct);
            }
        }

        // Sync post-dedup on-disk counts & byte totals back to SQLite coverage
        if (store != null)
        {
            var diskStats = new Dictionary<long, Dictionary<MediaKind, (long Count, long Bytes)>>();
            foreach (string filePath in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                string name = Path.GetFileName(filePath);
                if (name.Equals("转存信息.jsonl", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("archive.db", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!TryParseLocation(root, filePath, out long gid, out var kind) || gid <= 0) continue;
                try
                {
                    long len = new FileInfo(filePath).Length;
                    if (!diskStats.TryGetValue(gid, out var map))
                        diskStats[gid] = map = new Dictionary<MediaKind, (long, long)>();
                    var prev = map.TryGetValue(kind, out var cur) ? cur : (0L, 0L);
                    map[kind] = (prev.Item1 + 1, prev.Item2 + len);
                }
                catch { }
            }
            foreach (long gid in ParseIds(Configuration.Groups))
            {
                store.SyncDiskStats(gid, diskStats.TryGetValue(gid, out var map) ? map : new Dictionary<MediaKind, (long, long)>());
            }
        }

        double pct = totalBytesBefore > 0 ? freedBytes * 100.0 / totalBytesBefore : 0.0;
        string summary = $"扫描 {scanned} 个（原总计 {FormatBytes(totalBytesBefore)}），清理重复 {removed} 个，释放 {FormatBytes(freedBytes)}（节省 {pct:F2}%）";
        lock (gate)
        {
            lastDeduplicateAt = DateTimeOffset.UtcNow;
            lastDeduplicateSummary = summary;
            int dedupHours = Math.Clamp(Configuration.DeduplicateIntervalHours, 0, 720);
            if (dedupHours > 0) nextDeduplicateAt = lastDeduplicateAt.AddHours(dedupHours);
        }
        Log($"低开销去重完成：{summary}（同大小复核 {candidates} 个）");
        SetStatus($"去重完成（清理 {removed} 个，节省 {pct:F2}%），" + (chat?.IsConnected == true ? "监听中" : "等待 QQ 连接"));
    }

    static async Task<string?> ComputeFileSha256Async(string path, CancellationToken ct)
    {
        try
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            byte[] buf = new byte[65536];
            int n;
            while ((n = await fs.ReadAsync(buf, ct)) > 0)
            {
                sha.TransformBlock(buf, 0, n, null, 0);
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return sha.Hash != null ? Convert.ToHexString(sha.Hash).ToLowerInvariant() : null;
        }
        catch { return null; }
    }

    async Task RunGroupFilesOnlyAsync(CancellationToken ct)
    {
        var client = chat?.Client;
        if (client == null || store == null) return;
        long[] groups = ParseIds(Configuration.Groups);
        if (groups.Length == 0)
        {
            Log("未配置监听群号，跳过同步群文件");
            SetStatus("未配置群号");
            return;
        }
        int totalSaved = 0;
        foreach (long gid in groups)
        {
            ct.ThrowIfCancellationRequested();
            totalSaved += await SyncGroupFilesAsync(client, gid, ct);
        }
        SetStatus($"群文件同步完成（新增 {totalSaved} 个），监听中");
    }

    async Task<int> SyncGroupFilesAsync(OneBotClient client, long groupId, CancellationToken ct)
    {
        if (store == null) return 0;
        Log($"群 {groupId} 开始同步历史群文件...");
        int saved = 0;
        int scanned = 0;
        var visitedFolders = new HashSet<string>(StringComparer.Ordinal);
        var pendingFolders = new Queue<string>();

        try
        {
            JsonElement rootResp = await client.CallActionRawAsync("get_group_root_files", new { group_id = groupId }, 30);
            if (rootResp.TryGetProperty("data", out var rootData))
            {
                if (rootData.ValueKind == JsonValueKind.Object)
                {
                    if (rootData.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var f in filesEl.EnumerateArray())
                        {
                            ct.ThrowIfCancellationRequested();
                            scanned++;
                            if (await ProcessGroupFileJsonAsync(client, groupId, f, ct)) saved++;
                        }
                    }
                    if (rootData.TryGetProperty("folders", out var foldersEl) && foldersEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var folder in foldersEl.EnumerateArray())
                        {
                            string fid = MediaExtractor.GetStr(folder, "folder_id");
                            if (fid.Length == 0) fid = MediaExtractor.GetStr(folder, "folder");
                            if (fid.Length > 0 && visitedFolders.Add(fid))
                                pendingFolders.Enqueue(fid);
                        }
                    }
                }
                else if (rootData.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in rootData.EnumerateArray())
                    {
                        ct.ThrowIfCancellationRequested();
                        scanned++;
                        if (await ProcessGroupFileJsonAsync(client, groupId, f, ct)) saved++;
                    }
                }
            }

            while (pendingFolders.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string folderId = pendingFolders.Dequeue();
                string cleanId = folderId.TrimStart('/');
                if (cleanId.Length == 0) cleanId = "/";
                JsonElement subResp = await client.CallActionRawAsync("get_group_files_by_folder", new { group_id = groupId, folder_id = cleanId }, 30);
                if (subResp.TryGetProperty("data", out var subData))
                {
                    if (subData.ValueKind == JsonValueKind.Object && subData.TryGetProperty("files", out var subFiles) && subFiles.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var f in subFiles.EnumerateArray())
                        {
                            ct.ThrowIfCancellationRequested();
                            scanned++;
                            if (await ProcessGroupFileJsonAsync(client, groupId, f, ct)) saved++;
                        }
                    }
                    else if (subData.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var f in subData.EnumerateArray())
                        {
                            ct.ThrowIfCancellationRequested();
                            scanned++;
                            if (await ProcessGroupFileJsonAsync(client, groupId, f, ct)) saved++;
                        }
                    }
                }
                await Task.Delay(250, ct);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log($"群 {groupId} 同步群文件异常：{ex.Message}");
        }

        Log($"群 {groupId} 群文件同步完成：共检查 {scanned} 个文件，新增留档 {saved} 个");
        return saved;
    }

    async Task<bool> ProcessGroupFileJsonAsync(OneBotClient client, long groupId, JsonElement f, CancellationToken ct)
    {
        string fileId = MediaExtractor.GetStr(f, "file_id");
        if (fileId.Length == 0) fileId = MediaExtractor.GetStr(f, "id");
        if (fileId.Length == 0) return false;

        string fileName = MediaExtractor.GetStr(f, "file_name");
        if (fileName.Length == 0) fileName = MediaExtractor.GetStr(f, "name");
        if (fileName.Length == 0) fileName = fileId;

        long busid = MediaExtractor.GetLong(f, "busid");
        long size = MediaExtractor.GetLong(f, "file_size");
        if (size <= 0) size = MediaExtractor.GetLong(f, "size");
        long uploadTime = MediaExtractor.GetLong(f, "upload_time");
        if (uploadTime <= 0) uploadTime = MediaExtractor.GetLong(f, "modify_time");
        if (uploadTime <= 0) uploadTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long uploader = MediaExtractor.GetLong(f, "uploader");
        if (uploader <= 0) uploader = MediaExtractor.GetLong(f, "uploader_uin");
        string directUrl = MediaExtractor.GetStr(f, "url");

        return await SaveGroupFileEntryAsync(client, groupId, fileId, busid, fileName, size, uploadTime, uploader, directUrl, ct);
    }

    async Task<bool> SaveGroupFileEntryAsync(
        OneBotClient client,
        long groupId,
        string fileId,
        long busid,
        string fileName,
        long fileSize,
        long uploadTime,
        long uploaderId,
        string? directUrl,
        CancellationToken ct)
    {
        if (store == null || string.IsNullOrWhiteSpace(fileId)) return false;

        store.UpdateCoverageWindow(groupId, new[] { MediaKind.GroupFile }, uploadTime, 0);
        if (Configuration.GroupFileMediaOnly && !MediaExtractor.IsMediaFileName(fileName))
            return false;

        long maxBytes = Math.Clamp(Configuration.MaxFileMb, 1, 1024) * 1024L * 1024L;
        if (fileSize > maxBytes)
        {
            Log($"[跳过] 群 {groupId} 群文件「{fileName}」超过单文件上限 {Configuration.MaxFileMb} MB");
            return false;
        }

        string[] protoKeys = new[] { $"gfile:{groupId}:{fileId}" };
        bool dedup = Configuration.DeduplicateByRecord;
        if (store.IsAlreadyRecorded(protoKeys, dedup, out _))
            return false;

        string? url = !string.IsNullOrWhiteSpace(directUrl)
            ? directUrl
            : await MediaExtractor.GetGroupFileUrlAsync(client, groupId, fileId, busid);
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            Log($"[跳过] 群 {groupId} 群文件「{fileName}」未能获取下载链接");
            return false;
        }

        byte[]? bytes = await MediaExtractor.DownloadDirectAsync(uri, Http, maxBytes, ct);
        if (bytes == null || bytes.Length == 0)
        {
            Log($"[跳过] 群 {groupId} 群文件「{fileName}」下载失败或超过上限 {Configuration.MaxFileMb} MB");
            return false;
        }

        string sha = ArchiveStore.Sha256Hex(bytes);
        if (store.IsShaRecorded(sha, dedup, out var existingPath))
        {
            if (existingPath != null)
                store.RegisterAliases(protoKeys, sha, existingPath);
            return false;
        }

        string root = string.IsNullOrWhiteSpace(Configuration.SaveRoot)
            ? Path.Combine(AlifePath.StorageFolderPath, Character.StorageKey, "QQMediaArchive", "Files")
            : Configuration.SaveRoot.Trim();

        string folder = Path.Combine(root, groupId.ToString(), ArchiveStore.KindFolder(MediaKind.GroupFile));
        Directory.CreateDirectory(folder);

        string timePart = uploadTime > 0
            ? DateTimeOffset.FromUnixTimeSeconds(uploadTime).ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMdd_HHmmss")
            : DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string safeOrig = SanitizeFileName(fileName);
        string savedName = $"{timePart}_{uploaderId}_{sha[..8]}_{safeOrig}";
        string targetPath = Path.Combine(folder, savedName);

        string tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(tempPath, bytes, ct);
            File.Move(tempPath, targetPath, true);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }

        store.RecordSaved(sha, protoKeys, groupId, MediaKind.GroupFile, 0, 0, uploadTime, uploaderId, fileName, targetPath, bytes.Length);
        AppendDumpManifest(folder, groupId, MediaKind.GroupFile, 0, 0, uploadTime, uploaderId, fileName, sha, bytes.Length, savedName);
        Log($"[已存] 群 {groupId} | 群文件 | {savedName}（{FormatBytes(bytes.Length)}）");
        return true;
    }

    static string SanitizeFileName(string name)
    {
        string clean = Path.GetFileName(name ?? "").Trim();
        if (clean.Length == 0) clean = "file";
        foreach (char c in Path.GetInvalidFileNameChars())
            clean = clean.Replace(c, '_');
        return clean.Length > 100 ? clean[^100..] : clean;
    }

    protected override async Task OnDestroy()
    {
        destroyed = true;
        if (observedClient != null) observedClient.EventReceived -= OnOneBotEvent;
        observedClient = null;
        routeLease?.Dispose();
        liveQueue.Writer.TryComplete();
        destroyCts.Cancel();
        if (scanTask != null) { try { await scanTask; } catch { } }
        if (liveWorker != null) { try { await liveWorker; } catch { } }
        scanCts?.Dispose();
        destroyCts.Dispose();
        store?.Dispose();
        store = null;
    }
}
