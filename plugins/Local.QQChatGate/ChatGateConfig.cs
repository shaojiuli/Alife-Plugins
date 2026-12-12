using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace Local.QQChatGate;

public sealed class ChatGateConfig
{
    [DisplayName("启用群聊静默门控")]
    [Description("开启后，下方群号列表中的群仅保留直连工具与留档路由，不进入预处理过滤器、上下文缓存与 AI 聊天。")]
    public bool Enabled { get; set; } = true;

    [DisplayName("屏蔽聊天的群号")]
    [Description("逗号分隔的群号；这些群不触发 AI 聊天、@唤醒、戳一戳与消息预处理过滤，但保留 X 下载、/jm、群媒体留档等扩展路由。")]
    public string BlockedChatGroups { get; set; } = "";

    public static HashSet<long> ParseIds(string? raw)
    {
        var set = new HashSet<long>();
        if (string.IsNullOrWhiteSpace(raw)) return set;
        foreach (string part in raw.Split(new[] { ',', '，', ';', '；', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (long.TryParse(part.Trim(), out long id) && id > 0)
                set.Add(id);
        }
        return set;
    }
}
