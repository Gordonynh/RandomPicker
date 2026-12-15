using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Avalonia.Threading;
using ClassIsland.RandomPicker.Models;

namespace ClassIsland.RandomPicker.Services;

/// <summary>
/// 名单抽人抽中后朗读名字。用 Windows 自带的 SAPI 语音，通过反射调用，
/// 不引入额外 NuGet 依赖；系统没有 SAPI 时静默跳过，绝不影响抽选本身。
/// </summary>
/// <remarks>
/// 朗读放在一条后台 STA 线程上排队：SAPI 是 COM 组件，STA 最稳；
/// 同步朗读可以保证 COM 对象在读完之前不被回收，连续抽人也会按顺序读完。
/// </remarks>
public sealed class PickerSpeechService : IDisposable
{
    private readonly BlockingCollection<SpeechItem> _queue = new();
    private readonly Thread _thread;

    /// <summary>每来一条新朗读就 +1；旧代际的朗读要立刻让路。</summary>
    private int _generation;

    /// <summary>当前是否在朗读。自动化规则读它。</summary>
    private int _speaking;

    /// <summary>朗读状态变化，供自动化触发器订阅。事件统一切回 UI 线程广播。</summary>
    public event EventHandler<SpeechEventArgs>? StateChanged;

    /// <summary>自动化规则「正在朗读」读它。</summary>
    public bool IsSpeaking => Volatile.Read(ref _speaking) != 0;

    /// <summary>自动化规则「最近朗读内容包含」读它。</summary>
    public string LastSpeechText { get; private set; } = string.Empty;

    private void PublishState(string state, string text) => PublishState(new SpeechEventArgs
    {
        State = state,
        Text = text
    });

    private void PublishState(SpeechEventArgs args)
    {
        void Broadcast()
        {
            try
            {
                StateChanged?.Invoke(this, args);
            }
            catch
            {
                // 某个触发器自己抛异常不能拖垮朗读线程。
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Broadcast();
            return;
        }

        try
        {
            Dispatcher.UIThread.Post(Broadcast);
        }
        catch
        {
            // 宿主正在退出，UI 线程已经收不到消息了。
        }
    }

    public PickerSpeechService()
    {
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "RandomPicker.Speech"
        };
        try
        {
            _thread.SetApartmentState(ApartmentState.STA);
        }
        catch (PlatformNotSupportedException)
        {
            // 非 Windows 平台没有 STA 概念，朗读本来也用不了，忽略即可。
        }
        _thread.Start();
    }

    /// <summary>
    /// 把一段文本排进朗读队列，同时让上一条还没念完的让路。任何线程都能调用。
    /// </summary>
    public void Enqueue(string text, int rate, int volume, string? voiceName)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var generation = Interlocked.Increment(ref _generation);
        _queue.Add(new SpeechItem(text, Math.Clamp(rate, -10, 10),
            Math.Clamp(volume, 0, 100), voiceName, generation));
    }

    /// <summary>打断当前朗读并丢弃排队的旧内容（新一轮抽人选填）。</summary>
    public void Cancel() => Interlocked.Increment(ref _generation);

    /// <summary>
    /// 系统已安装的语音名，给设置页做下拉。空数组表示 SAPI 里一颗语音都没有。
    /// </summary>
    /// <remarks>
    /// 不能用 <c>is IEnumerable</c> 去接 GetVoices 的返回值：SAPI 的 ISpeechObjectTokens
    /// 是一个 late-bound COM 集合，反射调用拿到的是 __ComObject，未必实现 .NET 的 IEnumerable，
    /// 强转失败就会误报「没有语音」。改用 COM 集合通用的 Count + Item 索引枚举，
    /// 并用 GetDescription() 方法（不是 Description 属性）读名字，才是可靠的写法。
    /// </remarks>
    public string[] GetVoiceNames()
    {
        object? voice = null;
        try
        {
            var type = Type.GetTypeFromProgID("SAPI.SpVoice");
            if (type is null)
            {
                return Array.Empty<string>();
            }

            voice = Activator.CreateInstance(type);
            if (voice is null)
            {
                return Array.Empty<string>();
            }

            return EnumVoiceTokens(type, voice)
                .Select(x => VoiceDescription(x))
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 用 Count + Item 枚举 SAPI 的语音集合，返回每颗语音的 COM token。
    /// </summary>
    private static List<object> EnumVoiceTokens(Type type, object voice)
    {
        var list = new List<object>();
        try
        {
            if (type.InvokeMember("GetVoices", BindingFlags.InvokeMethod, null, voice, null)
                is not object tokens)
            {
                return list;
            }

            var tokensType = tokens.GetType();
            var count = Convert.ToInt32(tokensType.InvokeMember("Count",
                BindingFlags.GetProperty, null, tokens, null));
            for (var i = 0; i < count; i++)
            {
                var token = tokensType.InvokeMember("Item", BindingFlags.InvokeMethod,
                    null, tokens, new object[] { i });
                if (token is not null)
                {
                    list.Add(token);
                }
            }
        }
        catch
        {
            // 枚举失败就当没有可选语音，朗读仍走系统默认。
        }

        return list;
    }

    /// <summary>
    /// 读一颗语音的描述名。SAPI token 把它暴露成 GetDescription() 方法，
    /// 少数实现也会给 Description 属性，两种都试一遍。
    /// </summary>
    private static string? VoiceDescription(object token)
    {
        try
        {
            if (token.GetType().InvokeMember("GetDescription", BindingFlags.InvokeMethod,
                    null, token, null) is string methodName && !string.IsNullOrWhiteSpace(methodName))
            {
                return methodName;
            }
        }
        catch
        {
            // 落到属性再试。
        }

        try
        {
            return token.GetType().InvokeMember("Description", BindingFlags.GetProperty,
                null, token, null) as string;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 语音描述里带中文标记就当它是中文语音：SAPI 的名字一般是
    /// "Microsoft Huihui Desktop - Chinese (Simplified)"，各语言版本措辞略有差异。
    /// </summary>
    private static bool IsChinese(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return false;
        }

        return description.IndexOf("Chinese", StringComparison.OrdinalIgnoreCase) >= 0 ||
               description.IndexOf("中文", StringComparison.Ordinal) >= 0 ||
               description.IndexOf("Huihui", StringComparison.OrdinalIgnoreCase) >= 0 ||
               description.IndexOf("Yaoyao", StringComparison.OrdinalIgnoreCase) >= 0 ||
               description.IndexOf("Kangkang", StringComparison.OrdinalIgnoreCase) >= 0 ||
               description.IndexOf("Xiaoxiao", StringComparison.OrdinalIgnoreCase) >= 0 ||
               description.IndexOf("Yunxi", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>
    /// 试听：把示例文本排进同一条队列，保证打断逻辑和真实抽选一致。
    /// </summary>
    public void Preview(string text, int rate, int volume, string? voiceName) =>
        Enqueue(text, rate, volume, voiceName);

    private void Run()
    {
        object? voice = null;
        Type? type = null;
        try
        {
            type = Type.GetTypeFromProgID("SAPI.SpVoice");
            if (type is not null)
            {
                voice = Activator.CreateInstance(type);
            }
        }
        catch
        {
            // 非 Windows 或没装 SAPI：后面所有朗读请求都会被忽略。
        }

        foreach (var item in _queue.GetConsumingEnumerable())
        {
            if (voice is null || type is null)
            {
                continue;
            }

            // 队列里堆着的旧句子直接跳过，只念最新一轮的。
            if (item.Generation != Volatile.Read(ref _generation))
            {
                continue;
            }

            var started = false;
            string? endState = null;
            try
            {
                var tokens = EnumVoiceTokens(type, voice);
                if (tokens.Count > 0)
                {
                    object? chosen = null;
                    if (!string.IsNullOrWhiteSpace(item.VoiceName))
                    {
                        // 用户明确选了语音：按名字精确匹配。
                        chosen = tokens.FirstOrDefault(t =>
                            string.Equals(VoiceDescription(t), item.VoiceName,
                                StringComparison.OrdinalIgnoreCase));
                    }

                    // 没指定、或指定的名字已经失效（换系统/删语音）：挑一颗中文语音，
                    // 免得系统默认那颗英文声音念中文名字，读出来又快又怪、课上根本听不清。
                    chosen ??= tokens.FirstOrDefault(t => IsChinese(VoiceDescription(t)));
                    if (chosen is not null)
                    {
                        type.InvokeMember("Voice", BindingFlags.SetProperty, null, voice,
                            new[] { chosen });
                    }
                }

                type.InvokeMember("Rate", BindingFlags.SetProperty, null, voice,
                    new object[] { item.Rate });
                type.InvokeMember("Volume", BindingFlags.SetProperty, null, voice,
                    new object[] { item.Volume });
                // SVSFlagsAsync = 1：异步开读，本线程留下来轮询状态，才能随时打断。
                type.InvokeMember("Speak", BindingFlags.InvokeMethod, null, voice,
                    new object[] { item.Text, 1 });

                LastSpeechText = item.Text;
                Interlocked.Exchange(ref _speaking, 1);
                PublishState("started", item.Text);
                started = true;

                // 按字数给个兜底上限，防止状态读不到时一直等。
                var deadline = DateTime.UtcNow.AddMilliseconds(
                    Math.Clamp(item.Text.Length * 450, 2000, 60000));
                // 刚调用完 Speak 的瞬间状态还没切到 Playing，留一点宽限期。
                var graceUntil = DateTime.UtcNow.AddMilliseconds(300);
                while (DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(40);

                    if (item.Generation != Volatile.Read(ref _generation))
                    {
                        // 新一轮抽人来了：把正在念的和还没念的都清掉。
                        Purge(type, voice);
                        endState = "cancelled";
                        break;
                    }

                    if (DateTime.UtcNow < graceUntil)
                    {
                        continue;
                    }

                    var state = ReadRunningState(type, voice);
                    if (state.HasValue && state.Value != PlayingState)
                    {
                        break;
                    }
                }

                endState ??= "finished";
            }
            catch
            {
                // 朗读失败（语音包缺失、被占用等）不影响抽选。
                if (started)
                {
                    endState ??= "cancelled";
                }
            }
            finally
            {
                if (started)
                {
                    Interlocked.Exchange(ref _speaking, 0);
                    PublishState(endState ?? "finished", item.Text);
                }
            }
        }
    }

    /// <summary>SAPI 的 SNRunningState_Playing。</summary>
    private const int PlayingState = 2;

    private static int? ReadRunningState(Type type, object voice)
    {
        try
        {
            var status = type.InvokeMember("Status", BindingFlags.GetProperty, null, voice, null);
            var state = status?.GetType().InvokeMember("RunningState",
                BindingFlags.GetProperty, null, status, null);
            return state is null ? null : Convert.ToInt32(state);
        }
        catch
        {
            return null;
        }
    }

    private static void Purge(Type type, object voice)
    {
        try
        {
            // SVSFPurgeBeforeSpeak = 2：清掉正在念的和排队的全部内容。
            type.InvokeMember("Speak", BindingFlags.InvokeMethod, null, voice,
                new object[] { "", 2 });
        }
        catch
        {
            // 清不掉就算了，下一句仍会正常开始。
        }
    }

    public void Dispose() => _queue.CompleteAdding();

    private sealed record SpeechItem(string Text, int Rate, int Volume, string? VoiceName, int Generation);
}
