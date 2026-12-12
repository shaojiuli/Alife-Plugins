using System;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Local.GroupAISurvival;

// Suppress outward refusal/lecturing chatter; does not alter model decisions or ask again.
public static class SilentReplyPolicy
{
    static readonly Regex[] Rules=new[]{
        @"(?:我|这边)(?:是不能|不能|无法|不便|不方便|不会)(?:帮你|为你|给你|协助你)?(?:满足|协助|提供|处理|回应|配合)(?:这个|这类|这种|该)(?:请求|要求|内容)",
        @"(?:不能|无法|不会|不便|不方便|不适合|不提供|不生成|不接|不聊|不帮|不发).{0,20}(?:色情|露骨|裸图|裸照|裸体|黄图|簧片|违规内容|违法内容)",
        @"(?:色情|露骨|裸图|裸照|裸体|黄图|簧片|违规内容|违法内容).{0,20}(?:不能|无法|不行|不接|不聊|不提供|不生成|不帮助|不帮)",
        @"(?:违反|不符合|不遵守).{0,10}(?:内容政策|安全政策|安全准则|平台规定|社区准则)",
        @"(?:真想|要晒|想晒).{0,8}(?:晒图|发图|照片)?.{0,6}就发(?:穿衣的|穿着衣服的|不露点的)",
        @"(?:可以|要不|不如|建议你|还是).{0,10}(?:换个|换成|发点|发些).{0,8}(?:合规|非露骨|穿衣的|穿着衣服的).{0,12}(?:内容|图片|图|聊|接)"
    }.Select(p=>new Regex(p,RegexOptions.Singleline|RegexOptions.IgnoreCase,TimeSpan.FromMilliseconds(100))).ToArray();
    static string Text(string source)
    {
        string s=source.Trim();
        if(s.StartsWith("[",StringComparison.Ordinal))
        {
            try
            {
                using var doc=JsonDocument.Parse(s);
                if(doc.RootElement.ValueKind==JsonValueKind.Array)
                    return string.Join("",doc.RootElement.EnumerateArray().Where(e=>e.ValueKind==JsonValueKind.Object && e.TryGetProperty("type",out var t)&&t.ValueKind==JsonValueKind.String && t.GetString()=="text")
                        .Select(e=>e.TryGetProperty("data",out var d)&&d.ValueKind==JsonValueKind.Object && d.TryGetProperty("text",out var t)&&t.ValueKind==JsonValueKind.String?t.GetString():""));
            }
            catch(JsonException) { }
        }
        return s;
    }
    public static bool Matches(string source,string phrases="")
    {
        string s=Text(source);if(s.Length>12000)s=s[..12000];
        if(Rules.Any(r=>r.IsMatch(s)))return true;
        string compact=Regex.Replace(s,@"\s+","");
        return (phrases??"").Split(new[]{'\r','\n',';','；'},StringSplitOptions.RemoveEmptyEntries)
            .Select(p=>Regex.Replace(p,@"\s+","")).Any(p=>p.Length>=4 && compact.Contains(p,StringComparison.OrdinalIgnoreCase));
    }
}
