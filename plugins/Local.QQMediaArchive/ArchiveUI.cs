using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Alife.Framework;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace Local.QQMediaArchive;

public sealed class ArchiveUI : ModuleUIBase<MediaArchiver, ArchiveConfig>, IDisposable
{
    int seq;
    readonly CancellationTokenSource uiLifetime = new();

    protected override void OnInitialized()
    {
        base.OnInitialized();
        _ = AutoRefreshLoop();
    }

    async Task AutoRefreshLoop()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1.5));
            while (await timer.WaitForNextTickAsync(uiLifetime.Token))
            {
                if (Module != null)
                    await InvokeAsync(StateHasChanged);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        uiLifetime.Cancel();
        uiLifetime.Dispose();
    }

    static string FormatTime(long ts)
    {
        if (ts <= 0) return "未记录";
        return DateTimeOffset.FromUnixTimeSeconds(ts).ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm");
    }

    static string KindColor(MediaKind kind) => kind switch
    {
        MediaKind.Image => "#3b82f6",
        MediaKind.Gif => "#8b5cf6",
        MediaKind.EmojiPack => "#ec4899",
        MediaKind.Video => "#f59e0b",
        MediaKind.Forward => "#10b981",
        MediaKind.GroupFile => "#06b6d4",
        _ => "#3b82f6"
    };

    const string Css = @"
.qma-wrap{padding:16px 20px;max-width:960px;font-size:13.5px;line-height:1.6;color:var(--alife-text,#222);}
.qma-card{background:var(--alife-bg-subtle,#f8fafc);border:1px solid var(--alife-border,#e2e8f0);border-radius:10px;padding:14px 16px;margin-bottom:14px;}
.qma-header{display:flex;justify-content:space-between;align-items:center;flex-wrap:wrap;gap:10px;margin-bottom:8px;}
.qma-title{font-size:17px;font-weight:600;margin:0;}
.qma-badges{display:flex;gap:8px;flex-wrap:wrap;}
.qma-badge{padding:2px 10px;border-radius:999px;font-size:12px;font-weight:500;border:1px solid var(--alife-border,#cbd5e1);background:var(--alife-bg,#fff);}
.qma-badge.ok{color:#15803d;border-color:#86efac;background:#f0fdf4;}
.qma-badge.warn{color:#b45309;border-color:#fcd34d;background:#fffbeb;}
.qma-badge.off{color:#64748b;}
.qma-actions{display:flex;gap:8px;flex-wrap:wrap;margin:10px 0 4px;}
.qma-btn{padding:7px 14px;border-radius:7px;border:1px solid var(--alife-border,#cbd5e1);background:var(--alife-bg,#fff);color:var(--alife-text,#1e293b);cursor:pointer;font-size:13px;font-weight:500;}
.qma-btn.primary{background:#2563eb;color:#fff;border-color:#2563eb;}
.qma-btn.danger{background:#dc2626;color:#fff;border-color:#dc2626;}
.qma-btn:disabled{opacity:.45;cursor:not-allowed;}
.qma-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(260px,1fr));gap:10px;}
.qma-field{display:flex;flex-direction:column;gap:4px;margin-bottom:8px;}
.qma-field input[type=text],.qma-field input[type=number]{padding:6px 10px;border-radius:6px;border:1px solid var(--alife-border,#cbd5e1);background:var(--alife-bg,#fff);color:var(--alife-text,#1e293b);font-size:13px;}
.qma-checks{display:flex;flex-wrap:wrap;gap:10px;margin-top:6px;}
.qma-chip{display:inline-flex;align-items:center;gap:6px;padding:5px 11px;border-radius:8px;border:1px solid var(--alife-border,#cbd5e1);background:var(--alife-bg,#fff);cursor:pointer;font-size:13px;}
.qma-dot{width:8px;height:8px;border-radius:50%;display:inline-block;}
.qma-cov-row{padding:8px 0;border-top:1px dashed var(--alife-border,#e2e8f0);}
.qma-cov-row:first-of-type{border-top:none;}
.qma-cov-top{display:flex;justify-content:space-between;align-items:center;gap:8px;flex-wrap:wrap;margin-bottom:5px;font-size:13px;}
.qma-track{position:relative;height:8px;border-radius:999px;background:var(--alife-border,#e2e8f0);overflow:hidden;}
.qma-bar{position:absolute;top:0;bottom:0;border-radius:999px;min-width:4%;}
.qma-details{margin-top:8px;padding:6px 10px;border-radius:8px;border:1px dashed var(--alife-border,#cbd5e1);background:var(--alife-bg,#fff);}
.qma-details summary{cursor:pointer;font-size:12.5px;color:var(--alife-text-muted,#64748b);user-select:none;}
.qma-log{background:var(--alife-bg,#fff);border:1px solid var(--alife-border,#e2e8f0);padding:10px;border-radius:8px;min-height:260px;max-height:500px;overflow:auto;font-size:12px;margin:0;line-height:1.55;}
";

    protected override void BuildRenderTree(RenderTreeBuilder b)
    {
        seq = 0;
        b.OpenElement(seq++, "style");
        b.AddContent(seq++, Css);
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "qma-wrap");

        var overview = Module?.Inspect();
        bool busy = overview?.Scanning == true;

        // 1. Header & Actions
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "qma-card");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "qma-header");
        Text(b, "h3", "群媒体追溯留档", "qma-title");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "qma-badges");
        Badge(b, overview?.Connected == true ? "QQ 在线" : "QQ 未连接", overview?.Connected == true ? "ok" : "off");
        Badge(b, busy ? "任务运行中" : (overview?.Status ?? "未激活"), busy ? "warn" : "ok");
        b.CloseElement();
        b.CloseElement();

        Text(b, "div", "按「保存根目录 / 群号 / 媒体类型」分类留档，附带转存信息.jsonl；支持实时监听、启动补录与向前追溯。");

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "qma-actions");
        Button(b, "向前历史追溯", "qma-btn primary", Module == null || busy, () => Module?.StartBackwardTrace());
        Button(b, "立即增量补录", "qma-btn", Module == null || busy, () => Module?.StartCatchup(false));
        Button(b, "立即同步群文件", "qma-btn", Module == null || busy, () => Module?.StartGroupFilesSync());
        Button(b, "立即低开销去重", "qma-btn", Module == null || busy, () => Module?.StartDiskDeduplicate(false));
        Button(b, "停止当前任务", "qma-btn danger", Module == null || !busy, () => Module?.StopScan());
        Button(b, "刷新状态", "qma-btn", false, () => StateHasChanged());
        Button(b, "打开保存目录", "qma-btn", Module == null, () => Module?.OpenSaveFolder());
        b.CloseElement();
        if (overview != null)
        {
            Text(b, "div", $"定时去重：上次 {overview.LastDedupTime}（{overview.LastDedupSummary}） ｜ 下次预计：{overview.NextDedupTime}", "font-size:12.5px;color:var(--alife-text-muted,#64748b);margin-top:6px;");
        }
        b.CloseElement();

        // 2. Configuration Card
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "qma-card");
        Toggle(b, "启用群媒体追溯留档", Configuration.Enabled, v => Configuration.Enabled = v);

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "qma-grid");
        TextInput(b, "保存根目录", Configuration.SaveRoot, v => Configuration.SaveRoot = v);
        TextInput(b, "监听与追溯群号（逗号分隔）", Configuration.Groups, v => Configuration.Groups = v);
        TextInput(b, "去重主群号（重复时优先保留，留空取首个）", Configuration.PrimaryGroup, v => Configuration.PrimaryGroup = v);
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "style", "margin:8px 0 4px;font-weight:500");
        b.AddContent(seq++, "媒体类型开关（未勾选类型将在下方时间段面板中自动折叠）：");
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "qma-checks");
        ChipToggle(b, "普通图片", MediaKind.Image, Configuration.SaveImages, v => Configuration.SaveImages = v);
        ChipToggle(b, "动图 (GIF)", MediaKind.Gif, Configuration.SaveGifs, v => Configuration.SaveGifs = v);
        ChipToggle(b, "表情包", MediaKind.EmojiPack, Configuration.SaveEmojiPacks, v => Configuration.SaveEmojiPacks = v);
        ChipToggle(b, "视频", MediaKind.Video, Configuration.SaveVideos, v => Configuration.SaveVideos = v);
        ChipToggle(b, "合并转发", MediaKind.Forward, Configuration.SaveForwards, v => Configuration.SaveForwards = v);
        ChipToggle(b, "群文件", MediaKind.GroupFile, Configuration.SaveGroupFiles, v => Configuration.SaveGroupFiles = v);
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "style", "margin-top:10px");
        Toggle(b, "群文件仅保存图片 / 动图 / 视频媒体（不勾选则保存全部群文件）", Configuration.GroupFileMediaOnly, v => Configuration.GroupFileMediaOnly = v);
        Toggle(b, "已下载记录去重（开启后即使删除本地文件，补录也不重新下载）", Configuration.DeduplicateByRecord, v => Configuration.DeduplicateByRecord = v);
        Toggle(b, "每次启动 / QQ 重连后自动增量补录离线缺口", Configuration.AutoCatchupOnStartup, v => Configuration.AutoCatchupOnStartup = v);
        b.CloseElement();

        b.OpenElement(seq++, "details");
        b.AddAttribute(seq++, "class", "qma-details");
        Text(b, "summary", "高级参数设置（翻页数量、间隔与文件大小上限）");
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "qma-grid");
        b.AddAttribute(seq++, "style", "margin-top:8px");
        Number(b, "每页消息数 (5–50)", Configuration.HistoryPageSize, v => Configuration.HistoryPageSize = (int)v, 5, 50);
        Number(b, "单次最多翻页数 (0=不限)", Configuration.HistoryMaxPages, v => Configuration.HistoryMaxPages = (int)v, 0, 5000);
        Number(b, "翻页间隔 (毫秒)", Configuration.HistoryPageDelayMs, v => Configuration.HistoryPageDelayMs = (int)v, 100, 5000);
        Number(b, "单文件上限 (MB)", Configuration.MaxFileMb, v => Configuration.MaxFileMb = (int)v, 1, 1024);
        Number(b, "定时低开销去重间隔 (小时，0=仅手动)", Configuration.DeduplicateIntervalHours, v => Configuration.DeduplicateIntervalHours = (int)v, 0, 720);
        b.CloseElement();
        b.CloseElement();

        Text(b, "div", "提示：修改配置后请点击右上角「保存配置」使设置生效。", "color:var(--alife-text-muted,#64748b);font-size:12px;margin-top:8px;");
        b.CloseElement();

        // 3. Per-Group Coverage Progress Bars
        if (overview != null)
        {
            if (overview.Groups.Length > 0)
            {
                foreach (var g in overview.Groups)
                {
                    RenderGroupCard(b, g);
                }
            }
            else
            {
                b.OpenElement(seq++, "div");
                b.AddAttribute(seq++, "class", "qma-card");
                Text(b, "div", "尚未配置群号。请在上方填入要追溯与监听的群号并保存配置。");
                b.CloseElement();
            }

            if (overview.Logs.Length > 0)
            {
                b.OpenElement(seq++, "div");
                b.AddAttribute(seq++, "class", "qma-card");
                b.OpenElement(seq++, "details");
                b.AddAttribute(seq++, "open", true);
                Text(b, "summary", $"最近运行日志（{overview.Logs.Length} 条）");
                b.OpenElement(seq++, "pre");
                b.AddAttribute(seq++, "class", "qma-log");
                b.AddContent(seq++, string.Join("\n", overview.Logs));
                b.CloseElement();
                b.CloseElement();
                b.CloseElement();
            }
        }
        else
        {
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "qma-card");
            Text(b, "div", "模块尚未在当前角色中激活；启用后可在此查看各媒体类型备份时间段与运行状态。");
            b.CloseElement();
        }

        b.CloseElement();
    }

    void RenderGroupCard(RenderTreeBuilder b, GroupArchiveStatus g)
    {
        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "qma-card");

        var allTimes = g.Coverages
            .SelectMany(c => new[] { c.EarliestTime, c.LatestTime })
            .Concat(new[] { g.Cursor.EarliestTime, g.Cursor.LatestTime })
            .Where(t => t > 0)
            .ToArray();
        long minTime = allTimes.Length > 0 ? allTimes.Min() : 0;
        long maxTime = allTimes.Length > 0 ? allTimes.Max() : 0;

        long groupTotalBytes = g.Coverages.Sum(c => c.TotalBytes);
        long groupTotalCount = g.Coverages.Sum(c => c.TotalSaved);

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "qma-header");
        string tail = g.Cursor.HistoryExhausted ? "（已追溯至尽头）" : "";
        Text(b, "strong", $"群 {g.GroupId} {tail} · 共 {groupTotalCount} 个（{MediaArchiver.FormatBytes(groupTotalBytes)}）");
        string spanText = minTime > 0 ? $"已知跨度：{FormatTime(minTime)} ~ {FormatTime(maxTime)}" : "尚未开始记录";
        Text(b, "span", $"{spanText} ｜ 水位 seq {g.Cursor.EarliestSeq} ~ {g.Cursor.LatestSeq}", "font-size:12px;color:var(--alife-text-muted,#64748b);");
        b.CloseElement();

        var enabledList = new List<MediaCoverage>();
        var disabledList = new List<MediaCoverage>();
        foreach (var cov in g.Coverages)
        {
            if (MediaExtractor.IsKindEnabled(Configuration, cov.Kind))
                enabledList.Add(cov);
            else
                disabledList.Add(cov);
        }

        foreach (var cov in enabledList)
        {
            RenderCoverageRow(b, cov, minTime, maxTime);
        }

        if (disabledList.Count > 0)
        {
            b.OpenElement(seq++, "details");
            b.AddAttribute(seq++, "class", "qma-details");
            Text(b, "summary", $"未开启存储的类型（{disabledList.Count} 项已折叠，点击展开查看历史记录）");
            foreach (var cov in disabledList)
            {
                RenderCoverageRow(b, cov, minTime, maxTime);
            }
            b.CloseElement();
        }

        b.CloseElement();
    }

    void RenderCoverageRow(RenderTreeBuilder b, MediaCoverage cov, long minTime, long maxTime)
    {
        string color = KindColor(cov.Kind);
        bool hasRange = cov.EarliestTime > 0 && cov.LatestTime > 0;
        double leftPct = 0;
        double widthPct = 0;
        if (hasRange && maxTime > minTime)
        {
            long span = maxTime - minTime;
            leftPct = Math.Clamp((cov.EarliestTime - minTime) * 100.0 / span, 0, 96);
            widthPct = Math.Clamp((cov.LatestTime - cov.EarliestTime) * 100.0 / span, 4, 100 - leftPct);
        }
        else if (hasRange)
        {
            leftPct = 0;
            widthPct = 100;
        }

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "qma-cov-row");

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "qma-cov-top");
        b.OpenElement(seq++, "span");
        b.OpenElement(seq++, "span");
        b.AddAttribute(seq++, "class", "qma-dot");
        b.AddAttribute(seq++, "style", $"background:{color};margin-right:6px;");
        b.CloseElement();
        b.AddContent(seq++, $"{ArchiveStore.KindLabel(cov.Kind)}（已存 {cov.TotalSaved} · {MediaArchiver.FormatBytes(cov.TotalBytes)}）");
        b.CloseElement();

        string rangeText = hasRange ? $"{FormatTime(cov.EarliestTime)} ~ {FormatTime(cov.LatestTime)}" : "尚未覆盖";
        Text(b, "span", rangeText, "font-size:12px;color:var(--alife-text-muted,#64748b);");
        b.CloseElement();

        b.OpenElement(seq++, "div");
        b.AddAttribute(seq++, "class", "qma-track");
        if (hasRange)
        {
            b.OpenElement(seq++, "div");
            b.AddAttribute(seq++, "class", "qma-bar");
            b.AddAttribute(seq++, "style", $"left:{leftPct:F1}%;width:{widthPct:F1}%;background:{color};");
            b.CloseElement();
        }
        b.CloseElement();

        b.CloseElement();
    }

    void Text(RenderTreeBuilder b, string tag, string value, string? extraClassOrStyle = null)
    {
        b.OpenElement(seq++, tag);
        if (!string.IsNullOrEmpty(extraClassOrStyle))
        {
            if (extraClassOrStyle.Contains(':'))
                b.AddAttribute(seq++, "style", extraClassOrStyle);
            else
                b.AddAttribute(seq++, "class", extraClassOrStyle);
        }
        b.AddContent(seq++, value);
        b.CloseElement();
    }

    void Badge(RenderTreeBuilder b, string text, string cls)
    {
        b.OpenElement(seq++, "span");
        b.AddAttribute(seq++, "class", "qma-badge " + cls);
        b.AddContent(seq++, text);
        b.CloseElement();
    }

    void Toggle(RenderTreeBuilder b, string name, bool value, Action<bool> set)
    {
        b.OpenElement(seq++, "label");
        b.AddAttribute(seq++, "style", "display:flex;align-items:center;gap:6px;margin:5px 0;cursor:pointer");
        b.OpenElement(seq++, "input");
        b.AddAttribute(seq++, "type", "checkbox");
        b.AddAttribute(seq++, "checked", value);
        b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e => set(e.Value is true)));
        b.CloseElement();
        b.AddContent(seq++, name);
        b.CloseElement();
    }

    void ChipToggle(RenderTreeBuilder b, string name, MediaKind kind, bool value, Action<bool> set)
    {
        b.OpenElement(seq++, "label");
        b.AddAttribute(seq++, "class", "qma-chip");
        b.OpenElement(seq++, "input");
        b.AddAttribute(seq++, "type", "checkbox");
        b.AddAttribute(seq++, "checked", value);
        b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e => set(e.Value is true)));
        b.CloseElement();
        b.OpenElement(seq++, "span");
        b.AddAttribute(seq++, "class", "qma-dot");
        b.AddAttribute(seq++, "style", $"background:{KindColor(kind)}");
        b.CloseElement();
        b.AddContent(seq++, name);
        b.CloseElement();
    }

    void TextInput(RenderTreeBuilder b, string name, string value, Action<string> set)
    {
        b.OpenElement(seq++, "label");
        b.AddAttribute(seq++, "class", "qma-field");
        Text(b, "span", name);
        b.OpenElement(seq++, "input");
        b.AddAttribute(seq++, "type", "text");
        b.AddAttribute(seq++, "value", value);
        b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e => set(e.Value?.ToString() ?? "")));
        b.CloseElement();
        b.CloseElement();
    }

    void Number(RenderTreeBuilder b, string name, long value, Action<long> set, long min, long max)
    {
        b.OpenElement(seq++, "label");
        b.AddAttribute(seq++, "class", "qma-field");
        Text(b, "span", name);
        b.OpenElement(seq++, "input");
        b.AddAttribute(seq++, "type", "number");
        b.AddAttribute(seq++, "min", min);
        b.AddAttribute(seq++, "max", max);
        b.AddAttribute(seq++, "value", value);
        b.AddAttribute(seq++, "onchange", EventCallback.Factory.Create<ChangeEventArgs>(this, e =>
        {
            if (long.TryParse(e.Value?.ToString(), out var n)) set(Math.Clamp(n, min, max));
        }));
        b.CloseElement();
        b.CloseElement();
    }

    void Button(RenderTreeBuilder b, string label, string cls, bool disabled, Action onClick)
    {
        b.OpenElement(seq++, "button");
        b.AddAttribute(seq++, "type", "button");
        b.AddAttribute(seq++, "class", cls);
        b.AddAttribute(seq++, "disabled", disabled);
        b.AddAttribute(seq++, "onclick", EventCallback.Factory.Create(this, onClick));
        b.AddContent(seq++, label);
        b.CloseElement();
    }
}
