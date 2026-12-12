using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Alife.Foundation;
using QQSuite.Core;

namespace Local.QQLinkDownloader;
public sealed record PushCommand(string Action,string Author="",int Index=1);
public sealed class ArchivePost
{
    public string Id {get;set;}="";
    public string Author {get;set;}="";
    public string Date {get;set;}="";
    public string Text {get;set;}="";
    public string Url {get;set;}="";
    public string[] Files {get;set;}=Array.Empty<string>();
    public string Archive {get;set;}="";
    [JsonPropertyName("media_types")] public Dictionary<string,int> MediaTypes {get;set;}=new();
}
public sealed class ArchiveResult
{
    public bool Ok {get;set;}
    public string Text {get;set;}="";
    public ArchivePost[] Posts {get;set;}=Array.Empty<ArchivePost>();
    public CookieHealth? Cookie {get;set;}
    public string DeliveryId {get;set;}="";
    public string DeliveryUrl {get;set;}="";
}
public sealed partial class LinkDownloader
{
    public static PushCommand? ParseCommand(string text)
    {
        text=Regex.Replace(text,@"\[CQ:at,[^\]]+\]","").Trim();
        if(!Regex.IsMatch(text,@"^[/／]推(?=$|\s)"))return null;
        if(Regex.IsMatch(text,@"^[/／]推\s*$"))return new("help");
        var m=Regex.Match(text,@"^[/／]推\s+@?(?<author>[A-Za-z0-9_]{1,15})(?:\s+(?<list>列表)\s*(?<page>[0-9]+)?|\s+(?<random>随机)|\s+(?<download_all>一口气全下载)|\s+(?<index>[0-9]+))?\s*$");
        if(!m.Success)return new("invalid");
        if(m.Groups["random"].Success)return new("random",m.Groups["author"].Value.ToLowerInvariant());
        if(m.Groups["download_all"].Success)return new("download_all",m.Groups["author"].Value.ToLowerInvariant());
        if(m.Groups["list"].Success)
        {
            if(m.Groups["page"].Success && (!int.TryParse(m.Groups["page"].Value,out int n)||n<1||n>2000))return new("invalid");
            return new("list",m.Groups["author"].Value.ToLowerInvariant(),m.Groups["page"].Success?int.Parse(m.Groups["page"].Value):1);
        }
        if(m.Groups["index"].Success && (!int.TryParse(m.Groups["index"].Value,out int k)||k<1||k>10000))return new("invalid");
        return new("author",m.Groups["author"].Value.ToLowerInvariant(),m.Groups["index"].Success?int.Parse(m.Groups["index"].Value):0);
    }
    static string ReadCommandText(OneBotMessageEvent ev)
    {
        if(ev.Message is JsonElement a && a.ValueKind==JsonValueKind.Array)
        {
            var b=new StringBuilder();
            foreach(var part in a.EnumerateArray())
                if(part.TryGetProperty("type",out var t)&&t.GetString()=="text"&&part.TryGetProperty("data",out var d)&&d.TryGetProperty("text",out var s))b.Append(s.GetString());
            if(b.Length>0)return b.ToString();
        }
        return ev.RawMessage??"";
    }
    public const string DefaultHelpTemplate="/推 @作者 2：下载最新第2个作品（省略数字取第1个）\n/推 @作者 随机：随机下载一个媒体作品\n/推 @作者 列表2：第{第二页起}—{第二页止}条（每页{每页条数}条，省略页码取第1页）\n序号按媒体作品发布时间倒序，列表显示平台总推文数和本地索引作品数。链接也可直接发送。{发送方式}\n解压密码：{解压密码}";
    public static string RenderHelp(DownloadConfig c)
    {
        string template=string.IsNullOrWhiteSpace(c.HelpTemplate)?DefaultHelpTemplate:c.HelpTemplate;
        int size=Math.Clamp(c.PageSize,1,20);
        return Regex.Replace(template,@"\{(第二页起|第二页止|每页条数|打包阈值|解压密码|发送方式)\}",m=>m.Groups[1].Value switch
        {
            "第二页起"=>(size+1).ToString(),"第二页止"=>(size*2).ToString(),"每页条数"=>size.ToString(),
            "打包阈值"=>Math.Clamp(c.ZipThreshold,2,30).ToString(),
            "发送方式"=>c.UseZipArchives?$"媒体≥{Math.Clamp(c.ZipThreshold,2,30)}个时发ZIP。":$"媒体≥{Math.Clamp(c.ForwardThreshold,2,30)}个时合并聊天记录转发。",
            "解压密码"=>!c.UseZipArchives?"未启用ZIP":c.EncryptArchives?c.ArchivePassword:"未启用",_=>m.Value
        });
    }
    string HelpText()=>RenderHelp(Configuration);

    async Task ProcessArchiveJob(Job item)
    {
        if(item.Command?.Action=="help"){await SendText(item,HelpText());return;}
        if(item.Command?.Action=="invalid"){await SendText(item,"命令格式不正确。发送 /推 查看用法；作品序号、列表页码从1开始。");return;}
        var posts=new List<ArchivePost>();var notices=new List<string>();
        var health=ReadCookieHealth();
        if(health.Status is "expired" or "invalid")notices.Add(health.Message+" 本地已归档内容仍可使用。");
        if(item.Command!=null)
        {
            var c=item.Command;
            string scope=$"{item.Client.BotId}:{(item.Group>0?"group":"private")}:{(item.Group>0?item.Group:item.User)}";
            var r=await RunArchive(c.Action,"",c.Author,c.Index,stop.Token,scope:scope);
            if(!r.Ok)throw new DownloadFailure(r.Text);
            if(!string.IsNullOrEmpty(r.Text))notices.Add(r.Text);
            posts.AddRange(r.Posts);
        }
        else foreach(string url in item.Urls)
        {
            var r=await RunArchive("post",url,"",1,stop.Token);
            if(!string.IsNullOrEmpty(r.Text))notices.Add(r.Text);
            if(r.Ok)posts.AddRange(r.Posts);
        }
        if(posts.Count==0){await SendText(item,string.Join("\n",notices));return;}
        await DeliverPosts(item,posts,notices);
    }
    async Task DeliverPosts(Job item,List<ArchivePost> posts,List<string> notices)
    {
        foreach(var post in posts)Note($"归档已就绪：@{post.Author} 帖子 {post.Id}，{post.Files.Length} 个媒体。");
        if(!Configuration.ReturnMedia){await SendText(item,"推特文案、链接和媒体已归档到本地。"+(notices.Count>0?"\n"+string.Join("\n",notices):""));return;}
        // One source message yields one outer QQ response. If any post needs a ZIP,
        // pack the entire response once, including other posts, instead of splitting.
        if(ShouldPack(posts.ToArray(),Configuration.UseZipArchives,Configuration.ZipThreshold))
        {
            string path;
            if(posts.Count==1&&!string.IsNullOrEmpty(posts[0].Archive))path=posts[0].Archive;
            else
            {
                var bundle=await RunArchive("bundle","","",1,stop.Token,posts);
                if(!bundle.Ok||bundle.Posts.Length==0)throw new DownloadFailure(bundle.Text);
                path=bundle.Posts[0].Archive;
            }
            await UploadZip(item,path,posts.Count);
            return;
        }
        var reply=BuildArchiveReply(posts.ToArray(),notices.ToArray(),item.Client.BotId,Configuration.ForwardThreshold);
        try
        {
            await Send(item,reply.Content,reply.Forward);
            Note($"已合并回传文案和媒体至会话 {item.Group}/{item.User}，{posts.Count} 个作品，共一条消息。");
        }
        catch(QqDeliveryException ex)when(ex.ReturnCode.HasValue&&posts.Sum(p=>p.Files.Length)>0)
        {
            Note($"常规回传被拒（{ex.Action}，retcode={ex.ReturnCode}），尝试在合并转发中改用纯媒体压缩包。");
            bool usePassword=!string.IsNullOrEmpty(Configuration.ArchivePassword);
            var bundle=await RunArchive("bundle","","",1,stop.Token,posts,encryptOverride:usePassword,mediaOnly:true);
            if(!bundle.Ok||bundle.Posts.Length==0)throw;
            string note=usePassword
                ?$"原媒体直接发送被 QQ 拦截，已将纯媒体打包为加密压缩包附在转发消息中（解压密码：{Configuration.ArchivePassword}）。"
                :"原媒体直接发送被 QQ 拦截，已将纯媒体打包为压缩包附在转发消息中。";
            var zipReply=BuildArchiveReply(posts.ToArray(),notices.Append(note).ToArray(),item.Client.BotId,Configuration.ForwardThreshold,includeMedia:false,zipPath:bundle.Posts[0].Archive);
            await Send(item,zipReply.Content,zipReply.Forward);
            Note($"已通过合并转发回传文案和纯媒体压缩包至会话 {item.Group}/{item.User}。");
        }
    }
    async Task UploadZip(Job item,string path,int count)
    {
        stop.Token.ThrowIfCancellationRequested();if(!Configuration.Enabled)return;
        try
        {
            if(item.Group>0)await item.Client.UploadGroupFile(item.Group,path,Path.GetFileName(path));
            else await item.Client.UploadPrivateFile(item.User,path,Path.GetFileName(path));
        }
        catch(Exception ex)when(ex is not OperationCanceledException)
        {throw new QqDeliveryException(item.Group>0?"upload_group_file":"upload_private_file",null,"QQ 文件回传失败");}
        Note($"已回传一个归档压缩包至会话 {item.Group}/{item.User}，包含 {count} 个作品。");
    }
    public static bool ShouldPack(ArchivePost[] posts,bool enabled,int threshold)=>enabled&&posts.Sum(p=>p.Files.Length)>=Math.Clamp(threshold,2,30);
    public static MediaReply BuildArchiveReply(ArchivePost[] posts,string[] notices,long bot,int threshold=2,bool includeMedia=true,string? zipPath=null)
    {
        bool Video(string path)=>new[]{".mp4",".webm",".mov"}.Contains(Path.GetExtension(path).ToLowerInvariant());
        bool hasZip=!string.IsNullOrEmpty(zipPath);
        bool forward=!includeMedia||hasZip||posts.Sum(p=>p.Files.Length)>=Math.Clamp(threshold,2,30)||posts.SelectMany(p=>p.Files).Any(Video);
        object Node(object[] content)=>new {type="node",data=new {name="推特归档",nickname="推特归档",uin=bot.ToString(),content}};
        var parts=new List<object>();
        foreach(string note in notices)
        {
            object text=new{type="text",data=new{text=note+"\n"}};
            parts.Add(forward?Node(new[]{text}):text);
        }
        foreach(var p in posts)
        {
            string date=DateTimeOffset.TryParse(p.Date,out var d)?d.ToString("yy年MM月dd日HH时"):"";
            string counts=string.Join(" · ",new[]{("image","图片"),("gif","动图"),("video","视频"),("unknown","待分类")}.Where(k=>p.MediaTypes.GetValueOrDefault(k.Item1)>0).Select(k=>k.Item2+p.MediaTypes[k.Item1]));
            object caption=new{type="text",data=new{text=$"@{p.Author} {date}\n"+(counts.Length>0?counts+"\n":"")+$"{p.Text}\n{p.Url}\n"}};
            parts.Add(forward?Node(new[]{caption}):caption);
            if(!includeMedia)continue;
            foreach(string file in p.Files)
            {
                object segment=new {type=Video(file)?"video":"image",data=new {file=new Uri(Path.GetFullPath(file)).AbsoluteUri}};
                parts.Add(forward?Node(new[]{segment}):segment);
            }
        }
        if(hasZip)
        {
            object fileSeg=new {type="file",data=new {file=new Uri(Path.GetFullPath(zipPath!)).AbsoluteUri,name=Path.GetFileName(zipPath!)}};
            parts.Add(Node(new[]{fileSeg}));
        }
        return new(forward,parts.ToArray());
    }
    async Task<ArchiveResult> RunArchive(string action,string url,string author,int index,CancellationToken token,List<ArchivePost>? posts=null,string scope="",bool? encryptOverride=null,bool mediaOnly=false)
    {
        string py=string.IsNullOrWhiteSpace(Configuration.PythonPath)?Path.GetFullPath(Path.Combine(AlifePath.StorageFolderPath,"..","Runtime","Python312","python.exe")):Configuration.PythonPath;
        var request=new{action,url,author,index,scope,archive_root=Configuration.ArchiveRoot,cookies=Configuration.CookiesFile,
            notification_group=Configuration.NotificationGroup,notification_authors=Configuration.NotificationAuthors,
            notification_pages=Math.Clamp(Configuration.NotificationPages,1,10),
            proxy=Configuration.Proxy,max_file_mb=Math.Clamp(Configuration.MaxFileMb,1,1024),max_total_mb=Math.Clamp(Configuration.MaxTotalMb,1,2048),
            zip_enabled=Configuration.UseZipArchives,zip_threshold=Math.Clamp(Configuration.ZipThreshold,2,30),encrypt=encryptOverride??Configuration.EncryptArchives,password=Configuration.ArchivePassword,media_only=mediaOnly,preview_length=Math.Clamp(Configuration.PreviewLength,1,200),page_size=Math.Clamp(Configuration.PageSize,1,20),index_ttl=Math.Clamp(Configuration.IndexTtl,0,86400),index_limit=Math.Clamp(Configuration.IndexLimit,10,10000),legacy_root=root,posts};
        var start=new ProcessStartInfo(py){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
        start.ArgumentList.Add("-I");start.ArgumentList.Add(Path.Combine(pluginDir,"archive_backend.py"));
        using var process=Process.Start(start)??throw new DownloadFailure("无法启动本地归档程序。");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
        // Password goes over stdin, never command-line arguments or a settings temp file.
        await process.StandardInput.WriteAsync(JsonSerializer.Serialize(request));process.StandardInput.Close();
        int timeoutSeconds=action=="download_all"?Math.Max(Configuration.TimeoutSeconds,3600):Math.Clamp(Configuration.TimeoutSeconds,10,900);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try{await process.WaitForExitAsync(deadline.Token);}
        catch(OperationCanceledException)when(!token.IsCancellationRequested){throw new DownloadFailure("获取推特内容超时，已保留本地归档。可稍后重试。");}
        finally{if(!process.HasExited)try{process.Kill(true);}catch{}}
        await stderr; // Drain, but never log raw network errors or session information.
        if(process.ExitCode!=0)throw new DownloadFailure("本地归档程序未正常完成，请检查插件依赖和目录权限。");
        return JsonSerializer.Deserialize<ArchiveResult>(await stdout,new JsonSerializerOptions{PropertyNameCaseInsensitive=true})??throw new DownloadFailure("归档程序返回格式异常。");
    }
    public async Task<string> GetArchiveStatus()=> (await RunArchive("stats","","",1,DestroyCancellationToken)).Text;
}
