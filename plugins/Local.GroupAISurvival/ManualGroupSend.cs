using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Local.GroupAISurvival;

// Scoped permission for explicit local / configured-contact private commands.
// Ordinary group input, AI messages and tool continuations cannot create a grant.
public sealed class ManualGroupSend
{
    HashSet<long> groups=new(),lastGroups=new();
    long expires,lastCommand;
    int sent,reserved;
    public bool ManualOrigin {get;private set;}
    public void Begin(string input,long[] managed,long owner,long now)
    {
        if(string.IsNullOrWhiteSpace(input))return; // Internal continuation keeps the bounded grant.
        groups.Clear();sent=reserved=0;ManualOrigin=false;
        string body=Regex.Replace(input,@"^\s*\[时间\([^\]\r\n]*\)\]\s*","");
        var local=Regex.Match(body,@"^\s*\[源\(ChatWindow\)\]\s*",RegexOptions.IgnoreCase);
        var personal=Regex.Match(body,@"^\s*\[私聊消息\((\d+)(?:,[^\]\r\n]*)?\)\]\s*");
        if(local.Success)body=body[local.Length..];
        else if(personal.Success && long.TryParse(personal.Groups[1].Value,out var sender) && sender==owner)body=body[personal.Length..];
        else return;
        ManualOrigin=true;
        // A follow-up such as "再发一次" refers only to a recent explicitly named group.
        bool repeat=Regex.IsMatch(body,@"(?:再发|重发|再说|再复读|再转发)");
        bool action=Regex.IsMatch(body,@"(?:群.{0,20}(?:发|说|回|复读|转发|通知)|(?:发|发送|转发|复读|回复).{0,15}群)") ||
            Regex.IsMatch(body,@"(?:发|发送|转发|复读|回复).{0,12}\d{5,}");
        bool question=Regex.IsMatch(body,@"(?:是不是|为什么|怎么|如何|有没有|是否|没法)");
        if(repeat && now-lastCommand<=120000 && lastGroups.Count>0) groups=new(lastGroups);
        else if(action && !question)
        {
            foreach(long id in managed)if(body.Contains(id.ToString(),StringComparison.Ordinal))groups.Add(id);
            if(groups.Count==0 && managed.Length==1)groups.Add(managed[0]);
        }
        if(groups.Count>0){expires=now+120000;lastCommand=now;lastGroups=new(groups);}
    }
    public bool Allows(long group,long now)=>ManualOrigin && now<=expires && groups.Contains(group);
    public bool Reserve(long group,long now,int max)
    {if(!Allows(group,now) || sent+reserved>=Math.Clamp(max,1,4))return false;reserved++;return true;}
    public void Complete(bool success){reserved=Math.Max(0,reserved-1);if(success)sent++;}
}
