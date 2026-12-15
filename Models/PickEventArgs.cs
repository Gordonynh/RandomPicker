using System;
using System.Collections.Generic;

namespace ClassIsland.RandomPicker.Models;

/// <summary>
/// 一次抽选完成后的结果。自动化触发器订阅它，规则读它，URL 接口也可以拿它回 JSON。
/// </summary>
/// <remarks>
/// 拍照抽人没有名字，<see cref="Names"/> 是空的，靠 <see cref="Source"/> 和
/// <see cref="DisplayText"/> 描述；名单抽人则是抽到的名字列表。
/// </remarks>
public sealed class PickEventArgs : EventArgs
{
    /// <summary>抽中的名字。拍照抽人时为空。</summary>
    public IReadOnlyList<string> Names { get; init; } = Array.Empty<string>();

    /// <summary>给用户看的一句话：名单抽人是「张三、李四」，拍照抽人是「从 32 人中抽取 2 人」。</summary>
    public string DisplayText { get; init; } = string.Empty;

    /// <summary>抽选来源。</summary>
    public PickSource Source { get; init; } = PickSource.Roster;

    /// <summary>抽选时生效的模式。</summary>
    public PickMode Mode { get; init; }

    /// <summary>这一抽一共抽了几个人（拍照时是裁出的人像数）。</summary>
    public int Count { get; init; } = 1;

    /// <summary>附带说明，比如从拍照失败退回名单的原因。</summary>
    public string? Note { get; init; }

    /// <summary>调用来源：window / uri / http / automation。</summary>
    public string Origin { get; init; } = "window";

    /// <summary>抽选发生的时间。</summary>
    public DateTimeOffset Time { get; init; } = DateTimeOffset.Now;

    /// <summary>
    /// 抽选当时的时间状态，例如「数学 · 上课」「课间」「放学」。
    /// 由宿主在发布事件前填上：课程服务取不到时写「未获取课程状态」。
    /// </summary>
    public string LessonState { get; set; } = string.Empty;

    /// <summary>
    /// 拍照抽人时保存下来的 B 版特写图片完整路径（聚焦抽中者）。
    /// 一次抽多人时按顺序排列；没开「保存照片」或不是拍照抽人时为空。
    /// </summary>
    public IReadOnlyList<string> PhotoPaths { get; init; } = Array.Empty<string>();

    /// <summary>拍照抽人时保存下来的 A 版整帧全图路径。</summary>
    public string? FullPhotoPath { get; init; }

    /// <summary>
    /// 这一抽实际用的是哪份名单档案的显示名（拍照抽人为空）。
    /// 自动化「当指定档案抽人时」和规则「最近一次抽选来自指定档案」读它。
    /// </summary>
    public string RosterName { get; init; } = string.Empty;

    /// <summary>这一抽用的档案序号（1 基）；没关联档案时为 0。</summary>
    public int RosterIndex { get; init; }

    /// <summary>这一抽用的名单文件名，仅用于排查。</summary>
    public string RosterFileName { get; init; } = string.Empty;

    /// <summary>这一抽实际是否朗读名字（已合并 URL 的 speech=0/1 覆盖）。</summary>
    public bool? SpeechEnabled { get; init; }

    /// <summary>这一抽实际用的朗读语音；空 = 插件设置。</summary>
    public string? SpeechVoice { get; init; }

    /// <summary>这一抽实际用的朗读语速；null = 插件设置。</summary>
    public int? SpeechRate { get; init; }

    /// <summary>这一抽实际用的朗读音量；null = 插件设置。</summary>
    public int? SpeechVolume { get; init; }

    /// <summary>一次抽了多个人吗。</summary>
    public bool IsMulti => Count > 1;
}
