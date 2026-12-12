using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Alife.Framework;
using Microsoft.Extensions.Logging;
using QQSuite.Core;

namespace Local.QQChatGate;

[Module("QQ 群聊静默门控", "屏蔽指定群的 AI 聊天、唤醒与消息预处理过滤器，同时保留直连工具路由与群媒体留档。", editorUI: typeof(ChatGateUI), defaultCategory: "QQ 独立扩展")]
public sealed class ChatGate(ILogger<ChatGate> logger) : ChatBehaviour, IConfigurable<ChatGateConfig>
{
    public ChatGateConfig Configuration { get; set; } = new();

    readonly object gate = new();
    IDisposable? lease;
    string cachedRaw = "";
    HashSet<long> cachedIds = new();
    long blockedCount;
    long lastBlockedGroup;
    DateTimeOffset? lastBlockedAt;
    bool destroyed;

    public long BlockedCount => Interlocked.Read(ref blockedCount);
    public long LastBlockedGroup => Interlocked.Read(ref lastBlockedGroup);
    public string LastBlockedTimeText
    {
        get
        {
            lock (gate)
            {
                return lastBlockedAt.HasValue
                    ? lastBlockedAt.Value.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss")
                    : "暂无";
            }
        }
    }

    public int ActiveGroupCount => GetIds().Count;

    HashSet<long> GetIds()
    {
        string raw = Configuration.BlockedChatGroups ?? "";
        lock (gate)
        {
            if (!string.Equals(cachedRaw, raw, StringComparison.Ordinal))
            {
                cachedRaw = raw;
                cachedIds = ChatGateConfig.ParseIds(raw);
            }
            return cachedIds;
        }
    }

    bool ShouldBlock(long groupId)
    {
        if (destroyed || !Configuration.Enabled || groupId <= 0) return false;
        if (!GetIds().Contains(groupId)) return false;

        Interlocked.Increment(ref blockedCount);
        Interlocked.Exchange(ref lastBlockedGroup, groupId);
        lock (gate)
        {
            lastBlockedAt = DateTimeOffset.UtcNow;
        }
        return true;
    }

    protected override Task OnAwake()
    {
        lease = QqIngressPipeline.ForActivity(ChatActivity)
            .RegisterChatGate("Local.QQChatGate", ShouldBlock);
        logger.LogInformation("[QQ 群聊静默门控] 已启动，当前屏蔽聊天群数：{Count}", ActiveGroupCount);
        return Task.CompletedTask;
    }

    protected override Task OnDestroy()
    {
        destroyed = true;
        lease?.Dispose();
        lease = null;
        return Task.CompletedTask;
    }
}
