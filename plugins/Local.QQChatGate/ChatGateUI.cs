using System;
using Alife.Framework;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace Local.QQChatGate;

public sealed class ChatGateUI : ModuleUIBase<ChatGate, ChatGateConfig>
{
    int seq;

    protected override void BuildRenderTree(RenderTreeBuilder b)
    {
        seq = 0;
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "style", "padding:20px;max-width:820px;line-height:1.8");

        Text(b, "h3", "QQ 群聊静默门控");
        Text(b, "p", "仅屏蔽下方群号的 AI 聊天、@唤醒、戳一戳、上下文缓存与消息预处理过滤器（情绪补充 / 媒体节流），不影响各自插件内配置的群媒体留档、X/推特下载与 /jm 命令。");

        Toggle(b, "启用群聊静默门控", Configuration.Enabled, v => Configuration.Enabled = v);

        TextInput(b, "屏蔽聊天的群号（英文逗号分隔）", Configuration.BlockedChatGroups, v => Configuration.BlockedChatGroups = v);

        int count = ChatGateConfig.ParseIds(Configuration.BlockedChatGroups).Count;
        Text(b, "p", $"当前配置群数：{count}");

        if (Module != null)
        {
            long lastGroup = Module.LastBlockedGroup;
            string lastInfo = lastGroup > 0 ? $"{lastGroup}（{Module.LastBlockedTimeText}）" : "暂无";
            Text(b, "p", $"本次运行已拦截进入聊天/预处理次数：{Module.BlockedCount}；最近拦截：{lastInfo}");
        }
        else
        {
            Text(b, "p", "模块尚未激活，激活角色后显示实时拦截统计。");
        }

        Text(b, "p", "修改后请点击框架右上角「保存配置」生效。");
        b.CloseElement();
    }

    void Text(RenderTreeBuilder b, string tag, string value)
    {
        b.OpenElement(seq++, tag);
        b.AddContent(seq++, value);
        b.CloseElement();
    }

    void Toggle(RenderTreeBuilder b, string name, bool value, Action<bool> set)
    {
        b.OpenElement(seq++, "label");
        b.AddAttribute(seq++, "style", "display:block;margin:8px 0");
        b.OpenElement(seq++, "input");
        b.AddAttribute(seq++, "type", "checkbox");
        b.AddAttribute(seq++, "checked", value);
        b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e => set(e.Value is true)));
        b.CloseElement();
        b.AddContent(seq++, " " + name);
        b.CloseElement();
    }

    void TextInput(RenderTreeBuilder b, string name, string value, Action<string> set)
    {
        b.OpenElement(seq++, "label");
        b.AddAttribute(seq++, "style", "display:block;margin:10px 0");
        b.AddContent(seq++, name + "：");
        b.OpenElement(seq++, "input");
        b.AddAttribute(seq++, "type", "text");
        b.AddAttribute(seq++, "value", value ?? "");
        b.AddAttribute(seq++, "placeholder", "例如：735929305");
        b.AddAttribute(seq++, "style", "width:100%;max-width:460px;padding:4px 8px;margin-top:4px;display:block");
        b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e => set(e.Value?.ToString() ?? "")));
        b.CloseElement();
        b.CloseElement();
    }
}
