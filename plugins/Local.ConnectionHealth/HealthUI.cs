using System;
using System.Threading.Tasks;
using Alife.Framework;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
namespace Local.ConnectionHealth;
public sealed class HealthUI:ModuleUIBase<ConnectionHealth,HealthConfig>
{
    int seq;
    string note="";
    protected override void BuildRenderTree(RenderTreeBuilder b)
    {
        seq=0;b.OpenElement(seq++,"div");b.AddAttribute(seq++,"style","padding:20px;max-width:820px;line-height:1.8");
        Text(b,"h3","连接巡检与主人报备");
        Text(b,"p","每轮独立发起真实模型请求，走灵枢文本选路及容灾；不进入角色记忆、不执行工具。会消耗少量 API 额度。北京时间夜间暂停请求和通知。");
        Toggle(b,"启用巡检",Configuration.Enabled,v=>Configuration.Enabled=v);
        Number(b,"主人 QQ（0=沿用 QQ 套件联系人）",Configuration.OwnerQq,v=>Configuration.OwnerQq=v,0,long.MaxValue);
        Number(b,"白天开始小时",Configuration.StartHour,v=>Configuration.StartHour=(int)v,0,23);
        Number(b,"白天结束小时（不含）",Configuration.EndHour,v=>Configuration.EndHour=(int)v,0,24);
        Number(b,"间隔（分钟）",Configuration.IntervalMinutes,v=>Configuration.IntervalMinutes=(int)v,1,1440);
        Number(b,"探测总超时（秒）",Configuration.TimeoutSeconds,v=>Configuration.TimeoutSeconds=(int)v,10,600);
        Toggle(b,"对话异常也通知",Configuration.NotifyChatErrors,v=>Configuration.NotifyChatErrors=v);
        Number(b,"对话异常通知冷却（分钟）",Configuration.ErrorCooldownMinutes,v=>Configuration.ErrorCooldownMinutes=(int)v,1,1440);
        TextInput(b,"主人私聊测试触发词（留空禁用）",Configuration.TestCommand,v=>Configuration.TestCommand=v);
        string trigger=string.IsNullOrWhiteSpace(Configuration.TestCommand)?"（已留空禁用）":Configuration.TestCommand.Trim();
        Text(b,"p",$"修改后点击框架的保存配置。默认 08:00–23:00，每个整点请求一次；启用后从下个时点开始，不补跑过去的请求。夜间的异常通知暂存，白天 QQ 恢复可用后合并补发。主人私聊发送 {trigger} 可立即触发一次独立探测并私信回复（不走静默门控）。");
        Text(b,"p","最近结果："+(Module?.Status??"模块尚未激活"));
        Text(b,"p","下次探测："+(Module?.NextTime??"—")+"；待发通知："+(Module?.PendingCount??0));
        b.OpenElement(seq++,"button");b.AddAttribute(seq++,"type","button");b.AddAttribute(seq++,"disabled",Module==null||Module.Busy);
        b.AddAttribute(seq++,"onclick",EventCallback.Factory.Create(this,async()=>
        {try{if(Module!=null){note="正在真实请求，请稍候…";await Module.ProbeNow();note=Module.Status;}}catch(Exception ex){note=ex.Message;}StateHasChanged();}));
        b.AddContent(seq++,"立即真实探测并报备");b.CloseElement();
        Text(b,"p",note);b.CloseElement();
    }
    void Text(RenderTreeBuilder b,string tag,string value){b.OpenElement(seq++,tag);b.AddContent(seq++,value);b.CloseElement();}
    void Toggle(RenderTreeBuilder b,string name,bool value,Action<bool> set)
    {b.OpenElement(seq++,"label");b.AddAttribute(seq++,"style","display:block;margin:8px 0");b.OpenElement(seq++,"input");b.AddAttribute(seq++,"type","checkbox");b.AddAttribute(seq++,"checked",value);b.AddAttribute(seq++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>set(e.Value is true)));b.CloseElement();b.AddContent(seq++," "+name);b.CloseElement();}
    void Number(RenderTreeBuilder b,string name,long value,Action<long> set,long min,long max)
    {b.OpenElement(seq++,"label");b.AddAttribute(seq++,"style","display:block;margin:8px 0");b.AddContent(seq++,name+"：");b.OpenElement(seq++,"input");b.AddAttribute(seq++,"type","number");b.AddAttribute(seq++,"min",min);b.AddAttribute(seq++,"max",max);b.AddAttribute(seq++,"value",value);b.AddAttribute(seq++,"style","width:190px");b.AddAttribute(seq++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>{if(long.TryParse(e.Value?.ToString(),out var n))set(Math.Clamp(n,min,max));}));b.CloseElement();b.CloseElement();}
    void TextInput(RenderTreeBuilder b,string name,string value,Action<string> set)
    {b.OpenElement(seq++,"label");b.AddAttribute(seq++,"style","display:block;margin:8px 0");b.AddContent(seq++,name+"：");b.OpenElement(seq++,"input");b.AddAttribute(seq++,"type","text");b.AddAttribute(seq++,"value",value);b.AddAttribute(seq++,"style","width:190px");b.AddAttribute(seq++,"onchange",EventCallback.Factory.Create<ChangeEventArgs>(this,e=>set((e.Value?.ToString()??"").Trim())));b.CloseElement();b.CloseElement();}
}
