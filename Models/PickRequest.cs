using System;

namespace ClassIsland.RandomPicker.Models;

/// <summary>这一抽是从哪儿来的。</summary>
public enum PickSource
{
    /// <summary>主名单（名单.txt）。</summary>
    Roster,

    /// <summary>拍照模式下混入文字、或单独指定的「名单-文字.txt」。</summary>
    Text,

    /// <summary>摄像头拍照，抽的是画面里的人脸。</summary>
    Photo,

    /// <summary>按小组抽，抽中的是一组人。</summary>
    Group
}

/// <summary>这一抽走哪条路。</summary>
public enum PickKind
{
    /// <summary>跟随插件当前模式（悬浮窗点击走这条）。</summary>
    Auto,

    /// <summary>强制按名单抽。</summary>
    Roster,

    /// <summary>强制拍照抽人。</summary>
    Photo,

    /// <summary>强制抽小组。</summary>
    Group,

    /// <summary>强制走混合模式（每次随机决定拍照还是名单）。</summary>
    Mixed
}

/// <summary>文字抽选用哪份名单。</summary>
public enum PickRosterSource
{
    /// <summary>跟随插件设置（拍照模式可能用单独名单）。</summary>
    Default,

    /// <summary>强制用主名单。</summary>
    Main,

    /// <summary>强制用文字名单。</summary>
    Text
}

/// <summary>
/// 一次抽选请求。悬浮窗点击、URL、本地 HTTP、自动化动作都归一到这一个对象上。
/// </summary>
/// <remarks>
/// 可空字段表示「跟随插件设置」，不覆盖用户的日常选择；外部调用只写自己关心的项。
/// </remarks>
public sealed class PickRequest
{
    /// <summary>抽选方式。Auto = 用当前设置里的模式。</summary>
    public PickKind Kind { get; init; } = PickKind.Auto;

    /// <summary>只覆盖「名单抽选」时的模式（Random / NoRepeat）；null = 跟随设置。</summary>
    public PickMode? Mode { get; init; }

    /// <summary>一次抽几个人。小于 1 时按 1 处理；拍照模式下表示一次裁几个人像。</summary>
    public int Count { get; init; } = 1;

    /// <summary>文字抽选用哪份名单。</summary>
    public PickRosterSource Roster { get; init; } = PickRosterSource.Default;

    /// <summary>
    /// 指定用哪份名单档案抽一次（按显示名，大小写不敏感）。
    /// 空 = 用当前档案；只影响这一抽，不会切换用户的当前档案。
    /// </summary>
    public string? RosterProfile { get; init; }

    /// <summary>是否弹中央大字。null = 跟随设置。</summary>
    public bool? ShowCenterReveal { get; init; }

    /// <summary>是否发 ClassIsland 提醒。null = 跟随设置。</summary>
    public bool? ShowNotification { get; init; }

    /// <summary>这一抽是否朗读名字。null = 跟随插件设置；URL 的 speech=0/1 写这里。</summary>
    public bool? SpeechEnabled { get; init; }

    /// <summary>这一抽临时指定朗读语音；空 = 跟随设置。</summary>
    public string? SpeechVoice { get; init; }

    /// <summary>这一抽临时指定语速（-10~10）；null = 跟随设置。</summary>
    public int? SpeechRate { get; init; }

    /// <summary>这一抽临时指定音量（0~100）；null = 跟随设置。</summary>
    public int? SpeechVolume { get; init; }

    /// <summary>
    /// 拍照模式下是否按「混入文字抽选」的概率改抽名字。
    /// 悬浮窗点击为 true；外部明确指定拍照时关掉，避免调用方要拍照却拿到文字。
    /// </summary>
    public bool HonorPhotoTextChance { get; init; } = true;

    /// <summary>调用来源，仅用于事件与日志：window / uri / http / automation。</summary>
    public string Origin { get; init; } = "window";

    /// <summary>
    /// 调用方是否明确写了人数。
    /// </summary>
    /// <remarks>
    /// URL 的 <c>?count=</c>、<c>/multi</c>、<c>/photomulti</c> 和填了人数的自动化行动为 true；
    /// 悬浮窗点击为 false，这时拍照会按设置里的「一次抽几人」补齐。
    /// 没有这个标记就无法区分「想要 1 人」和「没写、跟设置走」。
    /// </remarks>
    public bool CountSpecified { get; init; }

    /// <summary>悬浮窗点击用的默认请求。</summary>
    public static PickRequest FromWindow() => new() { Origin = "window" };

    /// <summary>把人数规范到 1~名单上限之间。</summary>
    public int NormalizedCount(int maxCount) =>
        Math.Clamp(Count <= 0 ? 1 : Count, 1, Math.Max(1, maxCount));

    /// <summary>
    /// 复制一份请求，只改动显式传入的项。用于宿主在分流时补人数、关掉混入文字概率、
    /// 或给名单侧临时指定不重复模式，不改动调用方拿到的原对象。
    /// </summary>
    public PickRequest With(int? count = null, PickKind? kind = null, PickMode? mode = null,
        bool? honorPhotoTextChance = null, string? rosterProfile = null,
        bool? speechEnabled = null, string? speechVoice = null,
        int? speechRate = null, int? speechVolume = null) => new()
    {
        Kind = kind ?? Kind,
        Mode = mode ?? Mode,
        Count = count ?? Count,
        Roster = Roster,
        RosterProfile = rosterProfile ?? RosterProfile,
        ShowCenterReveal = ShowCenterReveal,
        ShowNotification = ShowNotification,
        SpeechEnabled = speechEnabled ?? SpeechEnabled,
        SpeechVoice = speechVoice ?? SpeechVoice,
        SpeechRate = speechRate ?? SpeechRate,
        SpeechVolume = speechVolume ?? SpeechVolume,
        HonorPhotoTextChance = honorPhotoTextChance ?? HonorPhotoTextChance,
        Origin = Origin,
        CountSpecified = CountSpecified || count is not null
    };
}
