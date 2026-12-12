using System;
using Alife.Foundation;
using Alife.Framework;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.Collections.Generic;
using Microsoft.JSInterop;

namespace Local.GroupAISurvival;

public sealed class SurvivalGuideUI : ModuleUIBase<SurvivalGuide,SurvivalConfig>,IAsyncDisposable
{
    [Inject] public IJSRuntime Js {get;set;}=null!;
    [Inject] public PluginSystem Plugins {get;set;}=null!;
    readonly string rootId="guide-log-root-"+Guid.NewGuid().ToString("N");
    readonly string streamId="guide-log-stream-"+Guid.NewGuid().ToString("N");
    bool scriptReady;
    string lastFilter="";
    [Parameter] public bool RuntimeOnly {get;set;}
    int seq;
    string? error;
    string qqRootFeedback="";
    bool live=true;
    bool? userFolded;
    bool Folded=>userFolded ?? !RuntimeOnly;
    string logFilter="";
    readonly CancellationTokenSource lifetime=new();
    protected override void OnInitialized(){_ = RefreshLoop();}
    async Task RefreshLoop()
    {
        try
        {
            using var timer=new PeriodicTimer(TimeSpan.FromSeconds(1));
            while(await timer.WaitForNextTickAsync(lifetime.Token))
                if(live)await InvokeAsync(StateHasChanged);
        }
        catch(OperationCanceledException) { }
        catch(ObjectDisposedException) { }
    }
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if(Module==null)return;
        if(!scriptReady)
        {
            string id=Plugins.PluginContext.GetTypeAttachedPlugin(typeof(SurvivalGuideUI)) ?? "Local.GroupAISurvival";
            string path=Path.Combine(Plugins.PluginContext.GetPluginDirectoryPath(id),"Resources","guide-log.js");
            await Js.InvokeVoidAsync("eval",await File.ReadAllTextAsync(path));scriptReady=true;
        }
        if(!RuntimeOnly && Folded)return;
        await Js.InvokeVoidAsync("__alifeGuideLog.setup",rootId,streamId);
        if(lastFilter!=logFilter) {lastFilter=logFilter;await Js.InvokeVoidAsync("__alifeGuideLog.latest",streamId);}
    }
    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        lifetime.Cancel();lifetime.Dispose();
        if(scriptReady)try {await Js.InvokeVoidAsync("__alifeGuideLog.dispose",streamId);}
            catch(JSDisconnectedException) { } catch(ObjectDisposedException) { }
    }
    const string Css="""
    .sg-panel{--sg-line:var(--alife-border,#e3e8f0);--sg-text:var(--alife-text-primary,#233047);--sg-muted:var(--alife-text-secondary,#66758a);--sg-card:var(--alife-bg-container,#fff);color:var(--sg-text);font-family:'Segoe UI','Microsoft YaHei',sans-serif;display:flex;flex-direction:column;gap:16px;max-width:1040px;margin:auto;line-height:1.65}
    .sg-panel *{box-sizing:border-box}.sg-panel h3,.sg-panel h4,.sg-panel p{margin:0}
    .sg-toggle{display:flex;align-items:center;gap:8px;font-weight:600;white-space:nowrap;cursor:pointer}.sg-toggle input{accent-color:#2375cf;width:18px;height:18px;cursor:pointer}
    .sg-card{border:1px solid var(--sg-line);background:var(--sg-card);border-radius:14px;padding:18px;min-width:0}
    .sg-card h4{font-size:15px;font-weight:650}.sg-sub{font-size:12px;color:var(--sg-muted);margin-top:5px!important}
    .sg-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,245px),1fr));gap:14px}
    .sg-state{border-top:3px solid var(--sg-color)}.sg-state-head{display:flex;align-items:center;gap:8px;margin-bottom:8px}.sg-dot{width:9px;height:9px;background:var(--sg-color);border-radius:50%;flex:none}
    .sg-field{display:flex;flex-direction:column;gap:6px;margin-top:14px;min-width:0}.sg-label{font-size:13px;font-weight:550}.sg-hint{font-size:12px;color:var(--sg-muted);font-weight:400}
    .sg-panel input[type=text],.sg-panel input[type=number]{border:1px solid var(--sg-line);background:var(--sg-card);color:var(--sg-text);border-radius:8px;height:37px;padding:7px 10px;font:inherit;font-size:14px;min-width:0;width:100%;outline:none}
    .sg-panel input:focus{border-color:#3986db;box-shadow:0 0 0 3px rgba(57,134,219,.12)}
    .sg-range{display:flex;align-items:center;gap:8px}.sg-range input[type=number]{flex:1;width:0}.sg-unit{font-size:12px;color:var(--sg-muted);white-space:nowrap}
    .sg-number{display:flex;align-items:center;gap:8px}.sg-number input[type=number]{width:96px}.sg-tag{display:inline-block;border:1px solid var(--sg-line);border-radius:5px;padding:1px 7px;font-size:11px;color:var(--sg-muted);margin-top:12px}
    .sg-note{font-size:12px;color:var(--sg-muted);padding:12px 15px;background:rgba(78,132,205,.07);border-radius:10px;line-height:1.8}
    .sg-note strong{color:var(--sg-text)}.sg-details summary{cursor:pointer;font-size:13px;font-weight:600}.sg-details ul{padding-left:19px;margin:10px 0 0;color:var(--sg-muted);font-size:12px;line-height:1.9}.sg-error{font-size:12px;color:#b42318;background:#fff1f0;border:1px solid #ffccc7;border-radius:8px;padding:9px 12px}
    .sg-runtime{padding:12px 14px;border-radius:10px}.sg-runtime-head{display:flex;justify-content:space-between;align-items:center;gap:8px;flex-wrap:wrap}.sg-runtime-head h4{font-size:14px}.sg-runtime-head label{font-size:12px}
    .sg-status{display:flex;gap:6px;flex-wrap:wrap;margin-top:6px}.sg-status span{font-size:11px;padding:1px 7px;border-radius:5px;background:rgba(57,134,219,.09)}
    .sg-compact{display:flex;flex-direction:column;gap:5px;margin-top:6px;min-width:0}.sg-compact .sg-status{margin-top:0}.sg-compact .sg-phase{font-weight:600;background:rgba(57,134,219,.12);color:#2375cf}.sg-compact .sg-phase.active{background:rgba(38,156,135,.12);color:#198270}.sg-compact .sg-phase.slow{background:rgba(179,125,49,.13);color:#996718}.sg-compact-recent{font-size:12px;color:var(--sg-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;margin:0;min-width:0}.sg-compact-recent b{color:var(--sg-text);font-weight:500}
    .sg-runtime-group{display:grid;grid-template-columns:repeat(auto-fit,minmax(min(100%,220px),1fr));gap:2px 12px;padding:7px 0;border-top:1px solid var(--sg-line);margin-top:7px}.sg-runtime-group b{font-size:13px;grid-column:1/-1}.sg-runtime-group p{font-size:12px;color:var(--sg-muted);margin:0;overflow-wrap:anywhere}.sg-runtime-group strong{color:#2375cf}.sg-runtime-group .sg-other{grid-column:1/-1}
    .sg-log{white-space:pre-wrap;overflow-wrap:anywhere;font-family:Consolas,'Microsoft YaHei',monospace;font-size:11px;line-height:1.8;height:660px;max-height:660px;overflow:auto;background:rgba(70,95,130,.06);border:1px solid var(--sg-line);padding:10px;border-radius:8px;margin:6px 0 0}.sg-tools{display:flex;align-items:center;gap:8px;flex-wrap:wrap;margin-top:5px;margin-bottom:6px}.sg-btn{border:1px solid var(--sg-line);color:var(--sg-text);background:var(--sg-card);border-radius:7px;padding:3px 9px;cursor:pointer;font:inherit;font-size:12px}.sg-btn:hover{border-color:#3986db}.sg-path{font-size:11px;color:var(--sg-muted);overflow-wrap:anywhere;margin-top:5px!important}
    .sg-monitor-panel{flex:1;height:100%;min-height:0;max-width:none;margin:0;gap:0;overflow:hidden}.sg-runtime.sg-monitor{display:flex;flex-direction:column;flex:1;height:100%;min-height:0;padding:0;margin:0;border:0;border-radius:0;overflow:hidden}
    .sg-fixed-head{flex:none;padding:8px 12px;border-bottom:1px solid var(--sg-line)}.sg-monitor .sg-fixed-head{max-height:50%;overflow:auto}.sg-head-actions{display:flex;align-items:center;gap:10px;flex-wrap:wrap}
    .sg-log-area{display:flex;flex-direction:column;min-height:0;overflow:hidden}.sg-monitor .sg-log-area{flex:1}.sg-log-toolbar{display:flex;align-items:center;gap:10px;flex:none;padding:7px 10px;border-bottom:1px solid var(--sg-line)}.sg-log-toolbar b{font-size:12px;white-space:nowrap}.sg-log-toolbar input[type=text]{flex:1;width:0;height:30px;font-size:12px}
    .sg-monitor .sg-log{flex:1;min-height:0;height:auto;max-height:none;overflow:auto;border:0;border-radius:0;margin:0;scrollbar-gutter:stable}.sg-log-footer{flex:none;font-size:11px;color:var(--sg-muted);padding:4px 10px;border-top:1px solid var(--sg-line);line-height:1.4}
    .sg-log-area{position:relative}.sg-log-jump{position:absolute;right:18px;bottom:34px;z-index:2;border:1px solid var(--sg-line);border-radius:22px;padding:8px 16px;background:var(--sg-card);color:#1677ff;box-shadow:0 5px 18px rgba(0,0,0,.12);font-size:12px;cursor:pointer}.sg-log-area[data-at-bottom=true] .sg-log-jump{display:none}.sg-log-line{white-space:pre-wrap;overflow-wrap:anywhere}.sg-log-content{min-height:100%}
    .sg-sec{display:flex;align-items:baseline;justify-content:space-between;gap:10px;flex-wrap:wrap;padding:6px 2px 2px;margin-top:6px;border-bottom:1px solid var(--sg-line)}
    .sg-sec h3{font-size:15px;font-weight:700;color:var(--sg-text)}.sg-sec span{font-size:12px;color:var(--sg-muted)}
    .sg-indent{margin:10px 0 0 14px;padding:10px 0 2px 14px;border-left:2px solid var(--sg-line);display:flex;flex-direction:column;gap:8px}
    .sg-indent.disabled{opacity:.52;pointer-events:none}
    """;
    void Open(RenderTreeBuilder b,string tag,string? cls=null)
    {b.OpenElement(seq++,tag);if(cls!=null)b.AddAttribute(seq++,"class",cls);}
    void Text(RenderTreeBuilder b,string tag,string text,string? cls=null)
    {Open(b,tag,cls);b.AddContent(seq++,text);b.CloseElement();}
    void Hint(RenderTreeBuilder b,string text)=>Text(b,"p",text,"sg-sub");
    void Input(RenderTreeBuilder b,string label,int value,Action<int> setter,int maximum=3600,int minimum=1)
    {
        Open(b,"input");b.AddAttribute(seq++,"type","number");b.AddAttribute(seq++,"aria-label",label);
        b.AddAttribute(seq++,"min",minimum);b.AddAttribute(seq++,"max",maximum);b.AddAttribute(seq++,"step",1);
        b.AddAttribute(seq++,"value",value);
        b.AddAttribute(seq++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>{
            if(int.TryParse(e.Value?.ToString(),out var n) && n>=minimum && n<=maximum){setter(n);error=null;}
            else error=$"{label}请输入 {minimum}–{maximum} 的整数。";
        }));b.CloseElement();
    }
    void Range(RenderTreeBuilder b,string title,int min,int max,Action<int> setMin,Action<int> setMax,string hint)
    {
        Open(b,"div","sg-field");Text(b,"span",title,"sg-label");Open(b,"div","sg-range");
        Input(b,title+"下限",min,n=>{setMin(n);if(n>max)setMax(n);});Text(b,"span","至","sg-unit");
        Input(b,title+"上限",max,n=>{setMax(n);if(n<min)setMin(n);});Text(b,"span","秒","sg-unit");
        b.CloseElement();Text(b,"span",hint,"sg-hint");b.CloseElement();
    }
    void Number(RenderTreeBuilder b,string title,int value,Action<int> setter,string unit,string hint,int maximum=3600,int minimum=1)
    {
        Open(b,"div","sg-field");Text(b,"span",title,"sg-label");Open(b,"div","sg-number");
        Input(b,title,value,setter,maximum,minimum);Text(b,"span",unit,"sg-unit");b.CloseElement();
        Text(b,"span",hint,"sg-hint");b.CloseElement();
    }
    void IDs(RenderTreeBuilder b,string title,string value,Action<string> setter,string hint)
    {
        Open(b,"label","sg-field");Text(b,"span",title,"sg-label");Open(b,"input");
        b.AddAttribute(seq++,"type","text");b.AddAttribute(seq++,"value",value);b.AddAttribute(seq++,"spellcheck","false");
        b.AddAttribute(seq++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>setter(e.Value?.ToString()??"")));
        b.CloseElement();Text(b,"span",hint,"sg-hint");b.CloseElement();
    }
    void StateHead(RenderTreeBuilder b,string title,string color,string description)
    {
        Open(b,"section","sg-card sg-state");b.AddAttribute(seq++,"style","--sg-color:"+color);
        Open(b,"div","sg-state-head");Open(b,"span","sg-dot");b.CloseElement();Text(b,"h4",title);b.CloseElement();Hint(b,description);
    }
    void Runtime(RenderTreeBuilder b)
    {
        Open(b,"section",RuntimeOnly?"sg-card sg-runtime sg-monitor":"sg-card sg-runtime");
        Open(b,"div","sg-fixed-head");
        Open(b,"div","sg-runtime-head");Text(b,"h4","运行状态");
        Open(b,"div","sg-head-actions");
        if(!RuntimeOnly)
        {
            Open(b,"label","sg-toggle");Open(b,"input");b.AddAttribute(seq++,"type","checkbox");b.AddAttribute(seq++,"checked",Configuration.Enabled);
            b.AddAttribute(seq++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>Configuration.Enabled=e.Value is true));b.CloseElement();b.AddContent(seq++,"启用接管");b.CloseElement();
        }
        Open(b,"label","sg-toggle");Open(b,"input");b.AddAttribute(seq++,"type","checkbox");b.AddAttribute(seq++,"checked",live);
        b.AddAttribute(seq++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>live=e.Value is true));b.CloseElement();b.AddContent(seq++,"每秒刷新");b.CloseElement();
        Open(b,"button","sg-btn");b.AddAttribute(seq++,"type","button");b.AddAttribute(seq++,"aria-expanded",!Folded);
        b.AddAttribute(seq++,"onclick",EventCallback.Factory.Create(this,()=>userFolded=!Folded));b.AddContent(seq++,Folded?(RuntimeOnly?"展开状态 ▾":"展开状态与日志 ▾"):(RuntimeOnly?"收起状态 ▴":"收起状态与日志 ▴"));b.CloseElement();
        b.CloseElement();b.CloseElement();
        if(Module==null)
        {Hint(b,"角色尚未激活或面板尚未绑定运行实例。激活角色后可查看实时状态，已有文件日志仍保留。");b.CloseElement();b.CloseElement();return;}
        var s=Module.Inspect();
        if(Folded)
        {
            Open(b,"div","sg-compact");
            Open(b,"div","sg-status");
            foreach(var g in s.Groups)
            {
                string phase=!s.Enabled?"接管暂停":g.State;
                string cls="sg-phase"+(phase=="活跃"?" active":phase=="二级观望"?" slow":"");
                Text(b,"span",(s.Groups.Length>1?g.Id+" · ":"")+phase,cls);
            }
            if(s.Groups.Length==0)Text(b,"span","未配置接管群");
            Text(b,"span",s.Connected?"QQ 已连接":"QQ 未连接");
            Text(b,"span",s.Busy?"请求处理中 / 排队":"模型空闲");
            b.CloseElement();
            string recent=s.Lines.FirstOrDefault()??"暂无运行消息";
            Open(b,"p","sg-compact-recent");b.AddAttribute(seq++,"title",recent);
            Text(b,"b","最近：");b.AddContent(seq++,recent);b.CloseElement();
            b.CloseElement();
        }
        if(!Folded)
        {
        Open(b,"div","sg-status");Text(b,"span",s.Enabled?"接管已启用":"接管已暂停");Text(b,"span",s.Connected?"QQ 已连接":"QQ 未连接");Text(b,"span",s.Busy?"请求处理中 / 排队":"模型空闲");Text(b,"span",s.Time+" 更新");b.CloseElement();
        foreach(var g in s.Groups)
        {
            Open(b,"div","sg-runtime-group");Open(b,"b");b.AddContent(seq++,g.Id+" "+g.Name+" · ");Text(b,"strong",g.State);b.CloseElement();
            Text(b,"p","待处理："+g.Queue);Text(b,"p",g.Waiting);
            if(g.ActiveRemaining!="—")Text(b,"p","固定活跃期剩余："+g.ActiveRemaining+"（不续期）");
            Text(b,"p","其他 AI："+g.OtherAI,"sg-other");b.CloseElement();
        }
        if(s.Groups.Length==0)Hint(b,"没有配置接管群，不处理群消息。");
        Open(b,"div","sg-tools");
        Open(b,"button","sg-btn");b.AddAttribute(seq++,"type","button");b.AddAttribute(seq++,"onclick",EventCallback.Factory.Create(this,()=>StateHasChanged()));b.AddContent(seq++,"刷新状态");b.CloseElement();
        Open(b,"button","sg-btn");b.AddAttribute(seq++,"type","button");b.AddAttribute(seq++,"onclick",EventCallback.Factory.Create(this,()=>Module?.OpenLogFolder()));b.AddContent(seq++,"打开日志文件夹");b.CloseElement();b.CloseElement();
        if(s.Error!=null)Text(b,"div","日志写入失败："+s.Error,"sg-error");
        Text(b,"p","今日完整日志："+s.File,"sg-path");
        Text(b,"p","软件总日志："+Path.Combine(Path.GetDirectoryName(AlifePath.StorageFolderPath)??AppContext.BaseDirectory,"Temp","alife.log"),"sg-path");
        }
        b.CloseElement();
        if(!RuntimeOnly && Folded)
        {
            b.CloseElement();
            return;
        }
        Open(b,"div","sg-log-area");b.SetKey(rootId);b.AddAttribute(seq++,"id",rootId);b.AddAttribute(seq++,"data-at-bottom","true");
        int parentSeq=seq;b.OpenRegion(0);seq=0;
        Open(b,"div","sg-log-toolbar");Text(b,"b","运行日志");
        Open(b,"input");b.AddAttribute(seq++,"type","text");b.AddAttribute(seq++,"placeholder","按群号、QQ 号、状态或原因筛选");b.AddAttribute(seq++,"aria-label","运行日志筛选");b.AddAttribute(seq++,"value",logFilter);
        b.AddAttribute(seq++,"oninput",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>logFilter=e.Value?.ToString()??""));b.CloseElement();
        b.CloseElement();
        var lines=s.Lines.Where(l=>string.IsNullOrWhiteSpace(logFilter)||l.Contains(logFilter,StringComparison.OrdinalIgnoreCase)).Take(100).Reverse().ToArray();
        Open(b,"div","sg-log");b.AddAttribute(seq++,"id",streamId);b.AddAttribute(seq++,"role","log");b.AddAttribute(seq++,"aria-label","运行日志内容");b.AddAttribute(seq++,"aria-live","off");b.AddAttribute(seq++,"tabindex",0);
        Open(b,"div","sg-log-content");
        var duplicates=new Dictionary<string,int>();
        b.OpenRegion(10);
        if(lines.Length==0)
        {b.OpenElement(0,"div");b.AddAttribute(1,"class","sg-log-line");b.AddContent(2,"暂无匹配的运行记录。");b.CloseElement();}
        foreach(var line in lines)
        {
            duplicates.TryGetValue(line,out int occurrence);duplicates[line]=occurrence+1;
            b.OpenElement(0,"div");b.SetKey(line+"#"+occurrence);b.AddAttribute(1,"class","sg-log-line");b.AddContent(2,line);b.CloseElement();
        }
        b.CloseRegion();
        b.CloseElement();b.CloseElement();
        Open(b,"button","sg-log-jump");b.AddAttribute(seq++,"type","button");b.AddAttribute(seq++,"onclick",EventCallback.Factory.Create(this,()=>Js.InvokeVoidAsync("__alifeGuideLog.latest",streamId).AsTask()));b.AddContent(seq++,"⌄ 回到最新消息");b.CloseElement();
        Text(b,"div","最新在下 · 贴底自动跟随，上翻暂停 · 最多显示最近 500 条中的 100 条 · 完整日志按天保存","sg-log-footer");
        b.CloseRegion();seq=parentSeq;b.CloseElement();
        b.CloseElement();
    }
    void SectionTitle(RenderTreeBuilder b,string title,string scope)
    {Open(b,"div","sg-sec");Text(b,"h3",title);Text(b,"span",scope);b.CloseElement();}
    protected override void BuildRenderTree(RenderTreeBuilder b)
    {
        seq=0;var c=Configuration;
        Open(b,"style");b.AddContent(seq++,Css);b.CloseElement();Open(b,"div",RuntimeOnly?"sg-panel sg-monitor-panel":"sg-panel");
        if(RuntimeOnly)
        {
            Runtime(b);
            b.CloseElement();return;
        }
        if(error!=null) Text(b,"div",error,"sg-error");

        // 1. 表情静默与情绪补充
        SectionTitle(b,"1. 表情静默与情绪补充","可独立开关 · 私聊/群聊都能用");
        Open(b,"section","sg-card");
        Hint(b,"流程：收到纯表情 → 静默不唤醒 →（可选）暂存并在窗口期内附带到下一句文字。");
        Open(b,"div","sg-tools");
        Open(b,"label","sg-toggle");Open(b,"input");b.AddAttribute(seq++,"type","checkbox");b.AddAttribute(seq++,"checked",c.EmotionFilterEnabled);
        b.AddAttribute(seq++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>c.EmotionFilterEnabled=e.Value is true));b.CloseElement();b.AddContent(seq++,"启用纯表情静默（单独发表情 / 表情包不唤醒 AI）");b.CloseElement();
        b.CloseElement();
        Open(b,"div",c.EmotionFilterEnabled?"sg-indent":"sg-indent disabled");
        Open(b,"div","sg-tools");
        Open(b,"label","sg-toggle");Open(b,"input");b.AddAttribute(seq++,"type","checkbox");b.AddAttribute(seq++,"checked",c.EmotionPrivateAndUnmanaged);
        b.AddAttribute(seq++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>c.EmotionPrivateAndUnmanaged=e.Value is true));b.CloseElement();b.AddContent(seq++,"私聊与未接管群也生效");b.CloseElement();
        Open(b,"label","sg-toggle");Open(b,"input");b.AddAttribute(seq++,"type","checkbox");b.AddAttribute(seq++,"checked",c.QuietReactions);
        b.AddAttribute(seq++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>c.QuietReactions=e.Value is true));b.CloseElement();b.AddContent(seq++,"表情回应（贴表情）不单独唤醒");b.CloseElement();
        b.CloseElement();
        Open(b,"label","sg-toggle");Open(b,"input");b.AddAttribute(seq++,"type","checkbox");b.AddAttribute(seq++,"checked",c.EmotionSupplementEnabled);
        b.AddAttribute(seq++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>c.EmotionSupplementEnabled=e.Value is true));b.CloseElement();b.AddContent(seq++,"└─ 静默后暂存为情绪补充");b.CloseElement();
        Hint(b,"开启后，被静默的表情会暂存下来，附带到同一人接下来的文字消息中（只用已有描述，不额外识图）；关闭则仅静默丢弃、不作补充。");
        if(c.EmotionSupplementEnabled)
        {
            Number(b,"关联时间窗口（表情与文字相隔不超过）",c.EmotionSeconds,v=>c.EmotionSeconds=v,"秒","超出该时间窗口的暂存表情不再附带。",120);
        }
        b.CloseElement();
        b.CloseElement();

        // 2. 图片去重与表情包收藏
        SectionTitle(b,"2. 图片去重与表情包收藏","仅在接管群生效");
        RenderImageLibrary(b,c);
        Open(b,"section","sg-card");Text(b,"h4","悄悄收藏 · 高度关注");
        Open(b,"label","sg-toggle");Open(b,"input");b.AddAttribute(seq++,"type","checkbox");b.AddAttribute(seq++,"checked",c.SilentCollect);
        b.AddAttribute(seq++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>c.SilentCollect=e.Value is true));b.CloseElement();b.AddContent(seq++,"后台静默收藏");b.CloseElement();
        Hint(b,"只下载、去重、保存到共享表情库存，不调用模型、不反馈收藏消息。关注名单只影响收藏。");
        IDs(b,"高度关注 QQ 号",c.FocusUsers,v=>c.FocusUsers=v,"多个 QQ 号用逗号分隔；不会因此优先回复，也不改变对待方式。");
        Open(b,"div","sg-grid");
        Number(b,"普通群友收藏概率",c.CollectPercent,v=>c.CollectPercent=v,"%","每张候选独立抽样；0 为不收藏。",100,0);
        Number(b,"高度关注收藏概率",c.FocusCollectPercent,v=>c.FocusCollectPercent=v,"%","关注对象有更高采样率，并优先进入下载队列。",100,0);
        Number(b,"普通用户每小时最多",c.CollectPerHour,v=>c.CollectPerHour=v,"张","只计算成功新增，不计重复或失败。",200,0);
        Number(b,"关注用户每小时最多",c.FocusCollectPerHour,v=>c.FocusCollectPerHour=v,"张","避免连发表情让库存快速塞满。",200,0);
        b.CloseElement();
        Open(b,"details","sg-details");Text(b,"summary","库存和文件限制");Open(b,"div","sg-grid");
        Number(b,"共享库存最多",c.CollectionLimit,v=>c.CollectionLimit=v,"张","达到上限暂停新增，保留现有表情。",5000);
        Number(b,"单张收藏大小上限",c.CollectionMaxMb,v=>c.CollectionMaxMb=v,"MB","仅处理协议明确标记的表情包，不把 GIF 或普通照片自动当成表情包。",16);
        b.CloseElement();b.CloseElement();b.CloseElement();

        // 3. 发送拦截与状态面板（辅助功能）
        SectionTitle(b,"3. 发送拦截与辅助设置","辅助功能");
        Open(b,"section","sg-card");Text(b,"h4","静默拦截拒绝与劝导话术");
        Open(b,"label","sg-toggle");Open(b,"input");b.AddAttribute(seq++,"type","checkbox");b.AddAttribute(seq++,"checked",c.SilentRefusals);
        b.AddAttribute(seq++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>c.SilentRefusals=e.Value is true));b.CloseElement();b.AddContent(seq++,"命中拒绝/说教或拦截短语时静默取消发送");b.CloseElement();
        Hint(b,"命中时取消本条及本轮后续 QQ 发送，包括真人 @。不补发、不让模型重写。仅影响接管群。");
        IDs(b,"补充拦截短语",c.SilentReplyPhrases,v=>c.SilentReplyPhrases=v,"用分号分隔，每条至少 4 字。普通服装、LoRA 或绘画讨论不会仅因话题名被拦截。");
        Open(b,"label","sg-toggle");b.AddAttribute(seq++,"style","margin-top:12px");Open(b,"input");b.AddAttribute(seq++,"type","checkbox");b.AddAttribute(seq++,"checked",c.ShowSidebarMenu);
        b.AddAttribute(seq++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>{bool v=e.Value is true;c.ShowSidebarMenu=v;SurvivalGuide.SidebarMenuVisible=v;}));b.CloseElement();b.AddContent(seq++,"在角色左侧栏显示“群聊生存指南”独立监控页（默认隐藏）");b.CloseElement();
        b.CloseElement();

        // 4. 群聊参与节奏调度
        SectionTitle(b,"4. 群聊参与节奏调度","受“启用接管”+“接管这些群”控制");
        Runtime(b);
        Open(b,"section","sg-card");Text(b,"h4","参与范围");
        IDs(b,"接管这些群",c.Groups,v=>c.Groups=v,"多个群号用逗号分隔；留空则不接管。私聊不受影响。");
        IDs(b,"群里的其他 AI",c.OtherAIs,v=>c.OtherAIs=v,"填写 AI 的 QQ 号，用于识别活跃状态。仍需在 QQ 套件中解除它们的屏蔽。");b.CloseElement();
        Open(b,"div","sg-grid");
        StateHead(b,"观望 · 先听一会儿","#3986db","攒一批真人消息，再判断有没有想说的。");
        Range(b,"每批等待",c.WatchMin,c.WatchMax,v=>c.WatchMin=v,v=>c.WatchMax=v,"每批随机等待；有新真人消息才会请求模型。");
        Text(b,"span","策略默认 30–60 秒","sg-tag");b.CloseElement();
        StateHead(b,"活跃 · 参与聊天","#269c87","接上话后短暂参与，也可以随时主动停下。");
        Range(b,"每批等待",c.BatchMin,c.BatchMax,v=>c.BatchMin=v,v=>c.BatchMax=v,"参考真人续句节奏，建议 4–10 秒。");
        Range(b,"本次参与时长",c.ActiveMin,c.ActiveMax,v=>c.ActiveMin=v,v=>c.ActiveMax=v,"开始时抽取一次截止点；新消息或 @ 都不续期。");
        Text(b,"span","时长沿用默认 60–180 秒","sg-tag");b.CloseElement();
        StateHead(b,"避让 · 二级观望","#b37d31","其他 AI 正在接话时，放慢参与节奏。");
        Range(b,"每批等待",c.SlowMin,c.SlowMax,v=>c.SlowMin=v,v=>c.SlowMax=v,"只补充真人话题，不与 AI 反复互评。");
        Text(b,"span","策略默认 90–180 秒","sg-tag");b.CloseElement();b.CloseElement();
        Open(b,"section","sg-card");Text(b,"h4","真人 @ 优先 + 防抖合批");Open(b,"div","sg-grid");
        Number(b,"同一用户安静等待",c.DebounceSeconds,v=>{c.DebounceSeconds=v;if(c.DebounceMaxSeconds<v)c.DebounceMaxSeconds=v;},"秒","同一人再发消息就重新计时；其他人的消息各自计算。",60);
        Number(b,"同一组最多等待",c.DebounceMaxSeconds,v=>{c.DebounceMaxSeconds=v;if(c.DebounceSeconds>v)c.DebounceSeconds=v;},"秒","连续发送达到上限也会推送，防止一直等下去。",120);
        Number(b,"每轮最多发送",c.MaxTurnSends,v=>c.MaxTurnSends=v,"条","可以自然分段；已移除普通发言的固定冷却限制。",4);
        b.CloseElement();b.CloseElement();
        Open(b,"details","sg-card sg-details");Text(b,"summary","时间依据与高级说明");
        Open(b,"ul");Text(b,"li","统计范围：11 月 27 日至 12 月 6 日，同一群的 7,049 条文本；媒体和引用原文未包含。");
        Text(b,"li","小雨近距离续句间隔的中间 50% 约为 4–10 秒，共 36 个间隔；样本有限，只作节奏参考。");
        Text(b,"li","小汐短时相邻独立轮次的间隔：下四分位 19 秒、中位数 38 秒；共 865 个间隔，仅统计 5 分钟以内的间隔。");
        Text(b,"li","观望、避让和固定参与时长属于参与策略，历史记录不能确定最佳值，所以保留原默认范围。");
        Text(b,"li","其他 AI：90 秒且 12 条消息内的 @ 回复视为被动；8 秒内的近距离分段合并；120 秒内最多跨 20 条消息出现 3 轮主动发言，判为活跃；120 秒没有新的主动轮次就失活。其他 AI @ 本机也参与上述判断，但不入对话、不触发回复。");b.CloseElement();
        Number(b,"待处理消息保留",c.MessageTtl,v=>c.MessageTtl=v,"秒","过期消息不补发。工程默认 180 秒，与聊天兴趣无关。",600);
        b.CloseElement();
        Open(b,"div","sg-note");Open(b,"strong");b.AddContent(seq++,"保存方式：");b.CloseElement();
        b.AddContent(seq++,"点击下方“应用到角色”保存当前角色的设置；重新激活角色可重置计时。真人 @ 优先排队，模型正忙时仍需等待。");
        b.CloseElement();b.CloseElement();
    }
    void RenderImageLibrary(RenderTreeBuilder b,SurvivalConfig c)
    {
        Open(b,"section","sg-card");Text(b,"h4","图片与表情 · 统一资料库");
        Open(b,"label","sg-toggle");Open(b,"input");b.AddAttribute(seq++,"type","checkbox");b.AddAttribute(seq++,"checked",c.ImageDatabase);
        b.AddAttribute(seq++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>c.ImageDatabase=e.Value is true));b.CloseElement();b.AddContent(seq++,"原图指纹去重与描述复用");b.CloseElement();
        Hint(b,"首次普通图片正常压缩识图；重复图按表情处理，不重新上传。描述只随首次实际看图顺手保存，没有描述就保留未标注，不额外请求模型。");
        Hint(b,Module?.ImageLibraryStatus??"激活角色后可查看资料库。");
        IDs(b,"QQ 原图缓存目录",c.QqOriginalRoot,v=>c.QqOriginalRoot=v,"可选：优先从月份/Ori 找本地原图；留空或不存在时自动通过 QQ 图片链接下载。");
        Open(b,"div","sg-tools");
        Open(b,"button","sg-btn");b.AddAttribute(seq++,"type","button");
        b.AddAttribute(seq++,"onclick",EventCallback.Factory.Create(this,()=>{
            string? found=Module!=null?Module.AutoDetectQqOriginalRoot():SurvivalGuide.DetectQqOriginalRoot(0);
            if(!string.IsNullOrEmpty(found)){c.QqOriginalRoot=found;qqRootFeedback="已自动找到并填入："+found+"（请点击下方“应用到角色”保存）";}
            else qqRootFeedback="未自动找到 NTQQ 原图目录；留空不影响使用，将自动通过 QQ 图片链接下载。";
        }));
        b.AddContent(seq++,"自动查找");b.CloseElement();
        if(!string.IsNullOrEmpty(c.QqOriginalRoot))
        {
            Open(b,"button","sg-btn");b.AddAttribute(seq++,"type","button");
            b.AddAttribute(seq++,"onclick",EventCallback.Factory.Create(this,()=>{c.QqOriginalRoot="";qqRootFeedback="已清空；留空将自动通过 QQ 图片链接下载。";}));
            b.AddContent(seq++,"清空");b.CloseElement();
        }
        b.CloseElement();
        if(!string.IsNullOrEmpty(qqRootFeedback)) Hint(b,qqRootFeedback);
        if(Module!=null)
        {
            Open(b,"button");b.AddAttribute(seq++,"type","button");b.AddAttribute(seq++,"class","sg-btn");b.AddAttribute(seq++,"onclick",EventCallback.Factory.Create(this,()=>Module.OpenImageLibraryFolder()));b.AddContent(seq++,"打开数据库文件夹");b.CloseElement();
        }
        b.CloseElement();
    }
}
