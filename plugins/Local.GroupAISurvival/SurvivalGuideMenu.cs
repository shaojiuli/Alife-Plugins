using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alife.Framework;
using Alife.Client.Components.Pages.CharacterWorkspacePage;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.JSInterop;

namespace Local.GroupAISurvival;

// Global sidebar guard: hides or shows the "群聊生存指南" character menu item based on SurvivalGuide.SidebarMenuVisible (default false).
[SideBarItem]
public sealed class SurvivalGuideSidebarGuard : ComponentBase, IAsyncDisposable
{
    [Inject] public IJSRuntime Js {get;set;}=null!;
    readonly CancellationTokenSource lifetime=new();
    bool? lastApplied;
    protected override void OnInitialized() => _ = SyncLoop();
    async Task SyncLoop()
    {
        try
        {
            using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(800));
            while(await timer.WaitForNextTickAsync(lifetime.Token))
            {
                bool show=SurvivalGuide.SidebarMenuVisible;
                if(lastApplied!=show)
                {
                    lastApplied=show;
                    await ApplyAsync(show);
                }
            }
        }
        catch(OperationCanceledException) { }
        catch(ObjectDisposedException) { }
    }
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if(firstRender)
        {
            lastApplied=SurvivalGuide.SidebarMenuVisible;
            await ApplyAsync(lastApplied.Value);
        }
    }
    async Task ApplyAsync(bool show)
    {
        try
        {
            await Js.InvokeVoidAsync("eval",
                $$"""
                (()=>{
                  window.__alifeSgShowMenu={{(show?"true":"false")}};
                  const apply=()=>{
                    document.querySelectorAll('.workspace-menu .ant-menu-item').forEach(el=>{
                      if(el.textContent && el.textContent.trim()==='群聊生存指南'){
                        el.style.display=window.__alifeSgShowMenu?'':'none';
                      }
                    });
                  };
                  apply();
                  if(!window.__alifeSgObserver){
                    window.__alifeSgObserver=new MutationObserver(apply);
                    window.__alifeSgObserver.observe(document.body,{childList:true,subtree:true});
                  }
                })();
                """);
        }
        catch(JSDisconnectedException) { }
        catch(ObjectDisposedException) { }
        catch(InvalidOperationException) { }
    }
    public ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        lifetime.Dispose();
        return ValueTask.CompletedTask;
    }
}

// Official character menu registration: persists across app restarts without client patches.
[CharacterMenu("群聊生存指南","dashboard",9)]
public sealed class SurvivalGuideMenu : CharacterMenu,IDisposable
{
    [Inject] public CharacterSystem Characters {get;set;}=null!;
    protected override void OnInitialized()
    {
        base.OnInitialized();
        Characters.CharacterChangedAsync+=Changed;
    }
    Task Changed(Character character)=>character==Character?InvokeAsync(StateHasChanged):Task.CompletedTask;
    void IDisposable.Dispose()=>Characters.CharacterChangedAsync-=Changed;
    protected override void BuildRenderTree(RenderTreeBuilder b)
    {
        SurvivalGuide? module=null;
        try {module=ChatActivity?.Container.Instances.OfType<SurvivalGuide>().FirstOrDefault();}
        catch(InvalidOperationException) { /* Module collection is being switched; next character event refreshes. */ }
        b.OpenElement(0,"div");
        b.AddAttribute(1,"style","height:100%;min-height:0;display:flex;flex-direction:column;overflow:hidden;padding:0;margin:0;box-sizing:border-box;");
        if(module!=null)
        {
            b.OpenComponent<SurvivalGuideUI>(2);
            b.AddAttribute(3,nameof(SurvivalGuideUI.Character),Character);
            b.AddAttribute(4,nameof(SurvivalGuideUI.ChatActivity),ChatActivity);
            b.AddAttribute(5,nameof(SurvivalGuideUI.Module),module);
            b.AddAttribute(6,nameof(SurvivalGuideUI.Configuration),module.Configuration);
            b.AddAttribute(7,nameof(SurvivalGuideUI.RuntimeOnly),true);
            b.CloseComponent();
        }
        else
        {
            b.OpenElement(8,"h3");b.AddContent(9,"群聊 AI 生存指南");b.CloseElement();
            b.OpenElement(10,"p");
            b.AddContent(11,ChatActivity==null?"角色尚未激活。激活后这里会显示群聊状态和运行日志。":"本角色尚未启用群聊 AI 生存指南，或模块正在重新加载。请在角色设定中启用该功能后重新激活。");
            b.CloseElement();
        }
        b.CloseElement();
    }
}
