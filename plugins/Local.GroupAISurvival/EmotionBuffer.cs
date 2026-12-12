using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Local.GroupAISurvival;

public sealed record MemeAsset(string Url,string EmojiId,string PackageId,string Key,string Summary,string FileHint="");
public sealed record EmotionParts(string WithoutEmotion,string[] Hints,MemeAsset[] Assets)
{
    // QQ summaries can contain [动画表情]; do not truncate the CQ token at that bracket.
    static readonly Regex Token=new(@"\[CQ:(?<type>\w+)(?<data>(?:[^\[\]]|\[[^\[\]]*\])*)\]",RegexOptions.Compiled);
    public static string Field(string data,string key)
    {
        var m=Regex.Match(data,@"(?:^|,)"+Regex.Escape(key)+@"=(.*?)(?=,[A-Za-z_]\w*=|$)");
        return m.Success?WebUtility.HtmlDecode(m.Groups[1].Value):"";
    }
    public static string Clean(string s,int max=120)
    {
        s=s.Replace('\r',' ').Replace('\n',' ').Replace('<','〈').Replace('>','〉');
        return s.Length>max?s[..max]:s;
    }
    public static bool OnlyUnicodeEmoji(string s)
    {
        bool found=false;
        foreach(var r in s.EnumerateRunes())
        {
            int n=r.Value;if(Rune.IsWhiteSpace(r))continue;
            if(n>=0x1F000 && n<=0x1FAFF || n>=0x2600 && n<=0x27BF || n is 0xFE0F or 0xFE0E or 0x200D or 0x20E3) {found=true;continue;}
            return false;
        }
        return found;
    }
    public static bool HasContent(string s)=>!string.IsNullOrWhiteSpace(Regex.Replace(s,@"\[CQ:(?:at|reply)[^\]]*\]",""));
    public static bool HasText(string raw)=>!string.IsNullOrWhiteSpace(Token.Replace(raw,""));
    public static EmotionParts Parse(string raw)
    {
        var hints=new List<string>();var assets=new List<MemeAsset>();
        string remaining=Token.Replace(raw,m=>{
            string type=m.Groups["type"].Value,data=m.Groups["data"].Value;
            bool sticker=type=="mface" || type=="image" && (Field(data,"subType")=="1" || Field(data,"sub_type")=="1");
            if(type=="face") {hints.Add("QQ表情编号 "+Clean(Field(data,"id"),20));return "";}
            if(!sticker)return m.Value;
            string summary=Field(data,"summary");
            hints.Add(string.IsNullOrWhiteSpace(summary) || summary is "[动画表情]" or "[表情]"?"附带表情包（含义未知，不推断情绪）":"表情包标题："+Clean(summary));
            string url=Field(data,"url");if(url.Length==0)url=Field(data,"file");
            assets.Add(new(url,Field(data,"emoji_id"),Field(data,"emoji_package_id"),Field(data,"key"),summary,Field(data,"file")));
            return "";
        });
        string plain=Regex.Replace(remaining,@"\[CQ:(?:at|reply)[^\]]*\]","");
        if(OnlyUnicodeEmoji(plain)) {hints.Add("原文表情："+Clean(plain));remaining="";}
        return new(remaining,hints.Take(3).ToArray(),assets.Take(3).ToArray());
    }
}
public sealed class EmotionBuffer
{
    sealed record Hint(long Time,string Text);
    readonly Dictionary<(long Group,long User),List<Hint>> hints=new();
    public void Add(long group,long user,long now,string[] labels)
    {
        Prune(now);
        var key=(group,user);
        if(!hints.TryGetValue(key,out var list)) hints[key]=list=new();
        foreach(var text in labels) list.Add(new(now,text));
        while(list.Count>8)list.RemoveAt(0);
        if(hints.Count>256)hints.Remove(hints.Keys.First());
    }
    void Prune(long now)
    {
        foreach(var key in hints.Keys.ToArray()) {hints[key].RemoveAll(h=>now-h.Time>600000);if(hints[key].Count==0)hints.Remove(key);}
    }
    public string[] Compose(Turn turn,int seconds,long now)
    {
        Prune(now);
        var output=new List<string>();long previous=0;
        foreach(var m in turn.Messages)
        {
            string text=m.Text;
            if(m.Human && EmotionParts.HasText(m.Raw) && hints.TryGetValue((turn.Group,m.Sender),out var list))
            {
                // Pair by message timestamps, in either direction. Batch waiting does not
                // make an already valid text/sticker pair expire or bind to another user.
                var eligible=list.Where(h=>Math.Abs(h.Time-m.Time)<=seconds*1000L).Take(3).ToArray();
                if(eligible.Length>0)
                {
                    text+="\n[同一用户的附近表情补充；只辅助理解这段文字，不单独回复表情："+string.Join("；",eligible.Select(h=>h.Text))+"]";
                    foreach(var hint in eligible)list.Remove(hint);
                }
            }
            if(m.Human && previous==m.Sender && output.Count>0)
            {
                int colon=text.IndexOf("]:",StringComparison.Ordinal);
                output[^1]+="\n"+(colon>=0?text[(colon+2)..]:text);
            }
            else output.Add(text);
            previous=m.Human?m.Sender:0;
        }
        return output.ToArray();
    }
}
