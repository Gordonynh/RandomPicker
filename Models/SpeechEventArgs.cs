using System;

namespace ClassIsland.RandomPicker.Models;

/// <summary>
/// 一次朗读的状态变化。自动化触发器订阅它，规则读服务端的状态字段。
/// </summary>
public sealed class SpeechEventArgs : EventArgs
{
    /// <summary>这次朗读的文本（抽人选填的是名字，试听填的是示例）。</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>"started" / "finished" / "cancelled"。</summary>
    public string State { get; init; } = "started";

    /// <summary>状态变化的时间。</summary>
    public DateTimeOffset Time { get; init; } = DateTimeOffset.Now;
}
