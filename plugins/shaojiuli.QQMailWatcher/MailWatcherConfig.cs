using System.ComponentModel;

namespace Local.QQMailWatcher;

public sealed class MailWatcherConfig
{
    [DisplayName("启用实时监听")]
    public bool Enabled { get; set; } = true;

    [DisplayName("目标 QQ 好友号")]
    public long TargetQq { get; set; } = 0;

    [DisplayName("发件人过滤（逗号分隔，留空监听全部）")]
    public string SenderFilter { get; set; } = "";

    [DisplayName("IMAP 服务器")]
    public string ImapHost { get; set; } = "imap.qq.com";

    [DisplayName("IMAP SSL 端口")]
    public int ImapPort { get; set; } = 993;

    [DisplayName("QQ 邮箱账号")]
    public string EmailAddress { get; set; } = "";

    [DisplayName("16 位 IMAP 授权码")]
    public string ImapAuthCode { get; set; } = "";

    [DisplayName("优先使用角色当前语言模型（灵枢，无需另填 Key）")]
    public bool UseCharacterModel { get; set; } = true;

    [DisplayName("备用翻译模型接口地址（OpenAI 兼容）")]
    public string LlmEndpoint { get; set; } = "https://api.openai.com/v1";

    [DisplayName("备用翻译模型 API Key")]
    public string LlmApiKey { get; set; } = "";

    [DisplayName("备用翻译模型名称")]
    public string LlmModel { get; set; } = "gpt-4o-mini";

    [DisplayName("翻译与时间换算提示词")]
    public string TranslatePrompt { get; set; } =
        "请将以下邮件内容完整、准确地翻译成中文，并明确指出邮件中提到的时间对应北京时间（UTC+8）是哪天几点几分。如果邮件中没有时间信息，请直接说明。";
}
