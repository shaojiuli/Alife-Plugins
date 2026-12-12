using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using QQSuite.Core;

namespace Local.QQLinkDownloader;
public sealed partial class LinkDownloader
{
    readonly SemaphoreSlim operationGate=new(1,1);
    Task? notificationTask;
    public string NotificationStatus {get;private set;}="等待通知检查";
    public static bool NotificationQuiet(DateTimeOffset now,bool enabled,string start,string end)
    {
        if(!enabled||!TimeSpan.TryParseExact(start,"hh\\:mm",System.Globalization.CultureInfo.InvariantCulture,out var from)
            ||!TimeSpan.TryParseExact(end,"hh\\:mm",System.Globalization.CultureInfo.InvariantCulture,out var to)
            ||from>=TimeSpan.FromDays(1)||to>=TimeSpan.FromDays(1)||from==to)return false;
        var time=now.ToOffset(TimeSpan.FromHours(8)).TimeOfDay;
        return from<to?time>=from&&time<to:time>=from||time<to;
    }
    bool InNotificationQuiet()=>NotificationQuiet(DateTimeOffset.UtcNow,Configuration.NotificationQuietEnabled,Configuration.NotificationQuietStart,Configuration.NotificationQuietEnd);
    public static bool NotificationCheckDue(DateTimeOffset now,string last,int seconds)
        =>!DateTimeOffset.TryParse(last,out var previous)||(now-previous).TotalSeconds>=Math.Clamp(seconds,60,86400);
    string LastNotificationCheck(){try{return File.ReadAllText(Path.Combine(root,"notification-check.txt"));}catch{return "";}}
    public async Task RefreshNotifications()
    {
        await operationGate.WaitAsync(stop.Token);
        try
        {
            // Persist attempts, including manual checks, so restarting cannot
            // bypass the configured interval or repeatedly retry a network error.
            await File.WriteAllTextAsync(Path.Combine(root,"notification-check.txt"),DateTimeOffset.UtcNow.ToString("o"),stop.Token);
            var health=ReadCookieHealth();
            if(health.Unusable){NotificationStatus=health.Message;throw new DownloadFailure(health.Message);}
            var r=await RunArchive("notification_poll","","",1,stop.Token);
            NotificationStatus=r.Text;
            if(!r.Ok)throw new DownloadFailure(r.Text);
        }
        finally{operationGate.Release();}
    }
    async Task NotificationLoop()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30),stop.Token);
            bool recovered=false;
            while(!stop.IsCancellationRequested)
            {
                try
                {
                    if(Configuration.Enabled&&Configuration.NotificationEnabled&&long.TryParse(Configuration.NotificationGroup,out long target)&&target>0)
                    {
                        if(InNotificationQuiet())
                        {NotificationStatus=$"免打扰时段 {Configuration.NotificationQuietStart}—{Configuration.NotificationQuietEnd}（北京时间）；自动检查及推送已暂停";}
                        else if(NotificationCheckDue(DateTimeOffset.UtcNow,LastNotificationCheck(),Configuration.NotificationPollSeconds))
                        {
                        if(!recovered){await RunArchive("notification_recover","","",1,stop.Token);recovered=true;}
                        try{await RefreshNotifications();}
                        catch(OperationCanceledException){throw;}
                        catch(Exception ex){NotificationStatus=ex is DownloadFailure d?d.PublicMessage:"通知读取暂未完成，已存队列仍会处理";Note("通知订阅："+NotificationStatus);}
                        for(int n=0;n<Math.Clamp(Configuration.NotificationBatchSize,1,20);n++)
                        {
                            if(!Configuration.NotificationEnabled||!Configuration.Enabled||!Configuration.ReturnMedia||Configuration.NotificationGroup!=target.ToString()||InNotificationQuiet())break;
                            var client=ChatActivity.Container.Instances.OfType<QChatService>().FirstOrDefault()?.Client;
                            if(client==null||!client.IsConnected){NotificationStatus="通知已入库；等待 QQ 连接恢复";break;}
                            if(!await DeliverNotification(client,target))break;
                            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(Configuration.NotificationSendSeconds,10,3600)),stop.Token);
                        }
                        }
                    }
                }
                catch(OperationCanceledException)when(stop.IsCancellationRequested){break;}
                catch(Exception ex)
                {
                    NotificationStatus=ex is DownloadFailure d?d.PublicMessage:"通知检查暂未完成；稍后继续，不移动断点";
                    Note("通知订阅："+NotificationStatus);
                }
                // Local clock checks only; no X request unless the interval is due.
                await Task.Delay(TimeSpan.FromSeconds(30),stop.Token);
            }
        }
        catch(OperationCanceledException){}
    }
    async Task<bool> DeliverNotification(OneBotClient client,long target)
    {
        await operationGate.WaitAsync(stop.Token);
        string id="";bool sending=false;
        try
        {
            var next=await RunArchive("notification_next","","",1,stop.Token);
            if(!next.Ok)throw new DownloadFailure(next.Text);
            id=next.DeliveryId;if(string.IsNullOrEmpty(id))return false;
            var result=await RunArchive("post",next.DeliveryUrl,"",1,stop.Token);
            if(!result.Ok||result.Posts.Length==0)throw new DownloadFailure(result.Text);
            // Recheck the fixed destination immediately before external side effects.
            if(!Configuration.Enabled||!Configuration.NotificationEnabled||Configuration.NotificationGroup!=target.ToString()||InNotificationQuiet())
            {await RunArchive("notification_mark",id,"defer",1,stop.Token);return false;}
            await RunArchive("notification_mark",id,"sending",1,stop.Token);sending=true;
            await DeliverPosts(new(client,target,0,0,Array.Empty<string>()),result.Posts.ToList(),new List<string>());
            var marked=await RunArchive("notification_mark",id,"sent",1,stop.Token);
            Note($"订阅通知已发送，队列 {id}，群 {target}。");
            NotificationStatus=marked.Text;return true;
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex)
        {
            if(!string.IsNullOrEmpty(id))
            {
                string state=ex is QqDeliveryException q?(q.ReturnCode.HasValue?"failed":"uncertain"):(sending?"uncertain":"retry");
                await RunArchive("notification_mark",id,state,1,stop.Token);
            }
            NotificationStatus=ex is QqDeliveryException?"QQ 推送失败或结果待核对；不自动重发该条":"通知归档失败；保留队列，有限重试";
            Note("通知订阅："+NotificationStatus);return false;
        }
        finally{operationGate.Release();}
    }
}
