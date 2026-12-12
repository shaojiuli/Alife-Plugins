using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using Alife.Foundation;
using Alife.Function.FunctionCaller;
using Microsoft.Win32;
using QQSuite.Core;
using QQSuite.MemePack;

namespace Local.GroupAISurvival;
public sealed partial class SurvivalGuide
{
    ImageLibrary? library;
    IDisposable? imageLease;
    object? observedModel;
    EventInfo? mediaEvent;
    Action<string[]>? mediaCallback;
    readonly HashSet<string> roundImages=new(),readImages=new();
    readonly Dictionary<string,string> pendingImageMemos=new();
    readonly ConcurrentDictionary<string,string> nativePaths=new();
    public string ImageLibraryStatus=>library?.Statistics()??"图片库尚未启动";
    public List<Dictionary<string,string>> RecentImages()=>library?.Recent()??new();
    public string? GetImagePreviewSrc(string hash)
    {
        string? pathOrUrl=library?.FindPreviewPathOrUrl(hash);
        if(string.IsNullOrEmpty(pathOrUrl))return null;
        if(pathOrUrl.StartsWith("http://",StringComparison.OrdinalIgnoreCase) || pathOrUrl.StartsWith("https://",StringComparison.OrdinalIgnoreCase))
            return pathOrUrl;
        try
        {
            var info=new FileInfo(pathOrUrl);
            if(!info.Exists || info.Length==0 || info.Length>6*1024*1024)return null;
            byte[] bytes=File.ReadAllBytes(pathOrUrl);
            string mime=DetectMime(bytes,pathOrUrl);
            return $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
        }
        catch { return null; }
    }
    static string DetectMime(byte[] bytes,string path)
    {
        if(bytes.Length>=4 && bytes[0]==0x89 && bytes[1]==0x50 && bytes[2]==0x4E && bytes[3]==0x47)return "image/png";
        if(bytes.Length>=3 && bytes[0]==0x47 && bytes[1]==0x49 && bytes[2]==0x46)return "image/gif";
        if(bytes.Length>=12 && bytes[0]=='R' && bytes[1]=='I' && bytes[2]=='F' && bytes[3]=='F' && bytes[8]=='W' && bytes[9]=='E' && bytes[10]=='B' && bytes[11]=='P')return "image/webp";
        string ext=Path.GetExtension(path).ToLowerInvariant();
        return ext switch {".png"=>"image/png",".gif"=>"image/gif",".webp"=>"image/webp",_=>"image/jpeg"};
    }
    public void OpenImageLibraryFolder()
    {if(library!=null)System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.GetDirectoryName(library.FilePath)!){UseShellExecute=true});}
    public void EditImageDescription(string hash,string description)
    {if(library?.Find(hash)==null)throw new InvalidOperationException("请选择已有图片");library.SaveDescription(hash,description,"手动修订");Note("[图片库] 已手动修订 "+hash[..12]);}
    public string? AutoDetectQqOriginalRoot() => DetectQqOriginalRoot(chat?.BotId ?? 0);
    public static string? DetectQqOriginalRoot(long botId)
    {
        var roots = new List<string>();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Tencent\QQNT");
            if (key?.GetValue("UserDataSavePath") is string regPath && !string.IsNullOrWhiteSpace(regPath))
            {
                roots.Add(regPath);
                roots.Add(Path.Combine(regPath, "Tencent Files"));
            }
        }
        catch { }

        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrWhiteSpace(docs))
            roots.Add(Path.Combine(docs, "Tencent Files"));

        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
            string root = drive.RootDirectory.FullName;
            roots.Add(Path.Combine(root, "Tencent Files"));
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root))
                {
                    string tf = Path.Combine(dir, "Tencent Files");
                    if (Directory.Exists(tf)) roots.Add(tf);
                    string qqTf = Path.Combine(dir, "QQ", "Tencent Files");
                    if (Directory.Exists(qqTf)) roots.Add(qqTf);
                }
            }
            catch { }
        }

        var candidates = new List<(string Path, bool MatchesBot, DateTime LastWrite)>();
        foreach (string baseDir in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(baseDir)) continue;
            try
            {
                foreach (string qqDir in Directory.EnumerateDirectories(baseDir))
                {
                    string name = Path.GetFileName(qqDir);
                    if (!long.TryParse(name, out long qq)) continue;
                    string pic = Path.Combine(qqDir, "nt_qq", "nt_data", "Pic");
                    if (!Directory.Exists(pic)) continue;
                    candidates.Add((pic, botId > 0 && qq == botId, Directory.GetLastWriteTimeUtc(pic)));
                }
            }
            catch { }
        }

        return candidates
            .OrderByDescending(c => c.MatchesBot)
            .ThenByDescending(c => c.LastWrite)
            .Select(c => c.Path)
            .FirstOrDefault();
    }
    async Task InitializeImageLibrary()
    {
        var functionCaller=await ChatActivity.Container.RequireInstance(typeof(XmlFunctionCaller),true) as XmlFunctionCaller
            ??throw new InvalidOperationException("图片库等待 XML 调用器");
        library=new ImageLibrary(Path.Combine(AlifePath.StorageFolderPath,Character.StorageKey,"GroupAISurvival","Images","images.db"));
        library.ResetPending();
        foreach(var entry in MemeStore.Load())
        {
            string path=MemeStore.FullPath(entry);
            if(!File.Exists(path) || new FileInfo(path).Length>16*1024*1024)continue;
            string description=entry.Description=="未标注"?"":entry.Description;
            string hash=library.Register(File.ReadAllBytes(path),"sticker",entry.Source,path,description,"旧表情库存");
            if(entry.EmojiId.Length>0)library.Alias("emoji",entry.EmojiPackageId+":"+entry.EmojiId,hash);
        }
        imageLease=QqIngressPipeline.ForActivity(ChatActivity).ManageImages(FilterOriginal,ReadLocalOriginal,PreparedOriginal,ImageScope);
        functionCaller.RegisterHandler(new XmlHandler(this){Description="图片库：首次实际看清图片后，可用 QImageMemo 保存本轮图片的简短客观描述。无网络请求，不向群聊发送消息。"},DocumentMode.Implicit,cancellationToken:DestroyCancellationToken);
        Note("[图片库] SQLite 已打开；"+library.Statistics());
    }
    static string Data(string raw)=>raw.StartsWith("[CQ:",StringComparison.Ordinal)?raw[(raw.IndexOf(',')+1)..^1]:raw;
    static string ImageSource(string raw)
    {string data=Data(raw),url=EmotionParts.Field(data,"url");return url.Length>0?url:EmotionParts.Field(data,"file");}
    bool ImageScope(QqIngressContext c)=>Configuration.ImageDatabase && Managed(c.GroupId) && c.Live && !c.Final &&
        (chat==null || c.UserId!=chat.BotId && !Ids(chat.Configuration.IgnoredSenders).Contains(c.UserId) && !Ids(chat.Configuration.IgnoredGroup).Contains(c.GroupId));
    byte[]? ReadLocalOriginal(QqIngressContext c,string raw)
    {
        if(!ImageScope(c))return null;
        try
        {
            string file=EmotionParts.Field(Data(raw),"file");
            if(Uri.TryCreate(file,UriKind.Absolute,out var u))file=Path.GetFileName(u.AbsolutePath);
            file=Path.GetFileName(file);
            var match=Regex.Match(file,@"^(?<md5>[a-fA-F0-9]{32})\.(?:jpg|jpeg|png|gif|webp)$");
            string root=Configuration.QqOriginalRoot;
            if(!match.Success || !Directory.Exists(root))return null;
            foreach(var month in Directory.GetDirectories(root).OrderByDescending(p=>p))
            {
                string path=Path.Combine(month,"Ori",file);
                if(!File.Exists(path) || new FileInfo(path).Length>32*1024*1024)continue;
                byte[] bytes=File.ReadAllBytes(path);
                if(!Convert.ToHexString(MD5.HashData(bytes)).Equals(match.Groups["md5"].Value,StringComparison.OrdinalIgnoreCase))continue;
                nativePaths[ImageSource(raw)]=path;return bytes;
            }
        }
        catch(IOException) { }
        return null;
    }
    string? FilterOriginal(QqIngressContext c,string raw,byte[]? bytes)
    {
        if(!ImageScope(c) || library==null)return null;
        try
        {
            string source=ImageSource(raw);
            string? hash;
            if(bytes==null)
            {
                hash=library.Resolve("source",source)??FindProtocolMd5(EmotionParts.Field(Data(raw),"file"));
                if(hash!=null)library.Alias("source",source,hash);
            }
            else {nativePaths.TryRemove(source,out string? local);hash=library.Register(bytes,"image",source,local??"");}
            if(hash==null)return null;
            bool repeat=library.Observe(hash,c.GroupId,c.UserId,c.MessageId);
            if(!repeat) {Note("[图片库] 首次/可重试原图 "+hash[..12]+"，正常压缩；未标成已识图");return null;}
            string description=library.Find(hash)!["description"];
            lock(gate)emotions.Add(c.GroupId,c.UserId,Now,new[]{description.Length>0?"重复图片的缓存描述（历史识别，仅供参考）："+EmotionParts.Clean(description,300):"重复图片；暂未保存内容描述，不再次识图"});
            if(Configuration.SilentCollect)collector?.Enqueue(c.UserId,new(source,"","","",""));
            Note("[图片库] 命中原图指纹 "+hash[..12]+(description.Length>0?"，复用描述":"，暂无描述")+"；按表情处理，不再次上传图片");
            return "";
        }
        catch(Exception ex) {Note("[图片库] 比对失败，保留原图片流程："+ex.GetType().Name);return null;}
    }
    void PreparedOriginal(QqIngressContext c,string raw,string path,byte[] compressed)
    {
        if(!ImageScope(c))return;
        try{library?.Prepared(ImageSource(raw),path,compressed);}
        catch(Exception ex){Note("[图片库] 压缩图关联失败，保留正常图片流程："+ex.GetType().Name);}
    }
    void ArchiveImage(MemeAsset a,byte[] bytes)
    {
        if(library==null || !Configuration.ImageDatabase)return;
        string description=a.Summary is "" or "[动画表情]" or "[表情]"?"":"QQ标题："+EmotionParts.Clean(a.Summary);
        string hash=library.Register(bytes,"sticker",a.Url,description:description,descriptionSource:"QQ标题");
        if(a.EmojiId.Length>0)library.Alias("emoji",a.PackageId+":"+a.EmojiId,hash);
    }
    string? DatabaseHint(MemeAsset asset)
    {
        if(library==null || !Configuration.ImageDatabase)return null;
        string? hash=asset.EmojiId.Length>0?library.Resolve("emoji",asset.PackageId+":"+asset.EmojiId):null;
        hash??=library.Resolve("source",asset.Url);
        hash??=FindProtocolMd5(asset.FileHint);
        string? description=hash==null?null:library.Find(hash)?["description"];
        return string.IsNullOrWhiteSpace(description)?null:description;
    }
    string? FindProtocolMd5(string file)
    {
        if(Uri.TryCreate(file,UriKind.Absolute,out var uri))file=uri.AbsolutePath;
        var match=Regex.Match(Path.GetFileName(file),@"^(?<id>[a-fA-F0-9]{32})(?:\.[a-zA-Z0-9]+)?$");
        return match.Success?library?.ResolveMd5(match.Groups["id"].Value):null;
    }
    void ObserveLanguageModel()
    {
        object? model=ChatBot.LanguageModel;
        if(ReferenceEquals(model,observedModel))return;
        if(mediaEvent!=null && mediaCallback!=null)mediaEvent.RemoveEventHandler(observedModel,mediaCallback);
        observedModel=model;mediaEvent=model?.GetType().GetEvent("ImagesUnderstood");
        mediaCallback=digests=>{
            lock(gate)
            {
                if(destroyed || library==null)return;
                foreach(string hash in library.ConfirmRead(digests,roundImages))
                {
                    readImages.Add(hash);
                    if(pendingImageMemos.TryGetValue(hash,out var description))library.SaveDescription(hash,description,"首次多模态回复");
                    Note("[图片库] 已确认成功多模态请求 "+hash[..12]+(pendingImageMemos.ContainsKey(hash)?"，保存内容描述":"，等待模型顺手保存描述"));
                }
            }
        };
        mediaEvent?.AddEventHandler(model,mediaCallback);
        if(mediaEvent==null)Note("[图片库] 当前语言模型未提供图片成功观测接口，自动识图确认暂不可用；现有描述仍可复用");
    }
    string PrepareImageRound(string text)
    {
        roundImages.Clear();readImages.Clear();pendingImageMemos.Clear();
        if(!Configuration.ImageDatabase || library==null)return "";
        foreach(string hash in library.PathsIn(text))roundImages.Add(hash);
        if(roundImages.Count==0)return "";
        var mappings=Regex.Matches(text,@"\[图片:\s*([^\]\r\n]+)\]").Select(m=>m.Groups[1].Value.Trim())
            .Select(path=>path+" → "+library.Resolve("path",path));
        return "\n[本轮图片库映射]\n"+string.Join("\n",mappings)+
            "\n仅当本轮已经实际看清对应图片时，在正常回复中顺手调用 <QImageMemo hash=\"对应完整指纹\" description=\"简短客观的画面内容、可见文字及表情用途；不确定就说明不确定\"/>。"+
            "不要额外请求看图或为了补标重新调用模型；不要把聊天调侃、人设台词或对群友的评价写成图片事实；不要向群里播报保存结果。未看清可不保存。";
    }
    [XmlFunction(FunctionMode.OneShot)]
    [Description("保存本轮已经实际看过的图片内容摘要；无网络请求、无群聊回复。只填映射中的完整指纹，不猜测看不清的内容。")]
    public void QImageMemo(string hash,string description)
    {
        lock(gate)
        {
            if(library==null || !roundImages.Contains(hash) || !Configuration.ImageDatabase)return;
            pendingImageMemos[hash]=EmotionParts.Clean(description,400);
            if(readImages.Contains(hash))
            {library.SaveDescription(hash,description,"首次多模态回复");Note("[图片库] 保存本轮内容描述 "+hash[..12]+"；无新增模型请求");}
        }
    }
    void FinishImageRound()
    {library?.Release(roundImages);roundImages.Clear();readImages.Clear();pendingImageMemos.Clear();}
    void CloseImageLibrary()
    {
        imageLease?.Dispose();
        if(mediaEvent!=null && mediaCallback!=null)mediaEvent.RemoveEventHandler(observedModel,mediaCallback);
        library?.ResetPending();library?.Dispose();library=null;
    }
}
