using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using System.Text.Json;
using Alife.Framework;
using Alife.Foundation;
using Alife.Plugin.LanguageModelRouter;
using QQSuite.Core;
using Microsoft.Extensions.Logging;
namespace Local.ConnectionHealth;
public sealed record PendingNotice(long Id,string Text);
public sealed class HealthState
{
    public DateTimeOffset NextProbe {get;set;}
    public DateTimeOffset LastProbe {get;set;}
    public DateTimeOffset LastErrorNotice {get;set;}
    public string LastResult {get;set;}="尚未探测";
    public long Sequence {get;set;}
    public List<PendingNotice> Pending {get;set;}=new();
}
[Module("连接巡检与主人报备","白天定时真实请求当前灵枢，独立上下文、不执行工具；夜间不探测不通知。每轮会产生少量API费用。",editorUI:typeof(HealthUI),defaultCategory:"QQ 独立扩展")]
public sealed class ConnectionHealth(ILogger<ConnectionHealth> logger):ChatBehaviour,IConfigurable<HealthConfig>
{
    public HealthConfig Configuration {get;set;}=new();
    readonly object gate=new();
    readonly CancellationTokenSource lifetime=new();
    HealthState state=new();
    string stateFile="";
    IDisposable? route;
    Task? worker;
    long tick;
    bool? previousConnected;
    bool stopped;
    public string Status {get {lock(gate)return state.LastResult;}}
    public string NextTime {get {lock(gate)return HealthSchedule.China(state.NextProbe).ToString("MM-dd HH:mm");}}
    public int PendingCount {get {lock(gate)return state.Pending.Count;}}
    public bool Busy=>worker is {IsCompleted:false};
    protected override Task OnAwake()
    {
        stateFile=Path.Combine(AlifePath.StorageFolderPath,Character.StorageKey,"ConnectionHealth","state.json");
        try {if(File.Exists(stateFile))state=JsonSerializer.Deserialize<HealthState>(File.ReadAllText(stateFile))??new();}
        catch(Exception ex){logger.LogWarning("[连接巡检] 状态读取失败：{Type}",ex.GetType().Name);}
        state.Pending??=new();
        var now=DateTimeOffset.UtcNow;
        // On restart, don't burst catch-up probes or duplicate the same time slot.
        if(state.NextProbe<=now)state.NextProbe=HealthSchedule.Next(now,Configuration.IntervalMinutes,Configuration.StartHour,Configuration.EndHour);
        Save();
        ChatBot.ChatExceptionThrow+=OnChatError;
        route=QqIngressPipeline.ForActivity(ChatActivity).RegisterRoute("Local.ConnectionHealth",Receive);
        return Task.CompletedTask;
    }
    QChatService? Chat=>ChatActivity.Container.Instances.OfType<QChatService>().FirstOrDefault();
    long ResolveOwner(QChatService? chat)=>Configuration.OwnerQq>0?Configuration.OwnerQq:chat?.Configuration.OwnerId??0;
    static string ReadCommandText(OneBotMessageEvent ev)
    {
        if(ev.Message is JsonElement a&&a.ValueKind==JsonValueKind.Array)
        {
            var b=new StringBuilder();
            foreach(var part in a.EnumerateArray())
                if(part.TryGetProperty("type",out var t)&&t.GetString()=="text"&&part.TryGetProperty("data",out var d)&&d.TryGetProperty("text",out var s))b.Append(s.GetString());
            if(b.Length>0)return b.ToString();
        }
        return ev.RawMessage??"";
    }
    bool Receive(OneBotMessageEvent ev,OneBotClient client)
    {
        if(stopped||!Configuration.Enabled||ev is OneBotMessageSentEvent||ev.GroupId!=0||ev.UserId==client.BotId)return false;
        long owner=ResolveOwner(Chat);
        if(owner<=0||owner==client.BotId||ev.UserId!=owner)return false;
        string trigger=(Configuration.TestCommand??"").Trim();
        if(trigger.Length==0)return false;
        string cmd=ReadCommandText(ev).Trim();
        if(!string.Equals(cmd,trigger,StringComparison.OrdinalIgnoreCase)&&
            !(trigger.StartsWith('/')&&string.Equals(cmd,"／"+trigger[1..],StringComparison.OrdinalIgnoreCase)))return false;
        lock(gate)
        {
            if(stopped)return false;
            if(Busy)
            {
                _=SendOwnerAsync(client,owner,$"[连接巡检·手动测试] {Stamp(DateTimeOffset.UtcNow)}\n当前已有巡检探测正在进行，请稍候再试。");
                return true;
            }
            worker=RunManualTestAsync(client,owner);
        }
        return true;
    }
    void OnChatError(Exception ex)
    {
        if(!Configuration.Enabled||!Configuration.NotifyChatErrors||stopped)return;
        lock(gate)
        {
            var now=DateTimeOffset.UtcNow;
            if(now-state.LastErrorNotice<TimeSpan.FromMinutes(Math.Clamp(Configuration.ErrorCooldownMinutes,1,1440)))return;
            state.LastErrorNotice=now;
            Enqueue($"[连接巡检·对话异常] {Stamp(now)}\n角色对话出现 {ex.GetType().Name}。详情请看本机 Alife 日志；下一轮定时巡检仍会真实请求验证。");
        }
    }
    static string Stamp(DateTimeOffset t)=>HealthSchedule.China(t).ToString("MM-dd HH:mm:ss");
    void Enqueue(string message)
    {
        if(state.Pending.Count>=20)state.Pending.RemoveAt(0);
        state.Pending.Add(new(++state.Sequence,message));Save();
    }
    void Save()
    {
        if(stateFile.Length==0)return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(stateFile)!);
            File.WriteAllText(stateFile+".tmp",JsonSerializer.Serialize(state));
            File.Move(stateFile+".tmp",stateFile,true);
        }
        catch(Exception ex){logger.LogWarning("[连接巡检] 状态保存失败：{Type}",ex.GetType().Name);}
    }
    protected override Task OnUpdate()
    {
        if(stopped||!Configuration.Enabled||Environment.TickCount64<tick||Busy)return Task.CompletedTask;
        tick=Environment.TickCount64+10000;
        worker=Cycle(false);
        return Task.CompletedTask;
    }
    public Task ProbeNow()
    {
        lock(gate)
        {
            if(stopped||Busy)return Task.CompletedTask;
            if(!Configuration.Enabled)throw new InvalidOperationException("巡检已关闭");
            if(!HealthSchedule.InWindow(DateTimeOffset.UtcNow,Configuration.StartHour,Configuration.EndHour))
                throw new InvalidOperationException("当前为夜间静默时段，不发起请求或通知");
            return worker=Cycle(true);
        }
    }
    async Task Cycle(bool force)
    {
        try
        {
            var now=DateTimeOffset.UtcNow;
            var chat=Chat;
            bool connected=chat?.IsConnected==true;
            lock(gate)
            {
                if(previousConnected==true&&!connected)Enqueue($"[连接巡检·QQ断线] {Stamp(now)}\nQQ连接已断开。此通知在连接恢复后的白天补发。");
                if(previousConnected==false&&connected)Enqueue($"[连接巡检·QQ恢复] {Stamp(now)}\nQQ连接已恢复。");
                previousConnected=connected;
            }
            if(!HealthSchedule.InWindow(now,Configuration.StartHour,Configuration.EndHour))return;
            bool due;
            lock(gate)
            {
                due=force||now>=state.NextProbe;
                if(due){state.NextProbe=HealthSchedule.Next(now,Configuration.IntervalMinutes,Configuration.StartHour,Configuration.EndHour);Save();}
            }
            if(due)
            {
                string summary=await ExecuteProbeAsync();
                lock(gate)
                {
                    state.LastProbe=now;state.LastResult=Stamp(now)+" "+summary;
                    Enqueue($"[连接巡检·定时报备] {Stamp(now)}\n{summary}\nQQ：{(Chat?.IsConnected==true?"已连接":"未连接，通知等待恢复")}。角色：运行中。");
                }
            }
            await Flush();
        }
        catch(OperationCanceledException) when(lifetime.IsCancellationRequested){}
        catch(Exception ex){logger.LogWarning("[连接巡检] 后台处理异常：{Type}",ex.GetType().Name);}
    }
    async Task<string> ExecuteProbeAsync()
    {
        try
        {
            if(ChatBot.LanguageModel is not LanguageModelRouter router)
                throw new InvalidOperationException("当前语言模型不是灵枢");
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(Configuration.TimeoutSeconds,10,600)));
            var result=await router.ProbeConnectionAsync(timeout.Token);
            string name=SafeLabel(result.GroupName);
            string warning=result.Slot!=0?"⚠️【警告：未使用第1组】":"";
            return $"{warning}API真实请求成功：第{result.Slot+1}组{(name.Length>0?"（"+name+"）":"")}，耗时 {result.Milliseconds/1000d:F1} 秒。"+
                (result.Fallback?"本次使用备用渠道，首选渠道未跑通。":"本次首选渠道成功。");
        }
        catch(OperationCanceledException) when(lifetime.IsCancellationRequested){throw;}
        catch(Exception ex)
        {
            // Exception messages may contain provider payloads/keys; report type only.
            logger.LogWarning("[连接巡检] 探测失败，类型 {Type}",ex.GetType().Name);
            return "API真实请求失败："+(ex is OperationCanceledException?"探测超时":ex.GetType().Name)+"。详细原因请查看本机 Alife 日志。";
        }
    }
    async Task RunManualTestAsync(OneBotClient client,long owner)
    {
        try
        {
            var now=DateTimeOffset.UtcNow;
            string summary=await ExecuteProbeAsync();
            lock(gate)
            {
                state.LastProbe=now;state.LastResult=Stamp(now)+" "+summary;
                Save();
            }
            string text=$"[连接巡检·手动测试] {Stamp(now)}\n{summary}\nQQ：{(Chat?.IsConnected==true?"已连接":"未连接")}。角色：运行中。";
            await SendOwnerAsync(client,owner,text);
        }
        catch(OperationCanceledException) when(lifetime.IsCancellationRequested){}
        catch(Exception ex){logger.LogWarning("[连接巡检] 手动测试异常：{Type}",ex.GetType().Name);}
    }
    async Task SendOwnerAsync(OneBotClient client,long owner,string text)
    {
        try
        {
            var response=await client.CallActionRawAsync("send_private_msg",new{user_id=owner,message=text},timeoutSeconds:15);
            if(!response.TryGetProperty("retcode",out var rc)||rc.GetInt32()!=0)throw new InvalidOperationException("QQ发送未确认");
        }
        catch(Exception ex){logger.LogWarning("[连接巡检] 手动测试回复发送失败：{Type}",ex.GetType().Name);}
    }
    public static string SafeLabel(string s)=>new string((s??"").Where(c=>!char.IsControl(c)&&c!='['&&c!=']').Take(40).ToArray());
    async Task Flush()
    {
        var chat=Chat;
        long owner=ResolveOwner(chat);
        if(chat?.Client==null||!chat.IsConnected||owner<=0||owner==chat.BotId)return;
        PendingNotice[] pending;
        lock(gate)pending=state.Pending.Take(10).ToArray();
        if(pending.Length==0||!Configuration.Enabled||lifetime.IsCancellationRequested||!HealthSchedule.InWindow(DateTimeOffset.UtcNow,Configuration.StartHour,Configuration.EndHour))return;
        string text=string.Join("\n\n",pending.Select(p=>p.Text));
        try
        {
            // Check actual OneBot retcode: don't mark a rejected send as delivered.
            var response=await chat.Client.CallActionRawAsync("send_private_msg",new{user_id=owner,message=text},timeoutSeconds:15);
            if(!response.TryGetProperty("retcode",out var rc)||rc.GetInt32()!=0)throw new InvalidOperationException("QQ发送未确认");
            lock(gate){var ids=pending.Select(p=>p.Id).ToHashSet();state.Pending.RemoveAll(p=>ids.Contains(p.Id));Save();}
            logger.LogInformation("[连接巡检] 私信报备已送达联系人，合并 {Count} 条",pending.Length);
        }
        catch(Exception ex){logger.LogWarning("[连接巡检] 私信尚未送达，将重试：{Type}",ex.GetType().Name);tick=Environment.TickCount64+60000;}
    }
    protected override async Task OnDestroy()
    {
        stopped=true;ChatBot.ChatExceptionThrow-=OnChatError;route?.Dispose();route=null;lifetime.Cancel();
        if(worker!=null)try{await worker;}catch{}
        lock(gate)Save();lifetime.Dispose();
    }
}
