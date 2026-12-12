using System.ComponentModel;

namespace Local.QQMediaArchive;

public enum MediaKind
{
    Image,
    Gif,
    EmojiPack,
    Video,
    Forward,
    GroupFile
}

public sealed class ArchiveConfig
{
    [DisplayName("启用群媒体追溯留档")]
    public bool Enabled { get; set; } = true;

    [DisplayName("保存根目录")]
    public string SaveRoot { get; set; } = @"E:\Python\private\Alife\MediaArchive";

    [DisplayName("监听与追溯群号（逗号分隔）")]
    public string Groups { get; set; } = "";

    [DisplayName("去重优先保留的主群号（留空默认取群号列表第一个）")]
    public string PrimaryGroup { get; set; } = "";

    [DisplayName("保存普通图片")]
    public bool SaveImages { get; set; } = true;

    [DisplayName("保存动图（GIF）")]
    public bool SaveGifs { get; set; } = true;

    [DisplayName("保存表情包（商城/收藏表情）")]
    public bool SaveEmojiPacks { get; set; } = true;

    [DisplayName("保存视频")]
    public bool SaveVideos { get; set; } = true;

    [DisplayName("展开并保存合并转发中的媒体")]
    public bool SaveForwards { get; set; } = false;

    [DisplayName("保存群文件（独立时间线与目录）")]
    public bool SaveGroupFiles { get; set; } = true;

    [DisplayName("群文件仅保存图片/动图/视频媒体")]
    public bool GroupFileMediaOnly { get; set; } = false;

    [DisplayName("已下载记录去重（删除本地文件也不重下）")]
    public bool DeduplicateByRecord { get; set; } = true;

    [DisplayName("每次启动/重连自动增量补录")]
    public bool AutoCatchupOnStartup { get; set; } = true;

    [DisplayName("历史追溯每页消息数")]
    public int HistoryPageSize { get; set; } = 20;

    [DisplayName("单次手动追溯最多翻页数（0=直到尽头）")]
    public int HistoryMaxPages { get; set; } = 50;

    [DisplayName("历史翻页间隔（毫秒）")]
    public int HistoryPageDelayMs { get; set; } = 500;

    [DisplayName("单文件大小上限（MB）")]
    public int MaxFileMb { get; set; } = 150;

    [DisplayName("定时低开销去重间隔（小时，0=仅手动）")]
    public int DeduplicateIntervalHours { get; set; } = 24;
}
