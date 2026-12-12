using System;
using System.Threading;
using System.Threading.Tasks;
using Alife.Framework;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace Local.QQMailWatcher;

public sealed class MailWatcherUI : ModuleUIBase<QQMailWatcher, MailWatcherConfig>, IAsyncDisposable
{
    int s;
    bool revealSecrets;
    bool busy;
    string feedback = "";
    readonly CancellationTokenSource lifetime = new();

    protected override void OnInitialized()
    {
        _ = RefreshLoop();
    }

    async Task RefreshLoop()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            while (await timer.WaitForNextTickAsync(lifetime.Token))
                await InvokeAsync(StateHasChanged);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    public ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        lifetime.Dispose();
        return ValueTask.CompletedTask;
    }

    const string Css = """
    .mw{--line:#dfe5ee;--muted:#718096;--text:#253247;--card:#fff;color:var(--text);font:14px/1.65 'Microsoft YaHei',sans-serif;max-width:960px;margin:auto;padding:8px 2px 20px}
    .mw *{box-sizing:border-box}.mw h2,.mw h3,.mw p{margin:0}
    .mw .hero{border:1px solid #dae6f7;border-radius:16px;padding:20px 22px;background:linear-gradient(125deg,#f0f6ff,#f7f9ff 65%,#f0faf7);margin-bottom:16px}
    .mw h2{font-size:20px}.mw .muted{font-size:12px;color:var(--muted);margin-top:4px}
    .mw .status{display:flex;align-items:center;gap:10px;flex-wrap:wrap;padding:12px 16px;background:#f7faff;border:1px solid var(--line);border-radius:11px;margin-bottom:16px;font-size:13px}
    .mw .grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,370px),1fr));gap:16px}
    .mw .card{background:var(--card);border:1px solid var(--line);border-radius:13px;padding:18px;min-width:0}
    .mw .wide{grid-column:1/-1}.mw h3{font-size:15px;margin-bottom:8px}
    .mw .field{display:flex;flex-direction:column;gap:5px;margin-top:12px}
    .mw .label{font-size:13px;font-weight:550}
    .mw input[type=text],.mw input[type=password],.mw input[type=number],.mw textarea{border:1px solid var(--line);border-radius:8px;background:var(--card);color:var(--text);padding:7px 10px;width:100%;font:inherit;font-size:13px}
    .mw input[type=text],.mw input[type=password],.mw input[type=number]{height:36px}
    .mw textarea{min-height:76px;resize:vertical}
    .mw .toggle{display:flex;align-items:center;gap:8px;font-size:13px;margin-top:10px}
    .mw input[type=checkbox]{width:17px;height:17px;accent-color:#4b82cb}
    .mw .btns{display:flex;flex-wrap:wrap;gap:10px;margin-top:14px}
    .mw button{border:1px solid var(--line);border-radius:8px;padding:7px 13px;background:var(--card);color:#386daa;font:inherit;font-size:12px;cursor:pointer}
    .mw button:hover{border-color:#83a8d8;background:#f1f6fe}.mw button:disabled{opacity:.5;cursor:wait}
    .mw .fb{margin-top:12px;padding:10px 12px;border-radius:8px;background:#f5f7fb;font-size:12px;white-space:pre-wrap;overflow-wrap:anywhere}
    @media(prefers-color-scheme:dark){.mw{--line:#344258;--muted:#9aaabe;--text:#dce6f3;--card:#202a3a}.mw .hero{background:linear-gradient(125deg,#24344e,#25322f);border-color:#3c506c}.mw .status,.mw .fb{background:#243247}.mw button:hover{background:#2c405b}}
    """;

    protected override void BuildRenderTree(RenderTreeBuilder b)
    {
        s = 0;
        var c = Configuration;
        Open(b, "style"); b.AddContent(s++, Css); b.CloseElement();
        Open(b, "div", "mw");

        Open(b, "div", "hero");
        Text(b, "h2", "QQ 邮箱实时监听提醒（IMAP IDLE）");
        Text(b, "p", "独立监听指定发件人，新邮件到达即刻由服务器推送触发：先发原文到 QQ 私信，再独立调用模型翻译并换算北京时间。", "muted");
        b.CloseElement();

        Open(b, "div", "status");
        Text(b, "b", c.Enabled ? "● 监听已启用" : "○ 监听已暂停");
        Text(b, "span", Module?.Status ?? "模块尚未激活（启用角色后自动运行）", "muted");
        Text(b, "span", $"待发队列：{Module?.PendingCount ?? 0} · 最近命中：{Module?.LastMatchedSubject ?? "暂无"} ({Module?.LastMatchedTime ?? "暂无"})", "muted");
        b.CloseElement();

        Open(b, "div", "grid");

        // Card 1: QQ & Filter
        Open(b, "section", "card");
        Text(b, "h3", "1. 推送与发件人过滤");
        Toggle(b, "启用实时监听", c.Enabled, v => c.Enabled = v);
        Number(b, "目标 QQ 好友号", c.TargetQq, v => c.TargetQq = v, 10000, long.MaxValue);
        Field(b, "发件人过滤（逗号分隔，留空监听全部）", c.SenderFilter, v => c.SenderFilter = v);
        b.CloseElement();

        // Card 2: IMAP
        Open(b, "section", "card");
        Text(b, "h3", "2. QQ 邮箱 IMAP 凭据");
        Field(b, "QQ 邮箱账号", c.EmailAddress, v => c.EmailAddress = v);
        Field(b, "16 位 IMAP 授权码", c.ImapAuthCode, v => c.ImapAuthCode = v, secret: true);
        Field(b, "IMAP 服务器", c.ImapHost, v => c.ImapHost = v);
        Number(b, "IMAP SSL 端口", c.ImapPort, v => c.ImapPort = (int)v, 1, 65535);
        Toggle(b, "显示密钥明文", revealSecrets, v => revealSecrets = v);
        b.CloseElement();

        // Card 3: Translation LLM
        Open(b, "section", "card wide");
        Text(b, "h3", "3. 翻译与北京时间换算（默认直接走灵枢模型）");
        Toggle(b, "优先使用角色当前语言模型（灵枢，无需另填 Key）", c.UseCharacterModel, v => c.UseCharacterModel = v);
        TextArea(b, "翻译与北京时间换算提示词", c.TranslatePrompt, v => c.TranslatePrompt = v);
        if (!c.UseCharacterModel)
        {
            Field(b, "备用 OpenAI 兼容接口地址（例如 https://api.openai.com/v1）", c.LlmEndpoint, v => c.LlmEndpoint = v);
            Field(b, "备用 API Key", c.LlmApiKey, v => c.LlmApiKey = v, secret: true);
            Field(b, "备用模型名称", c.LlmModel, v => c.LlmModel = v);
        }

        Open(b, "div", "btns");
        Button(b, "重连 IMAP 监听", () => { Module?.RestartWatcher(); feedback = "已触发重新连接，请稍候查看上方状态。"; });
        Button(b, "测试 IMAP 登录", () => RunAsync(() => Module!.TestImapAsync()));
        Button(b, "测试 QQ 私信发送", () => RunAsync(() => Module!.TestQqAsync()));
        Button(b, "测试翻译与北京时间", () => RunAsync(() => Module!.TestTranslateAsync()));
        b.CloseElement();

        if (!string.IsNullOrEmpty(feedback))
            Text(b, "div", feedback, "fb");

        b.CloseElement(); // wide card
        b.CloseElement(); // grid
        b.CloseElement(); // mw
    }

    async Task RunAsync(Func<Task<string>> action)
    {
        if (Module == null) { feedback = "模块尚未激活，请先启用并保存角色配置。"; return; }
        busy = true;
        feedback = "正在执行，请稍候…";
        StateHasChanged();
        try { feedback = await action(); }
        catch (Exception ex) { feedback = "执行失败：" + ex.Message; }
        finally { busy = false; StateHasChanged(); }
    }

    void Open(RenderTreeBuilder b, string name, string? cls = null)
    {
        b.OpenElement(s++, name);
        if (cls != null) b.AddAttribute(s++, "class", cls);
    }

    void Text(RenderTreeBuilder b, string name, string text, string? cls = null)
    {
        Open(b, name, cls);
        b.AddContent(s++, text);
        b.CloseElement();
    }

    void Field(RenderTreeBuilder b, string title, string value, Action<string> setter, bool secret = false)
    {
        Open(b, "label", "field");
        Text(b, "span", title, "label");
        Open(b, "input");
        b.AddAttribute(s++, "type", secret && !revealSecrets ? "password" : "text");
        b.AddAttribute(s++, "value", value);
        b.AddAttribute(s++, "spellcheck", "false");
        b.AddAttribute(s++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e => setter((e.Value?.ToString() ?? "").Trim())));
        b.CloseElement();
        b.CloseElement();
    }

    void TextArea(RenderTreeBuilder b, string title, string value, Action<string> setter)
    {
        Open(b, "label", "field");
        Text(b, "span", title, "label");
        Open(b, "textarea");
        b.AddAttribute(s++, "value", value);
        b.AddAttribute(s++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e => setter(e.Value?.ToString() ?? "")));
        b.CloseElement();
        b.CloseElement();
    }

    void Number(RenderTreeBuilder b, string title, long value, Action<long> setter, long min, long max)
    {
        Open(b, "label", "field");
        Text(b, "span", title, "label");
        Open(b, "input");
        b.AddAttribute(s++, "type", "number");
        b.AddAttribute(s++, "min", min);
        b.AddAttribute(s++, "max", max);
        b.AddAttribute(s++, "value", value);
        b.AddAttribute(s++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e =>
        {
            if (long.TryParse(e.Value?.ToString(), out long n))
                setter(Math.Clamp(n, min, max));
        }));
        b.CloseElement();
        b.CloseElement();
    }

    void Toggle(RenderTreeBuilder b, string title, bool value, Action<bool> setter)
    {
        Open(b, "label", "toggle");
        Open(b, "input");
        b.AddAttribute(s++, "type", "checkbox");
        b.AddAttribute(s++, "checked", value);
        b.AddAttribute(s++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e => setter(e.Value is true)));
        b.CloseElement();
        b.AddContent(s++, title);
        b.CloseElement();
    }

    void Button(RenderTreeBuilder b, string title, Action action)
    {
        Open(b, "button");
        b.AddAttribute(s++, "type", "button");
        b.AddAttribute(s++, "disabled", busy);
        b.AddAttribute(s++, "onclick", EventCallback.Factory.Create(this, action));
        b.AddContent(s++, title);
        b.CloseElement();
    }
}
