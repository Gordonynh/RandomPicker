using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace ClassIsland.RandomPicker.Models;

/// <summary>
/// 一条抽选记录。字段刻意保持平铺：直接打开 JSON 能读懂，导出 CSV 也能一列对一列。
/// </summary>
/// <remarks>
/// 拍照抽人没有名字，<see cref="Names"/> 为空，<see cref="DisplayText"/> 记的是
/// 「从 N 人中抽取 M 人」；这时 <see cref="PhotoPaths"/> 会带上 B 版特写图片的完整路径，
/// 方便事后回看抽到的到底是谁。所有内容只写在本机插件配置目录，不上传。
/// </remarks>
public sealed class PickRecord
{
    /// <summary>抽选发生的本地时间，<c>yyyy-MM-dd HH:mm:ss</c>。</summary>
    public string Time { get; set; } = string.Empty;

    /// <summary>抽中的名字，多个用「、」连接；拍照抽人时为空。</summary>
    public string Names { get; set; } = string.Empty;

    /// <summary>抽选结果的原始展示文本（大字上那句话）。</summary>
    public string DisplayText { get; set; } = string.Empty;

    /// <summary>抽选时的时间状态，例如「数学 · 上课」「课间」「放学」。</summary>
    public string LessonState { get; set; } = string.Empty;

    /// <summary>抽选方式：名单抽人 / 文字名单 / 拍照抽人 / 小组抽选。</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>当时生效的抽选模式：随机抽选 / 本轮不重复 / 拍照抽人 / 小组抽选 / 混合抽人。</summary>
    public string Mode { get; set; } = string.Empty;

    /// <summary>这一抽一共抽了几个人（拍照时是裁出的人像数）。</summary>
    public int Count { get; set; } = 1;

    /// <summary>调用来源：window / uri / http / automation。</summary>
    public string Origin { get; set; } = string.Empty;

    /// <summary>附带说明，例如从拍照失败退回名单的原因。</summary>
    public string Note { get; set; } = string.Empty;

    /// <summary>
    /// B 版特写图片的完整路径（聚焦抽中者那张）。一次抽多人时按顺序排列；
    /// 只有拍照抽人且开启「保存照片」时才有内容。
    /// </summary>
    public List<string> PhotoPaths { get; set; } = new();

    /// <summary>A 版整帧全图的完整路径。</summary>
    public string? FullPhotoPath { get; set; }

    #region 只给界面用的派生字段

    [JsonIgnore]
    public bool HasPhotos => PhotoPaths.Count > 0 || !string.IsNullOrEmpty(FullPhotoPath);

    /// <summary>有没有 B 版特写路径（列表显隐只看它，不把 A 版全图混进来）。</summary>
    [JsonIgnore]
    public bool HasCloseups => PhotoPaths.Count > 0;

    [JsonIgnore]
    public string PhotoPathsText => string.Join("\n", PhotoPaths);

    /// <summary>列表里显示的名字；拍照抽人时退回展示文本，不会出现一行空白。</summary>
    [JsonIgnore]
    public string DisplayNames => string.IsNullOrWhiteSpace(Names) ? DisplayText : Names;

    [JsonIgnore]
    public string RowTitle => $"{Time}　{DisplayNames}";

    [JsonIgnore]
    public string DetailLine =>
        $"{LessonState}　·　{Source}　·　{Mode}　·　{Count} 人　·　来自 {Origin}" +
        (string.IsNullOrWhiteSpace(Note) ? string.Empty : "　·　" + Note);

    [JsonIgnore]
    public bool HasFullPhoto => !string.IsNullOrEmpty(FullPhotoPath);

    #endregion
}
