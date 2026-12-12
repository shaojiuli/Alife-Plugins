using System;
using System.ComponentModel;
namespace Local.ConnectionHealth;
public sealed class HealthConfig
{
    [DisplayName("启用巡检")] public bool Enabled {get;set;}=true;
    [DisplayName("主人QQ（0=QQ套件联系人）")] public long OwnerQq {get;set;}
    [DisplayName("白天开始小时（北京时间）")] public int StartHour {get;set;}=8;
    [DisplayName("白天结束小时（不含）")] public int EndHour {get;set;}=23;
    [DisplayName("真实请求间隔分钟")] public int IntervalMinutes {get;set;}=60;
    [DisplayName("单轮探测总超时秒")] public int TimeoutSeconds {get;set;}=120;
    [DisplayName("对话异常也通知")] public bool NotifyChatErrors {get;set;}=true;
    [DisplayName("异常通知冷却分钟")] public int ErrorCooldownMinutes {get;set;}=30;
    [DisplayName("主人私聊测试触发词（留空禁用）")] public string TestCommand {get;set;}="/测试";
}
public static class HealthSchedule
{
    public static DateTimeOffset China(DateTimeOffset utc)=>utc.ToOffset(TimeSpan.FromHours(8));
    public static bool InWindow(DateTimeOffset time,int start,int end)
    {
        int h=China(time).Hour;start=Math.Clamp(start,0,23);end=Math.Clamp(end,0,24);
        if(start==end)return false;
        return start<end?h>=start&&h<end:h>=start||h<end;
    }
    public static DateTimeOffset Next(DateTimeOffset after,int minutes,int start,int end)
    {
        // Anchor each daytime window to its opening, rather than process start/reload time.
        var china=China(after);minutes=Math.Clamp(minutes,1,1440);
        for(int d=-1;d<=3;d++)
        {
            var begin=new DateTimeOffset(china.Date.AddDays(d).AddHours(Math.Clamp(start,0,23)),TimeSpan.FromHours(8));
            int span=start<end?end-start:24-start+end;
            if(start==end)span=0;
            for(int m=0;m<span*60;m+=minutes)
            {var t=begin.AddMinutes(m);if(t>after&&InWindow(t,start,end))return t;}
        }
        return after.AddDays(1);
    }
}
