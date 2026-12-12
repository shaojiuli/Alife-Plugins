using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Alife.Foundation;
using Alife.Framework;
using Microsoft.Extensions.Logging;
using Microsoft.SemanticKernel.Agents;
using Microsoft.SemanticKernel.ChatCompletion;
using QQSuite.Core;

namespace Local.QQMailWatcher;

public sealed record PendingQqMailMessage(long Id, long TargetQq, string Text);

public sealed class MailWatcherState
{
    public long LastSeenUid { get; set; }
    public long Sequence { get; set; }
    public string LastStatus { get; set; } = "等待启动";
    public string LastMatchedSubject { get; set; } = "暂无";
    public string LastMatchedTime { get; set; } = "暂无";
    public List<PendingQqMailMessage> Pending { get; set; } = new();
}

[Module(
    "QQ邮箱实时监听提醒",
    "通过 IMAP IDLE 实时监听指定发件人邮件，立即发送原文并独立调用模型翻译及换算北京时间，直接私信推送到指定 QQ 好友。",
    editorUI: typeof(MailWatcherUI),
    defaultCategory: "QQ 独立扩展")]
public sealed class QQMailWatcher(ILogger<QQMailWatcher> logger)
    : ChatBehaviour, IConfigurable<MailWatcherConfig>
{
    public MailWatcherConfig Configuration { get; set; } = new();

    readonly object gate = new();
    readonly CancellationTokenSource lifetime = new();
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(60) };

    CancellationTokenSource? sessionCts;
    Task? idleWorker;
    Task? flushWorker;
    MailWatcherState state = new();
    string stateFile = "";
    string activeCredSignature = "";
    volatile bool stopped;

    public string Status { get { lock (gate) return state.LastStatus; } }
    public string LastMatchedSubject { get { lock (gate) return state.LastMatchedSubject; } }
    public string LastMatchedTime { get { lock (gate) return state.LastMatchedTime; } }
    public long LastSeenUid { get { lock (gate) return state.LastSeenUid; } }
    public int PendingCount { get { lock (gate) return state.Pending.Count; } }

    protected override Task OnAwake()
    {
        stateFile = Path.Combine(AlifePath.StorageFolderPath, Character.StorageKey, "QQMailWatcher", "state.json");
        try
        {
            if (File.Exists(stateFile))
                state = JsonSerializer.Deserialize<MailWatcherState>(File.ReadAllText(stateFile)) ?? new();
        }
        catch (Exception ex)
        {
            logger.LogWarning("[QQ邮箱监听] 状态文件读取失败：{Type}", ex.GetType().Name);
        }
        state.Pending ??= new();

        idleWorker = RunIdleSupervisorAsync();
        flushWorker = RunFlushLoopAsync();
        return Task.CompletedTask;
    }

    public void RestartWatcher()
    {
        lock (gate)
        {
            try { sessionCts?.Cancel(); } catch { }
        }
    }

    string CredSignature()
        => $"{Configuration.Enabled}|{Configuration.ImapHost}|{Configuration.ImapPort}|{Configuration.EmailAddress}|{Configuration.ImapAuthCode}";

    void SetStatus(string text)
    {
        lock (gate)
        {
            state.LastStatus = $"{ChinaNow():MM-dd HH:mm:ss} {text}";
            SaveState();
        }
    }

    static DateTimeOffset ChinaNow() => DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));

    void SaveState()
    {
        if (string.IsNullOrEmpty(stateFile)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(stateFile)!);
            File.WriteAllText(stateFile + ".tmp", JsonSerializer.Serialize(state));
            File.Move(stateFile + ".tmp", stateFile, true);
        }
        catch (Exception ex)
        {
            logger.LogWarning("[QQ邮箱监听] 状态保存失败：{Type}", ex.GetType().Name);
        }
    }

    async Task RunIdleSupervisorAsync()
    {
        int backoffSeconds = 5;
        while (!lifetime.IsCancellationRequested && !stopped)
        {
            if (!Configuration.Enabled)
            {
                SetStatus("已暂停监听");
                await DelaySafeAsync(TimeSpan.FromSeconds(3), lifetime.Token);
                continue;
            }

            if (string.IsNullOrWhiteSpace(Configuration.EmailAddress) ||
                string.IsNullOrWhiteSpace(Configuration.ImapAuthCode))
            {
                SetStatus("未配置 QQ 邮箱或 16 位 IMAP 授权码");
                await DelaySafeAsync(TimeSpan.FromSeconds(5), lifetime.Token);
                continue;
            }

            using var localCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            lock (gate)
            {
                sessionCts = localCts;
                activeCredSignature = CredSignature();
            }

            try
            {
                await using var imap = new ImapIdleClient();
                SetStatus($"正在连接 {Configuration.ImapHost}:{Configuration.ImapPort}…");
                await imap.ConnectAndLoginAsync(
                    Configuration.ImapHost.Trim(),
                    Math.Clamp(Configuration.ImapPort, 1, 65535),
                    Configuration.EmailAddress.Trim(),
                    Configuration.ImapAuthCode.Trim(),
                    localCts.Token);

                var (uidNext, exists) = await imap.SelectInboxAsync(localCts.Token);
                backoffSeconds = 5;

                // First-time baseline: only watch emails arriving after this point.
                lock (gate)
                {
                    if (state.LastSeenUid <= 0)
                    {
                        state.LastSeenUid = uidNext > 1 ? uidNext - 1 : exists;
                        SaveState();
                    }
                }

                // Catch any emails that arrived while disconnected
                await ProcessNewEmailsAsync(imap, localCts.Token);

                while (!localCts.IsCancellationRequested && !stopped)
                {
                    if (CredSignature() != activeCredSignature)
                        break;

                    SetStatus($"实时监听中 (IMAP IDLE) · 基准 UID {LastSeenUid}");
                    bool gotNewMail = await imap.IdleWaitAsync(TimeSpan.FromMinutes(14), localCts.Token);
                    if (gotNewMail)
                        await ProcessNewEmailsAsync(imap, localCts.Token);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested || stopped)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Config changed via RestartWatcher(); reconnect immediately.
                continue;
            }
            catch (Exception ex)
            {
                logger.LogWarning("[QQ邮箱监听] IDLE 连接中断：{Msg}", ex.Message);
                SetStatus($"连接中断（{ex.Message}），{backoffSeconds} 秒后重连");
                await DelaySafeAsync(TimeSpan.FromSeconds(backoffSeconds), lifetime.Token);
                backoffSeconds = Math.Min(backoffSeconds * 2, 60);
            }
            finally
            {
                lock (gate)
                {
                    if (ReferenceEquals(sessionCts, localCts))
                        sessionCts = null;
                }
            }
        }
    }

    async Task ProcessNewEmailsAsync(ImapIdleClient imap, CancellationToken ct)
    {
        long minUid;
        lock (gate) minUid = state.LastSeenUid + 1;

        var uids = await imap.SearchUidsFromAsync(minUid, ct);
        if (uids.Count == 0) return;

        foreach (long uid in uids)
        {
            if (ct.IsCancellationRequested) break;

            string? headerFrom = await imap.FetchHeaderFromAsync(uid, ct);
            bool matched = MatchesSender(headerFrom);

            if (matched)
            {
                var mail = await imap.FetchFullMessageAsync(uid, ct);
                if (mail != null)
                    await HandleMatchedMailAsync(mail, ct);
            }

            lock (gate)
            {
                if (uid > state.LastSeenUid)
                    state.LastSeenUid = uid;
                SaveState();
            }
        }
    }

    bool MatchesSender(string? headerFrom)
    {
        string filter = (Configuration.SenderFilter ?? "").Trim();
        if (string.IsNullOrEmpty(filter)) return true;
        if (string.IsNullOrEmpty(headerFrom)) return false;

        string decodedFrom = MimeParser.DecodeRfc2047(headerFrom);
        var targets = filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return targets.Any(t => decodedFrom.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    async Task HandleMatchedMailAsync(MailMessageData mail, CancellationToken ct)
    {
        long targetQq = Configuration.TargetQq;
        if (targetQq <= 0)
        {
            SetStatus("收到目标邮件，但目标 QQ 号无效");
            return;
        }

        string bodySnippet = mail.Body.Length > 2500 ? mail.Body[..2500] + "\n…(正文过长已截断)" : mail.Body;
        string rawNotice =
            $"【QQ邮箱新邮件 · 原文】\n" +
            $"发件人：{mail.From}\n" +
            $"主题：{mail.Subject}\n" +
            $"邮件时间：{mail.Date}\n" +
            $"接收时间：{ChinaNow():yyyy-MM-dd HH:mm:ss}（北京时间）\n" +
            $"内容：\n{bodySnippet}";

        lock (gate)
        {
            state.LastMatchedSubject = mail.Subject;
            state.LastMatchedTime = ChinaNow().ToString("yyyy-MM-dd HH:mm:ss");
            SaveState();
        }

        // 1. Send original email immediately
        EnqueueAndTriggerFlush(targetQq, rawNotice);

        // 2. Translate & convert time to Beijing time independently
        string translationNotice;
        try
        {
            string aiReply = await TranslateAndConvertTimeAsync(mail, ct);
            translationNotice = $"【QQ邮箱新邮件 · 翻译与北京时间】\n主题：{mail.Subject}\n\n{aiReply}";
        }
        catch (Exception ex)
        {
            logger.LogWarning("[QQ邮箱监听] 翻译请求失败：{Msg}", ex.Message);
            translationNotice = $"【QQ邮箱新邮件 · 翻译失败】\n主题：{mail.Subject}\n原因：{ex.Message}";
        }

        EnqueueAndTriggerFlush(targetQq, translationNotice);
    }

    public async Task<string> TranslateAndConvertTimeAsync(MailMessageData mail, CancellationToken ct)
    {
        string userContent =
            $"{Configuration.TranslatePrompt}\n\n" +
            $"--- 邮件信息 ---\n" +
            $"发件人：{mail.From}\n" +
            $"主题：{mail.Subject}\n" +
            $"邮件头 Date：{mail.Date}\n" +
            $"正文：\n{mail.Body}";

        if (Configuration.UseCharacterModel && ChatBot.LanguageModel != null)
        {
            var history = new ChatHistory();
            history.AddSystemMessage("你是一个精准的邮件翻译与时区换算助手。所有时间必须换算为北京时间（UTC+8，24小时制）。");
            history.AddUserMessage(userContent);

            var result = await ChatBot.LanguageModel.ChatStreamingAsync(
                new ChatHistoryAgentThread(history),
                cancellationToken: ct);

            if (result.Exception != null)
                throw result.Exception;

            string reply = (result.AIMessage ?? "").Trim();
            if (!string.IsNullOrEmpty(reply))
                return reply;

            throw new InvalidOperationException("角色语言模型未返回内容");
        }

        string endpoint = (Configuration.LlmEndpoint ?? "").Trim().TrimEnd('/');
        string apiKey = (Configuration.LlmApiKey ?? "").Trim();
        string model = (Configuration.LlmModel ?? "").Trim();

        if (string.IsNullOrEmpty(endpoint) || string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(model))
            throw new InvalidOperationException("角色语言模型不可用，且未配置备用接口地址、API Key 或模型名称");

        string url = endpoint.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? endpoint
            : endpoint + "/chat/completions";

        var payload = new
        {
            model,
            temperature = 0.2,
            messages = new object[]
            {
                new { role = "system", content = "你是一个精准的邮件翻译与时区换算助手。所有时间必须换算为北京时间（UTC+8，24小时制）。" },
                new { role = "user", content = userContent }
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var resp = await http.SendAsync(req, ct);
        string respText = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"模型接口返回 {(int)resp.StatusCode}：{Truncate(respText, 180)}");

        using var doc = JsonDocument.Parse(respText);
        if (doc.RootElement.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0)
        {
            var msg = choices[0].GetProperty("message");
            if (msg.TryGetProperty("content", out var content))
                return (content.GetString() ?? "").Trim();
        }
        throw new InvalidOperationException("模型返回格式异常，未包含 choices[0].message.content");
    }

    static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    void EnqueueAndTriggerFlush(long targetQq, string text)
    {
        lock (gate)
        {
            if (state.Pending.Count >= 50) state.Pending.RemoveAt(0);
            state.Pending.Add(new PendingQqMailMessage(++state.Sequence, targetQq, text));
            SaveState();
        }
        _ = FlushPendingAsync();
    }

    async Task RunFlushLoopAsync()
    {
        while (!lifetime.IsCancellationRequested && !stopped)
        {
            await FlushPendingAsync();
            await DelaySafeAsync(TimeSpan.FromSeconds(5), lifetime.Token);
        }
    }

    readonly SemaphoreSlim flushGate = new(1, 1);

    async Task FlushPendingAsync()
    {
        if (!await flushGate.WaitAsync(0)) return;
        try
        {
            while (!lifetime.IsCancellationRequested && !stopped)
            {
                PendingQqMailMessage? next;
                lock (gate) next = state.Pending.FirstOrDefault();
                if (next == null) break;

                var chat = ChatActivity.Container.Instances.OfType<QChatService>().FirstOrDefault();
                if (chat?.Client == null || !chat.IsConnected) break;

                var response = await chat.Client.CallActionRawAsync(
                    "send_private_msg",
                    new { user_id = next.TargetQq, message = next.Text },
                    timeoutSeconds: 15);

                if (!response.TryGetProperty("retcode", out var rc) || rc.GetInt32() != 0)
                    throw new InvalidOperationException("OneBot 发送未确认");

                lock (gate)
                {
                    state.Pending.RemoveAll(p => p.Id == next.Id);
                    SaveState();
                }
                logger.LogInformation("[QQ邮箱监听] 已私信推送至 {Qq}，消息序号 {Id}", next.TargetQq, next.Id);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning("[QQ邮箱监听] QQ 私信推送暂未送达，将自动重试：{Type}", ex.GetType().Name);
        }
        finally
        {
            flushGate.Release();
        }
    }

    public async Task<string> TestImapAsync()
    {
        if (string.IsNullOrWhiteSpace(Configuration.EmailAddress) || string.IsNullOrWhiteSpace(Configuration.ImapAuthCode))
            return "请先填写 QQ 邮箱账号和 16 位授权码并保存配置。";

        await using var imap = new ImapIdleClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await imap.ConnectAndLoginAsync(
            Configuration.ImapHost.Trim(),
            Math.Clamp(Configuration.ImapPort, 1, 65535),
            Configuration.EmailAddress.Trim(),
            Configuration.ImapAuthCode.Trim(),
            cts.Token);
        var (uidNext, exists) = await imap.SelectInboxAsync(cts.Token);
        return $"IMAP 连接与登录成功！收件箱共 {exists} 封邮件，下一个 UID 为 {uidNext}。";
    }

    public async Task<string> TestQqAsync()
    {
        if (Configuration.TargetQq <= 0) return "目标 QQ 号无效。";
        var chat = ChatActivity.Container.Instances.OfType<QChatService>().FirstOrDefault();
        if (chat?.Client == null || !chat.IsConnected) return "当前 QQ 套件未连接，请先确认 QQ Bot 在线。";

        var response = await chat.Client.CallActionRawAsync(
            "send_private_msg",
            new { user_id = Configuration.TargetQq, message = $"[QQ邮箱监听 · 测试] {ChinaNow():yyyy-MM-dd HH:mm:ss} 私信通道正常。" },
            timeoutSeconds: 15);

        if (!response.TryGetProperty("retcode", out var rc) || rc.GetInt32() != 0)
            return "QQ 发送失败：OneBot 未返回成功确认。";
        return $"已向 QQ {Configuration.TargetQq} 发送测试私信。";
    }

    public async Task<string> TestTranslateAsync()
    {
        var sample = new MailMessageData(
            0,
            "alerts@example.com",
            "Codex Reset Alert",
            "Sat, 12 Dec 2026 02:30:00 +0000",
            "Your Codex quota will reset at 2026-12-12 08:00 UTC.");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        return await TranslateAndConvertTimeAsync(sample, cts.Token);
    }

    static async Task DelaySafeAsync(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); }
        catch (OperationCanceledException) { }
    }

    protected override async Task OnDestroy()
    {
        stopped = true;
        lifetime.Cancel();
        if (idleWorker != null) try { await idleWorker; } catch { }
        if (flushWorker != null) try { await flushWorker; } catch { }
        lock (gate) SaveState();
        lifetime.Dispose();
        flushGate.Dispose();
        http.Dispose();
    }
}
