using System;

namespace ClassIsland.RandomPicker.Models;

/// <summary>
/// 名单档案发生变化时带给自动化触发器的上下文：哪份档案、第几份、哪个文件。
/// 档案切换和内容重新载入共用这一种参数。
/// </summary>
public sealed class RosterEventArgs : EventArgs
{
    /// <summary>档案的显示名。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>档案的 1 基序号。</summary>
    public int Index { get; init; }

    /// <summary>档案对应的名单文件名（不含目录）。</summary>
    public string FileName { get; init; } = string.Empty;

    /// <summary>名单文件的完整路径。</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>变化来源：window / settings / url / automation / file 等。</summary>
    public string Origin { get; init; } = string.Empty;
}
