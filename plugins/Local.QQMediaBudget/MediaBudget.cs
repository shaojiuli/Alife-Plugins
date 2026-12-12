using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Alife.Framework;
using QQSuite.Core;
namespace Local.QQMediaBudget;
public sealed class MediaConfig
{
    [DisplayName("启用媒体节流")] public bool Enabled { get; set; } = true;
    [DisplayName("收到图片先本地有损压缩")] public bool CompressionEnabled { get; set; } = true;
    [DisplayName("压缩图片长边上限")] public int CompressionEdge { get; set; } = 1280;
    [DisplayName("JPEG质量(1-95)")] public int JpegQuality { get; set; } = 70;
    [DisplayName("压缩后目标大小(KB)")] public int CompressedMaxKb { get; set; } = 400;
    [DisplayName("原图下载上限(MB)")] public int SourceMaxMb { get; set; } = 20;
    [DisplayName("原图解码上限(百万像素)")] public int SourceMaxMegapixels { get; set; } = 60;
    [DisplayName("单条最多图片数")] public int MaxImages { get; set; } = 2;
    [DisplayName("每张图片最大MB")] public int MaxImageMb { get; set; } = 4;
    [DisplayName("每张图片最大像素(百万)")] public int MaxMegapixels { get; set; } = 4;
    [DisplayName("图片最大长宽比")] public int MaxAspectRatio { get; set; } = 5;
    [DisplayName("允许大小或尺寸未知的图片")]
    [Description("默认关闭。协议端缺少尺寸或文件大小时，只留图片占位，不下载、不交给模型。")]
    public bool AllowUnknownImage { get; set; } = false;
    [DisplayName("会话图片限流窗口(秒)")] public int WindowSeconds { get; set; } = 30;
    [DisplayName("窗口内最多图片数")] public int WindowImages { get; set; } = 2;
    [DisplayName("仅有拦截媒体时不唤醒")] public bool QuietBlockedMedia { get; set; } = true;
    [DisplayName("最大文字长度")] public int MaxTextChars { get; set; } = 3000;
    [DisplayName("文件仅保留名称与大小")] public bool MetadataOnlyFiles { get; set; } = true;
    [DisplayName("不自动展开合并转发")] public bool BlockForwards { get; set; } = true;
}
[Module("QQ 媒体节流", "在QQ消息转换前限制图片、文件和合并转发；超限只留短占位，不把路径或链接交给模型。", defaultCategory: "QQ 独立扩展")]
public sealed class MediaBudget : ChatBehaviour, IConfigurable<MediaConfig>
{
    public MediaConfig Configuration { get; set; } = new();
    private IDisposable? lease;
    private readonly object gate = new();
    private readonly Dictionary<(long Group,long Peer),Queue<DateTime>> windows = new();
    static readonly Regex Cq = new(@"\[CQ:(?<type>\w+)(?<data>[^\]]*)\]",RegexOptions.Compiled);
    static string Field(string raw,string name) { var m=Regex.Match(raw,@"(?:,)(?:"+name+@")=(?<v>[^,\]]*)");return m.Success?m.Groups["v"].Value:""; }
    static long Number(string raw,string name) => long.TryParse(Field(raw,name),out var n)?n:0;
    static string Safe(string value) => value.Replace("\r"," ").Replace("\n"," ").Replace("[","(").Replace("]",")");
    public string Filter(QqIngressContext ctx,string text)
    {
        if(!Configuration.Enabled) return text;
        int cap=Math.Clamp(Configuration.MaxTextChars,100,50000);
        if(ctx.Final) return text.Length > cap ? text[..cap]+"\n[超长内容已省略]" : text;
        int imageCount=0;
        // Bound raw text before expensive parsing, without leaving a partial CQ token.
        if(text.Length > cap*4) { int cut=cap*4;int open=text.LastIndexOf("[CQ:",cut,StringComparison.Ordinal);if(open>=0 && text.IndexOf(']',open)>=cut)cut=open;text=text[..cut]+"[长消息余下部分未读取]"; }
        string filtered = Cq.Replace(text,m=> {
            string type=m.Groups["type"].Value,raw=m.Value;
            if(type=="file" && Configuration.MetadataOnlyFiles)
            {
                string name=Field(raw,"name|file_name");if(name.Length>100)name=name[..100];
                return "[文件："+Safe(name)+"；大小："+Number(raw,"file_size|size")+" 字节；未下载未读取]";
            }
            if(type=="forward" && Configuration.BlockForwards) return "[合并转发未展开]";
            if(type!="image")return raw;
            imageCount++;
            if(imageCount>Math.Clamp(Configuration.MaxImages,0,20))return "[图片超出单条数量限制，未读取]";
            if(Configuration.CompressionEnabled)
            {
                // Do not fetch more media after the current conversation has exhausted its budget.
                if(ctx.Live && BurstFull(ctx)) return "[图片超出会话频率限制，未读取]";
                raw = ImageCompressor.Prepare(raw,Configuration,ctx,ctx.Live?QqIngressPipeline.ForActivity(ChatActivity):null) ?? "";
                if(raw.Length==0) return "[图片压缩失败或原图超过安全上限，未读取]";
            }
            long size=Number(raw,"file_size|size"),w=Number(raw,"width"),h=Number(raw,"height");
            if(!Configuration.AllowUnknownImage && (size<=0||w<=0||h<=0))return "[图片大小或尺寸未知，未读取]";
            if(size>Math.Clamp(Configuration.MaxImageMb,1,32)*1024L*1024L || w>0&&h>0&&((double)w*h>Math.Clamp(Configuration.MaxMegapixels,1,64)*1000000d || (double)Math.Max(w,h)/Math.Min(w,h)>Math.Clamp(Configuration.MaxAspectRatio,1,50)))return "[图片过大或过长，未读取]";
            if(ctx.Live)
            {
                var key=(ctx.GroupId,ctx.GroupId==0?ctx.UserId:0L);
                lock(gate)
                {
                    if(windows.Count>256)windows.Clear();
                    if(!windows.TryGetValue(key,out var queue)) windows[key]=queue=new();
                    DateTime now=DateTime.UtcNow;while(queue.Count>0&&(now-queue.Peek()).TotalSeconds>Math.Clamp(Configuration.WindowSeconds,1,600))queue.Dequeue();
                    if(queue.Count>=Math.Clamp(Configuration.WindowImages,0,30))return "[图片超出会话频率限制，未读取]";
                    queue.Enqueue(now);
                }
            }
            return raw;
        });
        if(ctx.Live && Configuration.QuietBlockedMedia && filtered != text)
        {
            // Drop media-only notifications before QQ conversion/AI wake; preserve mixed text.
            string remaining = Regex.Replace(filtered, @"\[(?:图片[^\]]*未读取|文件：[^\]]*未下载未读取|合并转发未展开)\]", "");
            remaining = Regex.Replace(remaining, @"\[CQ:(?:at|reply)[^\]]*\]", "");
            if(string.IsNullOrWhiteSpace(remaining)) return "";
        }
        return filtered;
    }
    private bool BurstFull(QqIngressContext ctx)
    {
        var key=(ctx.GroupId,ctx.GroupId==0?ctx.UserId:0L);
        lock(gate)
        {
            if(!windows.TryGetValue(key,out var queue)) return Math.Clamp(Configuration.WindowImages,0,30)==0;
            DateTime now=DateTime.UtcNow;
            while(queue.Count>0&&(now-queue.Peek()).TotalSeconds>Math.Clamp(Configuration.WindowSeconds,1,600))queue.Dequeue();
            return queue.Count>=Math.Clamp(Configuration.WindowImages,0,30);
        }
    }
    protected override Task OnAwake()
    {
        var test=new MediaBudget().Filter(new(0,1,1,false,false),"[CQ:image,file=x,url=https://example.invalid/a]");
        if(test.Contains("https://")||test.Contains("[CQ:image"))throw new InvalidOperationException("Media policy self-test failed");
        lease=QqIngressPipeline.ForActivity(ChatActivity).Register("Local.QQMediaBudget",20,Filter);
        return Task.CompletedTask;
    }
    protected override Task OnDestroy() { lease?.Dispose();lock(gate)windows.Clear();return Task.CompletedTask; }
}
