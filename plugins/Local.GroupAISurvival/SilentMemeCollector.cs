using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using QQSuite.MemePack;

namespace Local.GroupAISurvival;

// Background I/O only: intentionally no model, interactor, chat bot or send client.
public sealed class SilentMemeCollector
{
    readonly Func<SurvivalConfig> config;
    readonly Action<string> log;
    readonly object gate=new();
    readonly Queue<(long User,MemeAsset Asset)> focus=new(),ordinary=new();
    readonly Dictionary<string,long> seen=new();
    readonly Dictionary<long,Queue<long>> counts=new();
    readonly SemaphoreSlim signal=new(0);
    readonly CancellationTokenSource stop=new();
    readonly Task worker;
    readonly Action<MemeAsset,byte[]>? observed;
    static readonly HttpClient Http=new(new HttpClientHandler {AllowAutoRedirect=false,AutomaticDecompression=DecompressionMethods.All}) {Timeout=TimeSpan.FromSeconds(20)};
    public SilentMemeCollector(Func<SurvivalConfig> config,Action<string> log,Action<MemeAsset,byte[]>? observed=null)
    {this.config=config;this.log=log;this.observed=observed;worker=Task.Run(Work);}
    public static bool Focused(SurvivalConfig c,long user)=>
        (c.FocusUsers??"").Split(new[]{',','，',' ',';','；','\n','\r'},StringSplitOptions.RemoveEmptyEntries).Any(s=>long.TryParse(s,out var id)&&id==user);
    public static bool Roll(int percent,double value)=>value<Math.Clamp(percent,0,100)/100d;
    public static bool AllowedUrl(string value)
    {
        if(!Uri.TryCreate(value,UriKind.Absolute,out var uri) || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length>0 || uri.IsLoopback) return false;
        string host=uri.DnsSafeHost.ToLowerInvariant();
        return new[]{"qpic.cn","qq.com","gtimg.cn","gtimg.com"}.Any(d=>host==d||host.EndsWith("."+d,StringComparison.Ordinal));
    }
    public static string? ExistingHint(MemeAsset a)
    {
        var e=MemeStore.Load().FirstOrDefault(e=>a.EmojiId.Length>0 && e.EmojiId==a.EmojiId && e.EmojiPackageId==a.PackageId
            || a.Url.Length>0 && e.Source==a.Url);
        return e!=null && e.Description.Length>0 && e.Description!="未标注"?EmotionParts.Clean(e.Description):null;
    }
    public void Enqueue(long user,MemeAsset asset)
    {
        var c=config();if(!c.Enabled || !c.SilentCollect)return;
        if(!AllowedUrl(asset.Url)){log($"用户 {user}：跳过收藏，缺少可用 QQ 原图地址");return;}
        bool priority=Focused(c,user);
        int chance=priority?c.FocusCollectPercent:c.CollectPercent;
        if(!Roll(chance,Random.Shared.NextDouble())){log($"用户 {user}：未命中 {(priority?"关注":"普通")}采样 {chance}%");return;}
        lock(gate)
        {
            long now=Environment.TickCount64;
            foreach(var key in seen.Keys.Where(k=>now-seen[k]>3600000).ToArray())seen.Remove(key);
            if(seen.ContainsKey(asset.Url)){log($"用户 {user}：本小时已处理同一图片源，跳过");return;}
            if(seen.Count>=1024 || focus.Count+ordinary.Count>=32 || !priority && ordinary.Count>=24){log($"用户 {user}：收藏队列或去重缓存已满，跳过");return;}
            if(!counts.TryGetValue(user,out var quota)) counts[user]=quota=new();
            while(quota.Count>0 && now-quota.Peek()>3600000)quota.Dequeue();
            if(quota.Count>=Math.Clamp(priority?c.FocusCollectPerHour:c.CollectPerHour,0,200)){log($"用户 {user}：每小时成功收藏额度已满，跳过");return;}
            if(counts.Count>512)counts.Remove(counts.Keys.First());
            seen[asset.Url]=now;
            (priority?focus:ordinary).Enqueue((user,asset));signal.Release();
            log($"用户 {user}：命中采样，进入 {(priority?"关注":"普通")}后台队列；当前 {focus.Count+ordinary.Count} 项");
        }
    }
    async Task<byte[]> Download(string url,int maxBytes,CancellationToken token)
    {
        for(int hop=0;hop<4;hop++)
        {
            if(!AllowedUrl(url))throw new IOException("只接收 QQ 图片源");
            using var response=await Http.GetAsync(url,HttpCompletionOption.ResponseHeadersRead,token);
            if((int)response.StatusCode>=300 && (int)response.StatusCode<400 && response.Headers.Location!=null)
            {url=new Uri(new Uri(url),response.Headers.Location).AbsoluteUri;continue;}
            response.EnsureSuccessStatusCode();
            if(response.Content.Headers.ContentLength>maxBytes)throw new IOException("图片超过收藏大小上限");
            using var source=await response.Content.ReadAsStreamAsync(token);
            using var target=new MemoryStream();byte[] buffer=new byte[16384];int n;
            while((n=await source.ReadAsync(buffer.AsMemory(),token))>0)
            {if(target.Length+n>maxBytes)throw new IOException("图片超过收藏大小上限");target.Write(buffer,0,n);}
            return target.ToArray();
        }
        throw new IOException("图片重定向过多");
    }
    public static bool ImageHeader(byte[] b)=>b.Length>=12 &&
        (b[0]==0x89 && b[1]==0x50 && b[2]==0x4e && b[3]==0x47 || b[0]==0xff && b[1]==0xd8 ||
         b[0]==0x47 && b[1]==0x49 && b[2]==0x46 || b[0]==0x52 && b[1]==0x49 && b[2]==0x46 && b[3]==0x46 && b[8]==0x57 && b[9]==0x45 && b[10]==0x42 && b[11]==0x50);
    async Task Work()
    {
        try
        {
            while(!stop.IsCancellationRequested)
            {
                await signal.WaitAsync(stop.Token);
                (long User,MemeAsset Asset) job;
                lock(gate) {if(focus.Count>0)job=focus.Dequeue();else if(ordinary.Count>0)job=ordinary.Dequeue();else continue;}
                try
                {
                    var c=config();if(!c.Enabled || !c.SilentCollect)continue;
                    bool priority=Focused(c,job.User);
                    lock(gate)
                    {
                        if(!counts.TryGetValue(job.User,out var quota))counts[job.User]=quota=new();
                        long now=Environment.TickCount64;while(quota.Count>0 && now-quota.Peek()>3600000)quota.Dequeue();
                        if(quota.Count>=Math.Clamp(priority?c.FocusCollectPerHour:c.CollectPerHour,0,200))continue;
                    }
                    if(c.CollectionLimit>0 && MemeStore.Load().Count>=c.CollectionLimit){log($"用户 {job.User}：共享库存已满，跳过");continue;}
                    var a=job.Asset;byte[] bytes=await Download(a.Url,Math.Clamp(c.CollectionMaxMb,1,16)*1024*1024,stop.Token);
                    if(!ImageHeader(bytes)){log($"用户 {job.User}：原图格式未通过检查，跳过");continue;}
                    observed?.Invoke(a,bytes);
                    string description=a.Summary is "" or "[动画表情]" or "[表情]"?"未标注":"QQ标题："+EmotionParts.Clean(a.Summary);
                    var entry=new MemeEntry {Id=MemeStore.Fingerprint(bytes),Description=description,Source=a.Url,
                        AddedAt=DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),EmojiId=a.EmojiId,EmojiPackageId=a.PackageId,EmojiKey=a.Key,Summary=EmotionParts.Clean(a.Summary)};
                    if(MemeStore.TryAddSilent(entry,bytes,Math.Clamp(c.CollectionLimit,1,5000)))
                    {
                        lock(gate) {if(!counts.TryGetValue(job.User,out var quota))counts[job.User]=quota=new();quota.Enqueue(Environment.TickCount64);}
                        log($"已入库 {entry.Id}，来源用户 {job.User}，{(priority?"高度关注":"普通采样")}；未调用模型、未通知聊天");
                    }
                    else log($"用户 {job.User}：内容重复或库存已满，未新增");
                }
                catch(OperationCanceledException) when(stop.IsCancellationRequested) {break;}
                catch(Exception ex) {log($"用户 {job.User} 本次收藏跳过："+(ex is IOException?ex.Message:ex.GetType().Name));}
            }
        }
        catch(OperationCanceledException) { }
    }
    public async Task Stop()
    {
        stop.Cancel();
        await worker.WaitAsync(TimeSpan.FromSeconds(3));
        stop.Dispose();signal.Dispose();
    }
}
