using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Diagnostics;
using System.ComponentModel;
using Alife.Framework;
using Alife.Foundation;
using QQSuite.Core;
using Microsoft.Extensions.Logging;

namespace Local.QQLinkDownloader;
public sealed class DownloadConfig
{
    [DisplayName("启用 X / 推特链接下载")] public bool Enabled {get;set;}
    [DisplayName("处理群聊")] public bool Groups {get;set;}
    [DisplayName("处理私聊")] public bool Private {get;set;}
    [DisplayName("接管群号（留空为所有未屏蔽群）")] public string AllowedGroups {get;set;}="";
    [DisplayName("忽略账号（其他 AI）")] public string IgnoredUsers {get;set;}="";
    [DisplayName("自动回传图片和视频")] public bool ReturnMedia {get;set;}
    [DisplayName("单条消息最多链接数")] public int MaxLinks {get;set;}
    [DisplayName("同会话同链接冷却秒数")] public int CooldownSeconds {get;set;}
    [DisplayName("单文件上限 MB")] public int MaxFileMb {get;set;}
    [DisplayName("单次下载总量上限 MB")] public int MaxTotalMb {get;set;}
    [DisplayName("下载超时秒数")] public int TimeoutSeconds {get;set;}
    [DisplayName("Cookie 文件（本地 Netscape 格式）")] public string CookiesFile {get;set;}="";
    [DisplayName("永久归档目录")] public string ArchiveRoot {get;set;}="";
    [DisplayName("启用密码")] public bool EncryptArchives {get;set;}
    [DisplayName("达到数量时发送ZIP")] public bool UseZipArchives {get;set;}
    [DisplayName("ZIP媒体数量阈值")] public int ZipThreshold {get;set;}
    [DisplayName("合并转发媒体数量阈值")] public int ForwardThreshold {get;set;}
    [DisplayName("解压密码")] public string ArchivePassword {get;set;}="";
    [DisplayName("列表文案预览字数")] public int PreviewLength {get;set;}
    [DisplayName("/推 帮助文案模板")] public string HelpTemplate {get;set;}="";
    [DisplayName("每日检查 Cookie")] public bool DailyCookieCheck {get;set;}
    [DisplayName("每日检查时间")] public string CookieCheckTime {get;set;}="";
    [DisplayName("作者索引刷新间隔秒数")] public int IndexTtl {get;set;}
    [DisplayName("列表每页作品数")] public int PageSize {get;set;}
    [DisplayName("每次最多索引作品数")] public int IndexLimit {get;set;}
    [DisplayName("代理（留空使用系统网络环境）")] public string Proxy {get;set;}="";
    [DisplayName("Python 路径（留空使用 Alife 内置 Python）")] public string PythonPath {get;set;}="";
    public bool NotificationEnabled {get;set;}
    public string NotificationGroup {get;set;}="";
    public string NotificationAuthors {get;set;}="";
    public int NotificationPollSeconds {get;set;}
    public int NotificationPages {get;set;}
    public int NotificationSendSeconds {get;set;}
    public int NotificationBatchSize {get;set;}
    public bool NotificationQuietEnabled {get;set;}
    public string NotificationQuietStart {get;set;}="";
    public string NotificationQuietEnd {get;set;}="";
}
public static class XLinks
{
    static readonly Regex Link=new(@"https?://(?:(?:www|mobile|m)\.)?(?:x\.com|twitter\.com)/(?:[A-Za-z0-9_]+/status|i/(?:web/)?status)/(?<id>[0-9]+)(?=$|[^A-Za-z0-9_])",RegexOptions.IgnoreCase|RegexOptions.Compiled);
    public static string[] Extract(OneBotMessageEvent ev)
    {
        var text=new StringBuilder(ev.RawMessage ?? "");
        if(ev.Message is JsonElement j)Collect(j,text,0);
        else if(ev.Message is string s)text.Append(' ').Append(s);
        string decoded=System.Net.WebUtility.HtmlDecode(text.ToString()).Replace("\\/","/");
        return Link.Matches(decoded).Select(m=>"https://x.com/i/status/"+m.Groups["id"].Value).Distinct().ToArray();
    }
    static void Collect(JsonElement e,StringBuilder b,int depth)
    {
        if(depth>8 || b.Length>1000000)return;
        if(e.ValueKind==JsonValueKind.String) {var s=e.GetString()??"";b.Append(' ').Append(s);
            if(s.Length<100000 && s.TrimStart().StartsWith("{"))try{using var doc=JsonDocument.Parse(s);Collect(doc.RootElement,b,depth+1);}catch(JsonException){} }
        else if(e.ValueKind==JsonValueKind.Array)foreach(var item in e.EnumerateArray())Collect(item,b,depth+1);
        else if(e.ValueKind==JsonValueKind.Object)foreach(var p in e.EnumerateObject())Collect(p.Value,b,depth+1);
    }
    public static bool ContainsId(string list,long id)=>list.Split(new[]{',','，',' ',';','；','\r','\n'},StringSplitOptions.RemoveEmptyEntries).Any(s=>long.TryParse(s,out var n)&&n==id);
}
[Module("QQ 链接媒体下载","X / 推特媒体归档、作者列表与本地优先回传。",defaultCategory:"QQ 独立扩展",editorUI:typeof(DownloaderUI))]
public sealed partial class LinkDownloader(ILogger<LinkDownloader> logger):ChatBehaviour,IConfigurable<DownloadConfig>
{
    public DownloadConfig Configuration {get;set;}=new();
    sealed record Job(OneBotClient Client,long Group,long User,long Message,string[] Urls,PushCommand? Command=null);
    readonly Channel<Job> queue=Channel.CreateBounded<Job>(32);
    readonly object gate=new();
    readonly Dictionary<string,long> recent=new();
    readonly CancellationTokenSource stop=new();
    IDisposable? route;
    Task? worker;
    string pluginDir="",root="",logPath="";
    bool destroyed;
    protected override Task OnAwake()
    {
        pluginDir=Path.Combine(AlifePath.StorageFolderPath,"Plugins","Local.QQLinkDownloader");
        root=Path.Combine(AlifePath.StorageFolderPath,Character.StorageKey,"QQLinkDownloader");
        Directory.CreateDirectory(root);logPath=Path.Combine(root,"downloads.log");
        SelfTest();
        route=QqIngressPipeline.ForActivity(ChatActivity).RegisterRoute("Local.QQLinkDownloader",Receive);
        worker=Task.Run(Work);
        cookieTask=Task.Run(CookieLoop);
        notificationTask=Task.Run(NotificationLoop);
        Note("启动：X/推特链接独立接管；不调用模型；不处理其他AI及自身消息。");
        return Task.CompletedTask;
    }
    void Note(string text)
    {
        logger.LogInformation("[QQ链接下载] {Event}",text);
        try{lock(gate){if(File.Exists(logPath)&&new FileInfo(logPath).Length>2*1024*1024)File.Move(logPath,logPath+".1",true);
            File.AppendAllText(logPath,DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss ")+text+Environment.NewLine);}}catch{}
    }
    bool Receive(OneBotMessageEvent ev,OneBotClient client)
    {
        var c=Configuration;
        if(destroyed||!c.Enabled||ev is OneBotMessageSentEvent||ev.UserId==client.BotId||XLinks.ContainsId(c.IgnoredUsers,ev.UserId))return false;
        if(ev.GroupId==0?!c.Private:!c.Groups||(!string.IsNullOrWhiteSpace(c.AllowedGroups)&&!XLinks.ContainsId(c.AllowedGroups,ev.GroupId)))return false;
        var command=ParseCommand(ReadCommandText(ev));
        var urls=XLinks.Extract(ev);if(urls.Length==0 && command==null)return false;
        lock(gate)
        {
            long now=Environment.TickCount64;
            foreach(var key in recent.Where(p=>now-p.Value>600000).Select(p=>p.Key).ToArray())recent.Remove(key);
            string messageKey=$"m:{ev.GroupId}:{ev.UserId}:{ev.MessageId}";
            if(recent.ContainsKey(messageKey))return true;
            recent[messageKey]=now;
            urls=urls.Where(u=>!recent.TryGetValue($"u:{ev.GroupId}:{(ev.GroupId==0?ev.UserId:0)}:{u}",out var t)||now-t>=Math.Clamp(c.CooldownSeconds,0,3600)*1000L).Take(Math.Clamp(c.MaxLinks,1,10)).ToArray();
            if(urls.Length==0 && command==null){Note($"会话 {ev.GroupId}/{ev.UserId} 同链接冷却，消息 {ev.MessageId} 已静默拦截。");return true;}
            if(!queue.Writer.TryWrite(new(client,ev.GroupId,ev.UserId,ev.MessageId,urls,command)))
            {Note($"队列已满，消息 {ev.MessageId} 已拦截，未发起下载。");return true;}
            foreach(var u in urls)recent[$"u:{ev.GroupId}:{(ev.GroupId==0?ev.UserId:0)}:{u}"]=now;
        }
        Note($"接管消息 {ev.MessageId}，群 {ev.GroupId} 用户 {ev.UserId}，{urls.Length} 个链接；跳过普通对话。");return true;
    }
    async Task Work()
    {
        try
        {
            await foreach(var item in queue.Reader.ReadAllAsync(stop.Token))
            {
                if(!Configuration.Enabled)continue;
                Note($"开始处理消息 {item.Message}，会话 {item.Group}/{item.User}，类型 {item.Command?.Action??"链接下载"}。");
                try{await operationGate.WaitAsync(stop.Token);try{await ProcessArchiveJob(item);}finally{operationGate.Release();}}
                catch(OperationCanceledException)when(stop.IsCancellationRequested){return;}
                catch(Exception ex)
                {
                    Note(ex is QqDeliveryException delivery?$"QQ 回传失败：{delivery.Action}，retcode={delivery.ReturnCode?.ToString()??"未知"}，{delivery.Reason}；本地归档保留。":"命令处理失败："+ex.GetType().Name);
                    try{await SendText(item,ex is QqDeliveryException q?q.PublicMessage:ex is DownloadFailure d?d.PublicMessage:"推特处理失败，请检查登录状态或本地目录。");}
                    catch(Exception send){Note("错误提示发送失败："+send.GetType().Name);}
                }
            }
        }
        catch(OperationCanceledException){}
    }
    string SafeError(string text)
    {
        if(!string.IsNullOrEmpty(Configuration.CookiesFile))text=text.Replace(Configuration.CookiesFile,"[Cookie文件]");
        if(!string.IsNullOrEmpty(Configuration.Proxy))text=text.Replace(Configuration.Proxy,"[代理]");
        return text.Length>400?text[..400]:text;
    }
    public sealed class DownloadFailure(string publicMessage):Exception(publicMessage){public string PublicMessage=>publicMessage;}
    public sealed class QqDeliveryException(string action,int? code,string reason):IOException(reason)
    {
        public string Action=>action;public int? ReturnCode=>code;public string Reason=>reason;
        public string PublicMessage=>"内容已处理，但 QQ 回传失败。本地归档已保留；请检查 QQ 连接、群权限或平台发送限制。";
    }
    public static void ValidateQqReply(JsonElement result,string action)
    {
        int? code=result.TryGetProperty("retcode",out var c)&&c.TryGetInt32(out int n)?n:null;
        if(code==0)return;
        string message=result.TryGetProperty("message",out var m)?m.ToString():"";
        string reason=message.Contains("sequence=0",StringComparison.OrdinalIgnoreCase)?"QQ 拒绝发送（sequence=0）":code==-32001?"本地发送规则拒绝":"QQ 接口返回失败";
        throw new QqDeliveryException(action,code,reason);
    }
    async Task<string[]> Download(string url,CancellationToken token)
    {
        var result=await RunArchive("post",url,"",1,token);
        if(!result.Ok)throw new DownloadFailure(result.Text);
        return result.Posts.SelectMany(p=>p.Files).ToArray();
    }
    public sealed record MediaReply(bool Forward,object[] Content);
    public static MediaReply BuildMediaReply(string[] files,string[] errors,long bot)
    {
        bool Video(string path)=>new[]{".mp4",".webm",".mov"}.Contains(Path.GetExtension(path).ToLowerInvariant());
        object Segment(string path)=>new {type=Video(path)?"video":"image",data=new {file=new Uri(Path.GetFullPath(path)).AbsoluteUri}};
        object Node(object[] content)=>new {type="node",data=new {name="媒体下载",nickname="媒体下载",uin=bot.ToString(),content}};
        var content=new List<object>();
        // QQ videos may not share a normal message with other media. A forward card
        // holds them in separate nodes while remaining ONE visible outer message.
        bool forward=files.Any(Video)&&(files.Length>1||errors.Length>0);
        if(errors.Length>0)
        {
            object text=new {type="text",data=new {text=string.Join("\n",errors)}};
            content.Add(forward?Node(new[]{text}):text);
        }
        foreach(string path in files)content.Add(forward?Node(new[]{Segment(path)}):Segment(path));
        return new(forward,content.ToArray());
    }
    Task SendText(Job job,string text)=>Send(job,new[]{new{type="text",data=new{text}}});
    async Task Send(Job job,object message,bool forward=false)
    {
        stop.Token.ThrowIfCancellationRequested();if(!Configuration.Enabled)return;
        async Task Action()
        {
            string action=forward?(job.Group>0?"send_group_forward_msg":"send_private_forward_msg"):(job.Group>0?"send_group_msg":"send_private_msg");
            object parameters=forward
                ?(job.Group>0?new {group_id=job.Group,messages=message}:new {user_id=job.User,messages=message})
                :(job.Group>0?new {group_id=job.Group,message}:new {user_id=job.User,message});
            try
            {
                var result=await job.Client.CallActionRawAsync(action,parameters,60);
                ValidateQqReply(result,action);
                Note($"QQ 回传成功：{action}，会话 {job.Group}/{job.User}。");
            }
            catch(Exception ex)when(ex is not QqDeliveryException && ex is not OperationCanceledException)
            {throw new QqDeliveryException(action,null,ex is TimeoutException?"QQ 回传超时":"QQ 连接或发送异常");}
        }
        if(job.Group>0)await QqIngressPipeline.ForActivity(ChatActivity).SendExtensionResponse(job.Group,Action);else await Action();
    }
    protected override async Task OnDestroy()
    {
        destroyed=true;route?.Dispose();queue.Writer.TryComplete();stop.Cancel();
        if(worker!=null)await worker;if(cookieTask!=null)await cookieTask;if(notificationTask!=null)await notificationTask;stop.Dispose();
    }
    static void SelfTest()
    {
        void Check(bool ok){if(!ok)throw new InvalidOperationException("QQ链接下载入口自检失败");}
        string[] Parse(string s)=>XLinks.Extract(new OneBotMessageEvent{RawMessage=s});
        Check(Parse("看看 https://x.com/example/status/123456/photo/1?x=1").Single()=="https://x.com/i/status/123456");
        Check(Parse("https://twitter.com/a/status/123 https://x.com/a/status/123").Length==1);
        Check(Parse("https://x.com.evil/a/status/123").Length==0);
        Check(Parse("https://example.com/x.com/a/status/123").Length==0);
        Check(Parse("https://x.com/a/status/123abc").Length==0);
        Check(Parse("https://x.com/a").Length==0);
        Check(Parse("https://mobile.twitter.com/a/status/123").Length==1);
        using var json=JsonDocument.Parse("[{\"type\":\"json\",\"data\":{\"data\":\"{\\\"url\\\":\\\"https://x.com/a/status/123\\\"}\"}}]");
        Check(XLinks.Extract(new OneBotMessageEvent{Message=json.RootElement.Clone()}).Length==1);
        Check(XLinks.ContainsId("100,200",100));
    }
}
