using System;
using System.IO;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Threading;
using Alife.Framework;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace Local.QQLinkDownloader;
public sealed class DownloaderUI:ModuleUIBase<LinkDownloader,DownloadConfig>,IAsyncDisposable
{
    int s;string status="点击刷新查看本地索引",message="";bool reveal,busy,checkingCookie,checkingNotifications;CookieHealth? cookie;
    readonly CancellationTokenSource lifetime=new();
    protected override void OnInitialized(){_ = RefreshStatusLoop();}
    async Task RefreshStatusLoop()
    {
        try{using var timer=new PeriodicTimer(TimeSpan.FromSeconds(5));while(await timer.WaitForNextTickAsync(lifetime.Token))await InvokeAsync(StateHasChanged);}
        catch(OperationCanceledException){}catch(ObjectDisposedException){}
    }
    public ValueTask DisposeAsync(){lifetime.Cancel();lifetime.Dispose();return ValueTask.CompletedTask;}
    const string Css="""
    .xd{--line:#dfe5ee;--muted:#718096;--text:#253247;--card:#fff;color:var(--text);font:14px/1.65 'Microsoft YaHei',sans-serif;max-width:1080px;margin:auto;padding:8px 2px 20px}
    .xd *{box-sizing:border-box}.xd h2,.xd h3,.xd p{margin:0}.xd .hero{border:1px solid #dae6f7;border-radius:17px;padding:24px;background:linear-gradient(125deg,#f0f6ff,#f7f9ff 65%,#f0faf7);margin-bottom:18px;display:flex;gap:18px;align-items:center}.xd .mark{border-radius:15px;background:#243650;color:white;display:grid;place-items:center;font-size:28px;font-weight:700;width:62px;height:62px;flex:none}.xd h2{font-size:22px;letter-spacing:.4px}.xd .muted{font-size:12px;color:var(--muted)}.xd .tags{display:flex;gap:7px;flex-wrap:wrap;margin-top:9px}.xd .tag{font-size:11px;background:#fff9;padding:2px 9px;border:1px solid #dce5f3;border-radius:20px}.xd .grid{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:16px}.xd .card{background:var(--card);border:1px solid var(--line);border-radius:13px;padding:20px;min-width:0}.xd .wide{grid-column:1/-1}.xd h3{font-size:15px;margin-bottom:4px}.xd .number{color:#4e85ca;font-size:12px;margin-right:7px}.xd .field{display:flex;flex-direction:column;gap:5px;margin-top:15px}.xd .label{font-size:13px;font-weight:550}.xd input[type=text],.xd input[type=password],.xd input[type=number],.xd input[type=time]{border:1px solid var(--line);border-radius:8px;background:var(--card);color:var(--text);height:37px;padding:7px 10px;width:100%;font:inherit;font-size:13px;min-width:0}.xd input:focus{outline:2px solid #94bfff66;border-color:#7da8e0}.xd .row{display:flex;align-items:center;justify-content:space-between;gap:12px;margin-top:14px}.xd .toggle{display:flex;align-items:center;gap:8px;font-size:13px}.xd input[type=checkbox]{width:17px;height:17px;accent-color:#4b82cb}.xd .inline{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:14px}.xd button{border:1px solid var(--line);border-radius:8px;padding:6px 12px;background:var(--card);color:#386daa;font:inherit;font-size:12px;cursor:pointer;white-space:nowrap}.xd button:hover{border-color:#83a8d8;background:#f1f6fe}.xd button:disabled{opacity:.5;cursor:wait}.xd .code{padding:12px 14px;background:#f5f7fb;border-radius:9px;font:12px/1.9 Consolas,'Microsoft YaHei',monospace;white-space:pre-wrap;overflow-wrap:anywhere;margin-top:13px}.xd .foot{font-size:12px;color:var(--muted);padding:13px 16px;border:1px dashed var(--line);border-radius:10px;margin-top:16px}.xd .status{display:flex;align-items:center;gap:10px;flex-wrap:wrap;padding:13px 17px;background:#f7faff;border:1px solid var(--line);border-radius:11px;margin-bottom:16px}.xd .status b{font-size:12px;color:#2c6d94}.xd .status button{margin-left:auto}.xd details{margin-top:16px}.xd summary{cursor:pointer;font-size:13px;color:#64768d}.xd .feedback{margin-top:12px;color:#ac6525;font-size:12px;overflow-wrap:anywhere}
    .xd .grid{grid-template-columns:repeat(auto-fit,minmax(min(100%,370px),1fr))}
    @media(max-width:700px){.xd .grid{grid-template-columns:1fr}.xd .hero{padding:18px}.xd .inline{grid-template-columns:1fr}.xd h2{font-size:19px}}
    @media(prefers-color-scheme:dark){.xd{--line:#344258;--muted:#9aaabe;--text:#dce6f3;--card:#202a3a}.xd .hero{background:linear-gradient(125deg,#24344e,#25322f);border-color:#3c506c}.xd .code,.xd .status{background:#243247}.xd .tag{background:#283a50;border-color:#425572}.xd button:hover{background:#2c405b}}
    """;
    void Open(RenderTreeBuilder b,string name,string? cls=null){b.OpenElement(s++,name);if(cls!=null)b.AddAttribute(s++,"class",cls);}
    void Text(RenderTreeBuilder b,string name,string text,string? cls=null){Open(b,name,cls);b.AddContent(s++,text);b.CloseElement();}
    void Card(RenderTreeBuilder b,string number,string title,string hint,bool wide=false)
    {Open(b,"section",wide?"card wide":"card");Open(b,"h3");Text(b,"span",number,"number");b.AddContent(s++,title);b.CloseElement();}
    void Field(RenderTreeBuilder b,string title,string value,Action<string> setter,string hint="",bool secret=false)
    {
        Open(b,"label","field");Text(b,"span",title,"label");Open(b,"input");b.AddAttribute(s++,"type",secret&&!reveal?"password":"text");b.AddAttribute(s++,"value",value);b.AddAttribute(s++,"spellcheck","false");
        b.AddAttribute(s++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>setter(e.Value?.ToString()??"")));b.CloseElement();b.CloseElement();
    }
    void Number(RenderTreeBuilder b,string title,int value,Action<int> setter,int min,int max,string hint="")
    {
        Open(b,"label","field");Text(b,"span",title,"label");Open(b,"input");b.AddAttribute(s++,"type","number");b.AddAttribute(s++,"min",min);b.AddAttribute(s++,"max",max);b.AddAttribute(s++,"value",value);
        b.AddAttribute(s++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>{if(int.TryParse(e.Value?.ToString(),out int n)&&n>=min&&n<=max){message="";setter(n);}else message=$"{title}须为 {min}—{max} 的整数。";}));b.CloseElement();b.CloseElement();
    }
    void Toggle(RenderTreeBuilder b,string title,bool value,Action<bool> setter)
    {Open(b,"label","toggle");Open(b,"input");b.AddAttribute(s++,"type","checkbox");b.AddAttribute(s++,"checked",value);b.AddAttribute(s++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>setter(e.Value is true)));b.CloseElement();b.AddContent(s++,title);b.CloseElement();}
    void TimeField(RenderTreeBuilder b,string title,string value,Action<string> setter)
    {
        Open(b,"label","field");Text(b,"span",title,"label");Open(b,"input");b.AddAttribute(s++,"type","time");b.AddAttribute(s++,"value",value);
        b.AddAttribute(s++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>{string t=e.Value?.ToString()??"";if(TimeSpan.TryParseExact(t,"hh\\:mm",System.Globalization.CultureInfo.InvariantCulture,out var v)&&v<TimeSpan.FromDays(1)){setter(t);message="";}else message="请输入有效时间。";}));b.CloseElement();b.CloseElement();
    }
    void SetNotificationInterval(DownloadConfig config,int hours,int minutes)
    {
        int seconds=hours*3600+minutes*60;
        if(seconds<60||seconds>86400){message="检查间隔须为 1 分钟至 24 小时。";return;}
        config.NotificationPollSeconds=seconds;message="";
    }
    void Button(RenderTreeBuilder b,string title,Action action)
    {Open(b,"button");b.AddAttribute(s++,"type","button");b.AddAttribute(s++,"onclick",EventCallback.Factory.Create(this,action));b.AddContent(s++,title);b.CloseElement();}
    async Task Refresh()
    {if(Module==null){status="角色未激活，启动后可查看本地统计";return;}busy=true;try{status=await Module.GetArchiveStatus();}catch{status="无法读取索引，请检查已应用的归档目录";}finally{busy=false;}}
    static string FormatCheckTime(string value)=>DateTimeOffset.TryParse(value,out var t)?t.ToOffset(TimeSpan.FromHours(8)).ToString("yy年MM月dd日 HH:mm"):"尚未检查";
    async Task CheckCookie()
    {
        if(Module==null)return;checkingCookie=true;
        try{cookie=await Module.CheckCookieAsync();message=cookie.Message;}catch{message="检查未完成";}finally{checkingCookie=false;}
    }
    protected override void BuildRenderTree(RenderTreeBuilder b)
    {
        s=0;var c=Configuration;cookie=Module?.ReadCookieHealth()??cookie;Open(b,"style");b.AddContent(s++,Css);b.CloseElement();Open(b,"div","xd");
        Open(b,"header","hero");Text(b,"div","X","mark");Open(b,"div");Text(b,"h2","推特媒体归档");Text(b,"p","作者更新、原始媒体与本地资料库","muted");Open(b,"div","tags");Text(b,"span","仅媒体作品","tag");Text(b,"span","本地文件优先","tag");Text(b,"span","不请求聊天模型","tag");b.CloseElement();b.CloseElement();b.CloseElement();
        Open(b,"div","status");Text(b,"b",c.Enabled?"● 接管已开启":"○ 接管已暂停");Text(b,"span",status,"muted");Open(b,"button");b.AddAttribute(s++,"type","button");b.AddAttribute(s++,"disabled",busy);b.AddAttribute(s++,"onclick",EventCallback.Factory.Create(this,Refresh));b.AddContent(s++,busy?"读取中…":"刷新本地统计");b.CloseElement();b.CloseElement();
        Open(b,"div","grid");
        Card(b,"订阅","X 通知 → QQ","",true);
        Toggle(b,"自动推送订阅更新",c.NotificationEnabled,v=>c.NotificationEnabled=v);
        Field(b,"推送目标群",c.NotificationGroup,v=>c.NotificationGroup=v);
        Field(b,"补漏作者 · @账号，逗号分隔",c.NotificationAuthors,v=>c.NotificationAuthors=v);
        Open(b,"div","inline");Number(b,"检查间隔 · 小时",c.NotificationPollSeconds/3600,v=>SetNotificationInterval(c,v,c.NotificationPollSeconds/60%60),0,24);Number(b,"检查间隔 · 分钟",c.NotificationPollSeconds/60%60,v=>SetNotificationInterval(c,c.NotificationPollSeconds/3600,v),0,59);b.CloseElement();
        Number(b,"每轮读取页数",c.NotificationPages,v=>c.NotificationPages=v,1,10);
        Toggle(b,"启用免打扰时段 · 北京时间",c.NotificationQuietEnabled,v=>c.NotificationQuietEnabled=v);
        Open(b,"div","inline");TimeField(b,"免打扰开始",c.NotificationQuietStart,v=>c.NotificationQuietStart=v);TimeField(b,"免打扰结束",c.NotificationQuietEnd,v=>c.NotificationQuietEnd=v);b.CloseElement();
        Number(b,"补发间隔 · 秒",c.NotificationSendSeconds,v=>c.NotificationSendSeconds=v,10,3600);
        Number(b,"每轮最多补发作品数",c.NotificationBatchSize,v=>c.NotificationBatchSize=v,1,20);
        Text(b,"p",Module?.NotificationStatus??"角色启动后检查通知","muted");
        Open(b,"button");b.AddAttribute(s++,"type","button");b.AddAttribute(s++,"disabled",Module==null||checkingNotifications);b.AddAttribute(s++,"onclick",EventCallback.Factory.Create(this,async()=>{if(Module==null)return;checkingNotifications=true;try{await Module.RefreshNotifications();}catch{message="通知检查暂未完成";}finally{checkingNotifications=false;}}));b.AddContent(s++,checkingNotifications?"检查中…":"立即检查通知");b.CloseElement();b.CloseElement();
        Card(b,"01","归档与登录","路径可独立设置。Cookie 不会进入压缩包或群聊。",true);
        Field(b,"媒体归档根目录",c.ArchiveRoot,v=>c.ArchiveRoot=v,"目录结构：归档根目录 / 作者账号 / 帖子ID / 原图、视频、链接与文案");
        Field(b,"Cookie 文件",c.CookiesFile,v=>c.CookiesFile=v,"Netscape 格式，包含 HttpOnly auth_token；覆盖同一路径即可更新登录。");
        Open(b,"div","row");Text(b,"span",cookie?.Message??"尚未检查 Cookie","muted");Button(b,"打开归档目录",()=>{try{if(Directory.Exists(c.ArchiveRoot))Process.Start(new ProcessStartInfo(c.ArchiveRoot){UseShellExecute=true});else message="请先设置已存在的归档目录。";}catch{message="无法打开目录，请检查路径。";}});b.CloseElement();
        Open(b,"div","row");Toggle(b,"每日检查 Cookie",c.DailyCookieCheck,v=>c.DailyCookieCheck=v);Open(b,"button");b.AddAttribute(s++,"type","button");b.AddAttribute(s++,"disabled",checkingCookie||Module==null);b.AddAttribute(s++,"onclick",EventCallback.Factory.Create(this,CheckCookie));b.AddContent(s++,checkingCookie?"检查中…":"立即检查 Cookie");b.CloseElement();b.CloseElement();
        Open(b,"label","field");Text(b,"span","检查时间 · 北京时间","label");Open(b,"input");b.AddAttribute(s++,"type","time");b.AddAttribute(s++,"value",c.CookieCheckTime);b.AddAttribute(s++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>{string t=e.Value?.ToString()??"";if(TimeSpan.TryParseExact(t,"hh\\:mm",System.Globalization.CultureInfo.InvariantCulture,out var v)&&v<TimeSpan.FromDays(1))c.CookieCheckTime=t;else message="请输入有效的检查时间。";}));b.CloseElement();b.CloseElement();
        if(cookie!=null){Text(b,"p","上次检查："+FormatCheckTime(cookie.CheckedAt),"muted");if(!string.IsNullOrEmpty(cookie.ExpiresAt))Text(b,"p","本地到期时间："+FormatCheckTime(cookie.ExpiresAt),"muted");}
        b.CloseElement();
        Card(b,"02","列表与更新","列表只列有媒体的作品，图片 / 动图 / 视频分别计数。");
        Number(b,"每页作品数",c.PageSize,v=>c.PageSize=v,1,20,"");Number(b,"列表文案预览字数",c.PreviewLength,v=>c.PreviewLength=v,1,200);
        Open(b,"div","inline");Number(b,"索引刷新间隔 · 秒",c.IndexTtl,v=>c.IndexTtl=v,0,86400);Number(b,"索引作品上限",c.IndexLimit,v=>c.IndexLimit=v,10,10000);b.CloseElement();
        b.CloseElement();
        Card(b,"03","发送与压缩包","图片与 GIF 合计达到 4 张时打包，其余合并成一条消息。");
        Open(b,"div","row");Toggle(b,"达到数量时发送ZIP",c.UseZipArchives,v=>c.UseZipArchives=v);b.CloseElement();
        Open(b,"div","inline");Number(b,"合并转发 · 媒体数量",c.ForwardThreshold,v=>c.ForwardThreshold=v,2,30);Number(b,"发送ZIP · 媒体数量",c.ZipThreshold,v=>c.ZipThreshold=v,2,30);b.CloseElement();
        Open(b,"div","row");Toggle(b,"启用密码",c.EncryptArchives,v=>c.EncryptArchives=v);Toggle(b,"显示密码",reveal,v=>reveal=v);b.CloseElement();
        Field(b,"解压密码",c.ArchivePassword,v=>c.ArchivePassword=v,"",true);
        Open(b,"div","row");Toggle(b,"自动回传媒体",c.ReturnMedia,v=>c.ReturnMedia=v);b.CloseElement();
        b.CloseElement();
        Card(b,"04","QQ 接管范围","命中 /推 或推文链接后整条消息不进入普通聊天。");
        Open(b,"div","row");Toggle(b,"启用下载接管",c.Enabled,v=>c.Enabled=v);Toggle(b,"处理群聊",c.Groups,v=>c.Groups=v);Toggle(b,"处理私聊",c.Private,v=>c.Private=v);b.CloseElement();
        Field(b,"接管群号",c.AllowedGroups,v=>c.AllowedGroups=v,"逗号分隔；留空处理所有未屏蔽群。");Field(b,"忽略的 AI 账号",c.IgnoredUsers,v=>c.IgnoredUsers=v);b.CloseElement();
        Card(b,"05","命令速查","作品序号来自最近的作者索引；索引过期时联网检查更新。");
        Open(b,"label","field");Text(b,"span","/推 帮助文案模板","label");Open(b,"textarea");b.AddAttribute(s++,"rows",7);b.AddAttribute(s++,"style","width:100%;padding:10px;border:1px solid var(--line);border-radius:8px;background:var(--card);color:var(--text);font:inherit;resize:vertical");b.AddAttribute(s++,"value",c.HelpTemplate);
        b.AddAttribute(s++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>c.HelpTemplate=e.Value?.ToString()??""));b.CloseElement();b.CloseElement();
        Text(b,"p","动态字段：{每页条数} {第二页起} {第二页止} {发送方式} {打包阈值} {解压密码}","muted");
        Open(b,"div","row");Button(b,"恢复默认文案",()=>c.HelpTemplate=LinkDownloader.DefaultHelpTemplate);b.CloseElement();
        Text(b,"div",LinkDownloader.RenderHelp(c),"code");b.CloseElement();b.CloseElement();
        Open(b,"details");Text(b,"summary","高级设置 · 下载限制与运行环境");Open(b,"div","card");Open(b,"div","inline");Number(b,"单文件上限 · MB",c.MaxFileMb,v=>c.MaxFileMb=v,1,1024);Number(b,"单帖总量上限 · MB",c.MaxTotalMb,v=>c.MaxTotalMb=v,1,2048);Number(b,"任务超时 · 秒",c.TimeoutSeconds,v=>c.TimeoutSeconds=v,10,900);Number(b,"链接冷却 · 秒",c.CooldownSeconds,v=>c.CooldownSeconds=v,0,3600);Number(b,"每条消息最多链接",c.MaxLinks,v=>c.MaxLinks=v,1,10);b.CloseElement();Field(b,"代理",c.Proxy,v=>c.Proxy=v,"留空使用本机网络环境。");Field(b,"Python 路径",c.PythonPath,v=>c.PythonPath=v,"留空使用 Alife 内置 Python。");b.CloseElement();b.CloseElement();
        if(message.Length>0)Text(b,"p",message,"feedback");
        b.CloseElement();
    }
}
