using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Local.GroupAISurvival;

// Pure policy: no network, models, timers or Alife dependencies. Time is monotonic milliseconds.
public enum Attention { Watch, Active, SlowWatch }
public sealed record Heard(long Sender, long Id, string Text, string Raw, bool Human, bool Direct, bool Allowed, long Time);
public sealed class Turn(long group, Heard[] messages, bool direct, long start, long version, Attention state)
{
    public long Group=group, Start=start, AIVersion=version;
    public Heard[] Messages=messages;
    public bool Direct=direct, Invalid, SilentBlocked;
    public Attention Original=state;
    public int Sent, Reserved;
}
public sealed class GroupState
{
    public long Id, Sequence, Due, Deadline, LastSent=-1000000, AIVersion;
    public string? Name;
    public Attention State;
    public List<Heard> Pending=new();
    public Dictionary<long, BotTrace> Bots=new();
    public Dictionary<long,long> MessageAuthors=new();
    public Queue<(string Text,long Time)> RecentSent=new();
}
public sealed class BotTrace
{
    public Queue<(long Time,long Seq)> Tickets=new();
    public Queue<(long Time,long Seq)> Candidates=new();
    public long BurstFirst=-1000000, BurstLast=-1000000, BurstSeq, LastProactive=-1000000;
    public string LastSignature="";
    public long SignatureAt=-1000000;
    public bool BurstPassive;
}
public sealed class SurvivalEngine
{
    public Dictionary<long, GroupState> Groups=new();
    public HashSet<long> AIs=new();
    public Func<int,int,int> RandomBetween=(a,b)=>Random.Shared.Next(a,b+1);
    public int WatchMin=30,WatchMax=60,SlowMin=90,SlowMax=180,ActiveMin=60,ActiveMax=180;
    public int BatchMin=4,BatchMax=10,MaxTurnSends=2,MaxPending=120,MessageTtl=180;
    public int DebounceSeconds=5,DebounceMaxSeconds=20;
    public Turn? Current;
    public Action<string>? Trace;
    int Delay(int a,int b)=>RandomBetween(Math.Clamp(a,1,3600),Math.Clamp(Math.Max(a,b),1,3600))*1000;
    static readonly Regex At=new(@"\[CQ:at,qq=(\d+)(?:,|\])",RegexOptions.Compiled);
    static readonly Regex Reply=new(@"\[CQ:reply,id=(-?\d+)(?:,|\])",RegexOptions.Compiled);
    public static HashSet<long> Mentions(string raw)=>At.Matches(raw).Select(m=>long.Parse(m.Groups[1].Value)).ToHashSet();
    public static string Signature(string text)=>Regex.Replace(Regex.Replace(text,@"\[CQ:[^\]]*\]", ""),@"[\s\p{P}\p{S}]", "").ToLowerInvariant();
    public GroupState Group(long id,long now)
    {
        if(!Groups.TryGetValue(id,out var g)) Groups[id]=g=new GroupState {Id=id,Due=now+Delay(WatchMin,WatchMax)};
        return g;
    }
    public bool OthersActive(GroupState g,long now)=>g.Bots.Values.Any(b=>now-b.LastProactive<120000);
    void SetState(GroupState g, Attention state,long now,string reason="")
    {
        if(g.State==state) return;
        g.State=state;
        g.Due=now+(state==Attention.Active?Delay(BatchMin,BatchMax):state==Attention.SlowWatch?Delay(SlowMin,SlowMax):Delay(WatchMin,WatchMax));
        if(state!=Attention.Active) g.Deadline=0;
        Trace?.Invoke($"群 {g.Id} → {state}；{reason}");
    }
    public void Tick(long now)
    {
        foreach(var g in Groups.Values)
        {
            if(OthersActive(g,now)) SetState(g,Attention.SlowWatch,now,"其他 AI 主动接话达到阈值");
            else if(g.State==Attention.SlowWatch) SetState(g,Attention.Watch,now,"其他 AI 已连续 120 秒没有新的主动轮次");
            if(g.State==Attention.Active && now>=g.Deadline)
            {
                SetState(g,Attention.Watch,now,"固定活跃期限已到，不续期");
                if(Current?.Group==g.Id && !Current.Direct) Current.Invalid=true;
            }
            int expired=g.Pending.RemoveAll(m=>now-m.Time>Math.Clamp(MessageTtl,30,600)*1000L);
            if(expired>0) Trace?.Invoke($"群 {g.Id}：丢弃 {expired} 条过期缓存");
        }
    }
    public void Receive(long group,long sender,long id,string text,string raw,string? name,long bot,bool allowed,long now)
    {
        bool ai=AIs.Contains(sender), direct=!ai && Mentions(raw).Contains(bot) && allowed;
        if(sender==bot) return;
        bool aiAtMe=ai && Mentions(raw).Contains(bot);
        var g=Group(group,now);g.Name=name;g.Sequence++;
        if(id!=0) {g.MessageAuthors[id]=sender; if(g.MessageAuthors.Count>512) g.MessageAuthors.Remove(g.MessageAuthors.Keys.First());}
        if(ai)
        {
            g.AIVersion++;
            ObserveAI(g,sender,text,now);
        }
        else
        {
            if(allowed && !g.Pending.Any(m=>m.Human && m.Allowed) && g.State!=Attention.Active)
                g.Due=now+(g.State==Attention.SlowWatch?Delay(SlowMin,SlowMax):Delay(WatchMin,WatchMax));
            var targets=Mentions(raw);
            var quoted=Reply.Match(raw);
            if(quoted.Success && g.MessageAuthors.TryGetValue(long.Parse(quoted.Groups[1].Value),out var author)) targets.Add(author);
            foreach(long target in targets.Where(AIs.Contains))
            {
                if(!g.Bots.TryGetValue(target,out var b)) g.Bots[target]=b=new();
                b.Tickets.Enqueue((now,g.Sequence));
                while(b.Tickets.Count>16) b.Tickets.Dequeue();
            }
        }
        // Addressing this bot is activity evidence, not a request for a reply.
        // Still account for splits/tickets/duplicates above and refresh state below,
        // but never expose this AI-to-AI message to a subsequent chat turn.
        if(aiAtMe) {Tick(now);return;}
        g.Pending.Add(new Heard(sender,id,text,raw,!ai,direct,allowed,now));
        while(g.Pending.Count>Math.Clamp(MaxPending,10,300)) g.Pending.RemoveAt(0);
        Tick(now);
    }
    void ObserveAI(GroupState g,long sender,string text,long now)
    {
        if(!g.Bots.TryGetValue(sender,out var b)) g.Bots[sender]=b=new();
        while(b.Tickets.Count>0 && (now-b.Tickets.Peek().Time>90000 || g.Sequence-b.Tickets.Peek().Seq>12)) b.Tickets.Dequeue();
        bool split=now-b.BurstLast<=8000 && now-b.BurstFirst<=30000 && g.Sequence-b.BurstSeq<=3;
        b.BurstLast=now;b.BurstSeq=g.Sequence;
        if(split) {Trace?.Invoke($"群 {g.Id}：AI {sender} 为近距离分段，不新增主动轮次");return;}
        b.BurstFirst=now;
        b.BurstPassive=b.Tickets.Count>0;
        if(b.BurstPassive) {b.Tickets.Dequeue();Trace?.Invoke($"群 {g.Id}：AI {sender} 消耗 @/引用凭证，记为被动回复"); return;}
        string signature=Signature(text);
        bool duplicate=signature.Length>0 && signature==b.LastSignature && now-b.SignatureAt<120000;
        b.LastSignature=signature;b.SignatureAt=now;
        // Task acknowledgement is not a new topical contribution.
        bool receipt=text.Length<100 && Regex.IsMatch(text,@"(去画了|正在(?:画|生成|绘)|稍等|等.{0,6}分钟|收到.{0,8}(任务|绘图))");
        if(duplicate || receipt) {Trace?.Invoke($"群 {g.Id}：AI {sender} 为重复内容或任务回执，不计主动轮次");return;}
        while(b.Candidates.Count>0 && (now-b.Candidates.Peek().Time>120000 || g.Sequence-b.Candidates.Peek().Seq>20)) b.Candidates.Dequeue();
        b.Candidates.Enqueue((now,g.Sequence));
        Trace?.Invoke($"群 {g.Id}：AI {sender} 主动候选 {b.Candidates.Count}/3（120 秒、20 条消息范围内）");
        if(b.Candidates.Count>=3) b.LastProactive=now;
    }
    public Turn? Take(long now)
    {
        Tick(now);
        if(Current!=null) return null;
        var ready=Groups.Values.ToDictionary(g=>g.Id,g=>Ready(g,now));
        var directGroup=Groups.Values.FirstOrDefault(g=>ready[g.Id].Any(m=>m.Direct));
        var g=directGroup ?? Groups.Values.OrderBy(g=>g.Due).FirstOrDefault(g=>g.Due<=now && ready[g.Id].Any(m=>m.Human && m.Allowed));
        if(g==null) return null;
        bool direct=directGroup!=null;
        // Keep nearby bot context but require a new human contribution for each API request.
        var selected=ready[g.Id];
        var messages=g.Pending.Where(m=>!m.Human || selected.Contains(m)).ToArray();
        g.Pending.RemoveAll(m=>messages.Contains(m));
        g.Due=now+(g.State==Attention.Active?Delay(BatchMin,BatchMax):g.State==Attention.SlowWatch?Delay(SlowMin,SlowMax):Delay(WatchMin,WatchMax));
        Current=new Turn(g.Id,messages,direct,now,g.AIVersion,g.State);
        return Current;
    }
    // Per-user trailing debounce. A continuously typing person cannot hold other users,
    // and the first message sets a hard cap which never slides.
    Heard[] Ready(GroupState g,long now)
    {
        long quiet=Math.Clamp(DebounceSeconds,0,60)*1000L;
        long cap=Math.Max(quiet,Math.Clamp(DebounceMaxSeconds,1,120)*1000L);
        var ready=new List<Heard>();
        foreach(var sender in g.Pending.Where(m=>m.Human).GroupBy(m=>m.Sender))
        {
            var chunk=new List<Heard>();
            void Flush() {if(chunk.Count>0 && now>=Math.Min(chunk[^1].Time+quiet,chunk[0].Time+cap)) ready.AddRange(chunk);chunk.Clear();}
            foreach(var m in sender)
            {
                if(chunk.Count>0 && (m.Time-chunk[^1].Time>quiet || m.Time-chunk[0].Time>cap)) Flush();
                chunk.Add(m);
            }
            Flush();
        }
        return ready.ToArray();
    }
    public bool Valid(Turn t,long now)
    {
        Tick(now);
        if(!t.Direct && Groups[t.Group].AIVersion!=t.AIVersion) t.Invalid=true;
        return Current==t && !t.Invalid && now-t.Start<(t.Direct?120000:60000)
            && (t.Direct || Groups[t.Group].AIVersion==t.AIVersion);
    }
    public string? Reserve(Turn t,string text,long now)
    {
        if(t.SilentBlocked) return "本轮已触发静默拒绝，不再发送任何消息";
        if(!Valid(t,now)) return "生成期间群况已变或请求过期";
        var g=Groups[t.Group];
        if(t.Sent+t.Reserved>=Math.Clamp(MaxTurnSends,1,4)) return "本轮发送条数已满";
        string signature=Signature(text);
        if(signature.Length==0) return "空消息";
        if(g.RecentSent.Any(s=>s.Text==signature && now-s.Time<120000)) return "两分钟内重复发言";
        t.Reserved++;
        return null;
    }
    public void Commit(Turn t,string text,bool success,long now)
    {
        t.Reserved=Math.Max(0,t.Reserved-1);
        if(!success) return;
        t.Sent++;var g=Groups[t.Group];g.LastSent=now;
        g.RecentSent.Enqueue((Signature(text),now));while(g.RecentSent.Count>4) g.RecentSent.Dequeue();
    }
    public void Finish(Turn t,long now)
    {
        if(Current!=t) return;
        Tick(now);
        var g=Groups[t.Group];
        if(!t.Direct)
        {
            if(t.Sent==0 || t.Invalid || t.SilentBlocked) SetState(g,OthersActive(g,now)?Attention.SlowWatch:Attention.Watch,now,t.SilentBlocked?"本轮静默拒绝，停止接话":t.Invalid?"本轮已失效":"本轮无成功发送，停止活跃");
            else if(t.Original!=Attention.Active && !OthersActive(g,now))
            {
                SetState(g,Attention.Active,now,"成功接话，开始固定活跃期");g.Deadline=now+Delay(ActiveMin,ActiveMax);
            }
        }
        // Human @ never starts or renews an active lease.
        Current=null;
    }
}
