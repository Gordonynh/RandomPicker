namespace ClassIsland.RandomPicker.Models;

/// <summary>
/// 档案类触发器用的设置：留空表示不限定档案，只按事件本身触发。
/// </summary>
public sealed class PickerRosterMatchSettings
{
    /// <summary>档案显示名。空 = 任意档案。</summary>
    public string RosterProfile { get; set; } = string.Empty;
}

/// <summary>
/// 「当抽中指定名字时」触发器 / 「最近抽中的人是」规则用的设置。
/// </summary>
/// <remarks>
/// 属性一律用 string / int / bool，不用枚举：ClassIsland 把行动、规则的设置按
/// <c>JsonElement</c> 存进自动化配置，反序列化时枚举容易因为写成字符串而失配。
/// </remarks>
public sealed class PickerNameMatchSettings
{
    /// <summary>要匹配的名字。多个用英文逗号、中文顿号或换行分隔，任一命中就算命中。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>"exact" = 完全相等；"contains" = 名字里包含这段文字。</summary>
    public string MatchMode { get; set; } = "exact";

    /// <summary>命中人数至少几个才触发。默认 1。</summary>
    public int MinCount { get; set; } = 1;
}

/// <summary>
/// 抽选类「行动」的设置。抽选类行动共用这一份设置，只是各自强制一种抽选方式。
/// </summary>
public sealed class PickerActionSettings
{
    /// <summary>"auto" / "roster" / "photo" / "group" / "mixed"。由行动自己覆盖，仅 auto 时读这里。</summary>
    public string Kind { get; set; } = "auto";

    /// <summary>一次抽几个人。拍照模式下是裁几个人像。</summary>
    public int Count { get; set; } = 1;

    /// <summary>"default" / "main" / "text"。</summary>
    public string Roster { get; set; } = "default";

    /// <summary>
    /// 指定档案名（用于「切换到指定档案」「按指定档案抽人」「重新载入指定档案」）。
    /// 空 = 当前档案；只影响那一次行动，不改用户的日常选择。
    /// </summary>
    public string RosterProfile { get; set; } = string.Empty;

    /// <summary>是否显示屏幕中央大字。</summary>
    public bool ShowCenterReveal { get; set; } = true;

    /// <summary>是否发送 ClassIsland 提醒。</summary>
    public bool ShowNotification { get; set; } = true;
}

/// <summary>
/// 「朗读一段文字」行动的设置。语音 / 语速 / 音量留空（0）表示跟随插件全局设置。
/// </summary>
public sealed class PickerSpeechActionSettings
{
    /// <summary>要读出来的文字。空 = 什么都不读。</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>语音名。空 = 用插件设置里的语音（没设则自动挑中文语音）。</summary>
    public string Voice { get; set; } = string.Empty;

    /// <summary>语速 -10~10。0 = 跟随插件设置。</summary>
    public int Rate { get; set; }

    /// <summary>音量 0~100。0 = 跟随插件设置。</summary>
    public int Volume { get; set; }
}

/// <summary>抽选类「规则」的设置。所有规则共用，各自只读自己关心的字段。</summary>
public sealed class PickerRuleSettings
{
    /// <summary>
    /// 档案名。「当前档案是」「最近一次抽选来自指定档案」
    /// 「指定档案剩余人数不超过」都读它；空视为不匹配。
    /// </summary>
    public string RosterProfile { get; set; } = string.Empty;

    /// <summary>「档案数量达到」规则的门槛；0 表示不成立。</summary>
    public int MinProfileCount { get; set; }

    /// <summary>名字匹配用，同 <see cref="PickerNameMatchSettings.Name"/>。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>"exact" / "contains"。</summary>
    public string MatchMode { get; set; } = "exact";

    /// <summary>抽选方式："any" / "roster" / "text" / "photo" / "multi"。</summary>
    public string Source { get; set; } = "any";

    /// <summary>本轮剩余人数上限；0 表示不限制。</summary>
    public int MaxRemaining { get; set; }

    /// <summary>「悬浮窗偏离默认位置」规则的距离阈值（像素）。0 = 只要挪动过就算偏离。</summary>
    public int MaxOffset { get; set; }

    /// <summary>「最近朗读内容包含」规则的关键词；空 = 不成立。</summary>
    public string SpeechText { get; set; } = string.Empty;
}
