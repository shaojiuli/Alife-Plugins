using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Alife.Framework;
namespace Local.CompactModuleInspector;

// Sidebar UI components are mounted globally, independent of character activation.
[SideBarItem]
public sealed class CompactInspectorUI : ComponentBase
{
    bool expanded;
    const string Host = "[style='display: flex; flex-direction: column; height: 100%; min-width: 0; overflow: hidden;']";
    const string Card = " > div[style^='flex-shrink: 0; background: var(--alife-bg-subtle); padding: 24px;']";
    static readonly string Css =
        "body:has(#alife-module-info-control[data-expanded='false']) " + Host + Card + "{display:none!important;}" +
        "#alife-module-info-control{display:none;position:fixed;right:42px;top:44px;z-index:1000;}" +
        "body:has(" + Host + Card + ") #alife-module-info-control{display:block;}" +
        "#alife-module-info-control button{padding:6px 12px;border:1px solid var(--alife-border,#ccc);border-radius:7px;background:var(--alife-bg-subtle,#fff);color:var(--alife-text,#222);box-shadow:0 2px 6px #0001;cursor:pointer;font-size:13px;}";
    protected override void BuildRenderTree(RenderTreeBuilder b)
    {
        b.OpenElement(0,"style");b.AddContent(1,Css);b.CloseElement();
        b.OpenElement(2,"div");b.AddAttribute(3,"id","alife-module-info-control");
        b.AddAttribute(4,"data-expanded",expanded?"true":"false");
        b.OpenElement(5,"button");b.AddAttribute(6,"type","button");
        b.AddAttribute(7,"aria-expanded",expanded?"true":"false");
        b.AddAttribute(8,"title","展开或收起当前模块的名称、说明及重载入口");
        b.AddAttribute(9,"onclick",EventCallback.Factory.Create<MouseEventArgs>(this,()=>{expanded=!expanded;StateHasChanged();}));
        b.AddContent(10,expanded?"收起模块说明 ▴":"模块说明 ▾");
        b.CloseElement();b.CloseElement();
    }
}
