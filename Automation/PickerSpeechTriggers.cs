using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using ClassIsland.RandomPicker.Models;
using ClassIsland.RandomPicker.Services;

namespace ClassIsland.RandomPicker.Automation;

/// <summary>
/// 朗读状态触发器的共同骨架。朗读跑在后台线程，状态事件由 PickerSpeechService
/// 切回 UI 线程后才广播，触发器这里的处理和抽选触发器一致。
/// </summary>
public abstract class SpeechTriggerBase(PickerSpeechService speech) : TriggerBase
{
    public override void Loaded() => speech.StateChanged += OnStateChanged;

    public override void UnLoaded() => speech.StateChanged -= OnStateChanged;

    private void OnStateChanged(object? sender, SpeechEventArgs e)
    {
        if (ShouldFire(e))
        {
            Trigger();
        }
    }

    protected abstract bool ShouldFire(SpeechEventArgs e);
}

/// <summary>开始朗读时（抽中名字、试听、行动朗读都一样）。</summary>
[TriggerInfo("gordon.randompicker.trigger.speechStarted", "开始朗读时", "\uE8A5")]
public sealed class SpeechStartedTrigger(PickerSpeechService speech) : SpeechTriggerBase(speech)
{
    protected override bool ShouldFire(SpeechEventArgs e) => e.State == "started";
}

/// <summary>一句朗读自然念完时。</summary>
[TriggerInfo("gordon.randompicker.trigger.speechFinished", "朗读完成时", "\uE8A5")]
public sealed class SpeechFinishedTrigger(PickerSpeechService speech) : SpeechTriggerBase(speech)
{
    protected override bool ShouldFire(SpeechEventArgs e) => e.State == "finished";
}

/// <summary>朗读被新一轮抽人、打断行动或关闭朗读打断时。</summary>
[TriggerInfo("gordon.randompicker.trigger.speechCancelled", "朗读被打断时", "\uE8A5")]
public sealed class SpeechCancelledTrigger(PickerSpeechService speech) : SpeechTriggerBase(speech)
{
    protected override bool ShouldFire(SpeechEventArgs e) => e.State == "cancelled";
}

/// <summary>朗读内容匹配指定文字时（支持多个关键词、包含匹配）。</summary>
[TriggerInfo("gordon.randompicker.trigger.speechText", "朗读内容包含指定文字时", "\uE8A5")]
public sealed class SpeechTextTrigger(PickerSpeechService speech)
    : TriggerBase<PickerNameMatchSettings>
{
    public override void Loaded() => speech.StateChanged += OnStateChanged;

    public override void UnLoaded() => speech.StateChanged -= OnStateChanged;

    private void OnStateChanged(object? sender, SpeechEventArgs e)
    {
        var settings = Settings;
        if (settings is null || e.State != "started")
        {
            return;
        }

        if (PickerMatch.AnyName(new[] { e.Text }, settings.Name, settings.MatchMode, 1))
        {
            Trigger();
        }
    }
}
