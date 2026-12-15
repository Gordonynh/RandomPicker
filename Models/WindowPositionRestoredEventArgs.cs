using System;

namespace ClassIsland.RandomPicker.Models;

/// <summary>
/// 悬浮窗位置被还原时广播出去的上下文，自动化「当位置还原时」触发器据此判断来源。
/// </summary>
public sealed class WindowPositionRestoredEventArgs : EventArgs
{
    /// <summary>
    /// 触发还原的原因：<c>manual</c> 手动/设置页、<c>break</c> 下课、
    /// <c>schedule</c> 定时、<c>idle</c> 闲置、<c>automation</c> 自动化行动。
    /// </summary>
    public string Reason { get; init; } = "manual";
}
