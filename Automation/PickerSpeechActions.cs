using System;
using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using ClassIsland.RandomPicker.Models;
using ClassIsland.RandomPicker.Services;

namespace ClassIsland.RandomPicker.Automation;

/// <summary>朗读类行动共用的参数解析：0 / 空表示跟随插件全局设置。</summary>
internal static class SpeechActionHelper
{
    internal static void Speak(PickerHostService host, string? text, string? voice, int rate, int volume)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        host.Speech.Enqueue(text!, rate, volume, voice);
    }

    internal static (string Voice, int Rate, int Volume) Resolve(
        PickerHostService host, PickerSpeechActionSettings settings) =>
        (string.IsNullOrWhiteSpace(settings.Voice) ? host.Settings.SpeechVoiceName : settings.Voice,
         settings.Rate == 0 ? host.Settings.SpeechRate : Math.Clamp(settings.Rate, -10, 10),
         settings.Volume <= 0 ? host.Settings.SpeechVolume : Math.Clamp(settings.Volume, 0, 100));
}

/// <summary>按设定的文字朗读一遍，可单独指定语音 / 语速 / 音量。</summary>
[ActionInfo("gordon.randompicker.action.speak", "朗读一段文字", "\uE8A5",
    defaultGroupToMenu: "语音朗读")]
public sealed class SpeakTextAction(PickerHostService host) : ActionBase<PickerSpeechActionSettings>
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        var settings = Settings ?? new PickerSpeechActionSettings();
        var (voice, rate, volume) = SpeechActionHelper.Resolve(host, settings);
        SpeechActionHelper.Speak(host, settings.Text, voice, rate, volume);
    }
}

/// <summary>把最近一次抽中的名字再念一遍（拍照抽人没有名字，什么也不做）。</summary>
[ActionInfo("gordon.randompicker.action.speakLast", "朗读最近抽中的名字", "\uE8A5",
    defaultGroupToMenu: "语音朗读")]
public sealed class SpeakLastPickAction(PickerEventService events, PickerHostService host) : ActionBase
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        var names = events.LastPick?.Names;
        if (names is null || names.Count == 0)
        {
            return;
        }

        SpeechActionHelper.Speak(host, string.Join("、", names),
            host.Settings.SpeechVoiceName, host.Settings.SpeechRate, host.Settings.SpeechVolume);
    }
}

/// <summary>打开「名单抽中后朗读名字」，立即生效并写入设置。</summary>
[ActionInfo("gordon.randompicker.action.speechOn", "开启抽中后朗读", "\uE8A5",
    defaultGroupToMenu: "语音朗读")]
public sealed class EnableSpeechAction(PickerHostService host) : ActionBase
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        host.Settings.EnableSpeechOnPick = true;
        host.SaveSettings();
    }
}

/// <summary>关闭「名单抽中后朗读名字」，同时打断正在念的内容。</summary>
[ActionInfo("gordon.randompicker.action.speechOff", "关闭抽中后朗读", "\uE8A5",
    defaultGroupToMenu: "语音朗读")]
public sealed class DisableSpeechAction(PickerHostService host) : ActionBase
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        host.Settings.EnableSpeechOnPick = false;
        host.SaveSettings();
        host.Speech.Cancel();
    }
}

/// <summary>只打断当前朗读，不改变朗读开关。</summary>
[ActionInfo("gordon.randompicker.action.speechStop", "打断朗读", "\uE8A5",
    defaultGroupToMenu: "语音朗读")]
public sealed class StopSpeechAction(PickerHostService host) : ActionBase
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        host.Speech.Cancel();
    }
}
