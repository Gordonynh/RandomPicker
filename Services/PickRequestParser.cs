using System;
using System.Collections.Generic;
using ClassIsland.RandomPicker.Models;

namespace ClassIsland.RandomPicker.Services;

/// <summary>
/// 把 URL 的路径 + 查询串翻译成 <see cref="PickRequest"/>。
/// </summary>
/// <remarks>
/// 两套入口（<c>classisland://plugins/randompicker/...</c> 和本地 HTTP）共用这一个解析器，
/// 保证「同一个 URL 参数，走哪条路结果一样」。
/// <para/>
/// 路径末段决定抽选方式：<c>photo</c> 拍照、<c>photomulti</c> 一次拍照抽多人、
/// <c>roster</c> 名单、<c>group</c> 抽小组、<c>multi</c> 一次抽多人、
/// <c>mixed</c> 混合抽人，其余（含 <c>pick</c> 和空）跟随插件当前模式。
/// 查询参数可以覆盖：
/// <c>kind</c>=auto/roster/photo/group/mixed、<c>mode</c>=photo/random/norepeat/group/roster/mixed、
/// <c>count</c>=人数、<c>roster</c>=default/main/text、<c>reveal</c> / <c>notify</c>=0/1、
/// <c>speech</c>=0/1（仅这一抽是否朗读）、<c>voice</c>=语音名、<c>rate</c>=-10~10、
/// <c>volume</c>=0~100。
/// </remarks>
public static class PickRequestParser
{
    public static PickRequest Parse(string path, string query, PickerSettings settings, string origin)
    {
        var q = ParseQuery(query);
        var segment = LastSegment(path);

        var kind = KindFromSegment(segment, settings);
        PickMode? modeOverride = null;

        if (q.TryGetValue("kind", out var kindValue))
        {
            kind = kindValue.ToLowerInvariant() switch
            {
                "photo" => PickKind.Photo,
                "roster" => PickKind.Roster,
                "group" => PickKind.Group,
                "mixed" => PickKind.Mixed,
                _ => PickKind.Auto
            };
        }

        if (q.TryGetValue("mode", out var modeValue))
        {
            switch (modeValue.ToLowerInvariant())
            {
                case "photo":
                    kind = PickKind.Photo;
                    break;
                case "group":
                    kind = PickKind.Group;
                    break;
                case "random":
                    kind = PickKind.Roster;
                    modeOverride = PickMode.Random;
                    break;
                case "norepeat":
                case "no-repeat":
                    kind = PickKind.Roster;
                    modeOverride = PickMode.NoRepeat;
                    break;
                case "roster":
                case "text":
                    kind = PickKind.Roster;
                    break;
                case "mixed":
                    kind = PickKind.Mixed;
                    break;
            }
        }

        var count = 1;
        var countSpecified = false;
        if (segment == "multi")
        {
            count = Math.Max(1, settings.DefaultMultiCount);
            countSpecified = true;
        }
        else if (segment == "photomulti")
        {
            // 「多人」这个路径本身就要多于一人的结果：设成 1 人时至少抽 2 人，
            // 否则按设置里的「拍照一次抽几人」来。
            count = Math.Clamp(settings.PhotoPickCount <= 1 ? 2 : settings.PhotoPickCount, 2, 12);
            countSpecified = true;
        }

        if (q.TryGetValue("count", out var countValue) &&
            int.TryParse(countValue, out var parsed) && parsed > 0)
        {
            count = Math.Clamp(parsed, 1, 50);
            countSpecified = true;
        }

        var roster = PickRosterSource.Default;
        if (q.TryGetValue("roster", out var rosterValue))
        {
            roster = rosterValue.ToLowerInvariant() switch
            {
                "main" => PickRosterSource.Main,
                "text" => PickRosterSource.Text,
                _ => PickRosterSource.Default
            };
        }

        // 朗读只覆盖这一抽：speech=0/1 决定读不读，voice/rate/volume 决定怎么读。
        // 不写就全部跟随设置，和没这些参数时完全一样。
        var speechEnabled = BoolQuery(q, "speech");
        q.TryGetValue("voice", out var speechVoice);
        int? speechRate = null;
        int? speechVolume = null;
        if (q.TryGetValue("rate", out var rateValue) &&
            int.TryParse(rateValue, out var parsedRate))
        {
            speechRate = Math.Clamp(parsedRate, -10, 10);
        }
        if (q.TryGetValue("volume", out var volumeValue) &&
            int.TryParse(volumeValue, out var parsedVolume))
        {
            speechVolume = Math.Clamp(parsedVolume, 0, 100);
        }

        return new PickRequest
        {
            Kind = kind,
            Mode = modeOverride,
            Count = count,
            Roster = roster,
            ShowCenterReveal = BoolQuery(q, "reveal"),
            ShowNotification = BoolQuery(q, "notify"),
            SpeechEnabled = speechEnabled,
            SpeechVoice = string.IsNullOrWhiteSpace(speechVoice) ? null : speechVoice,
            SpeechRate = speechRate,
            SpeechVolume = speechVolume,
            // URL 明确写了要什么，就别再被「混入文字抽选」的概率改掉。
            HonorPhotoTextChance = false,
            CountSpecified = countSpecified,
            Origin = origin
        };
    }

    /// <summary>解析查询串。键不区分大小写，值做 URL 解码。</summary>
    public static Dictionary<string, string> ParseQuery(string? query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query))
        {
            return result;
        }

        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var key = eq < 0 ? part : part[..eq];
            var value = eq < 0 ? string.Empty : part[(eq + 1)..];
            result[Uri.UnescapeDataString(key)] =
                Uri.UnescapeDataString(value.Replace("+", " "));
        }

        return result;
    }

    private static PickKind KindFromSegment(string segment, PickerSettings settings) => segment switch
    {
        "photo" or "photomulti" => PickKind.Photo,
        "roster" or "multi" => PickKind.Roster,
        "group" => PickKind.Group,
        "mixed" => PickKind.Mixed,
        // 不带子路径的 URL 跟随插件当前模式；混合模式也要能被 /pick 调起来。
        _ => settings.Mode switch
        {
            PickMode.Group => PickKind.Group,
            PickMode.Mixed => PickKind.Mixed,
            _ => PickKind.Auto
        }
    };

    private static string LastSegment(string path)
    {
        var clean = (path ?? string.Empty).Split('?')[0].Trim('/');
        var segments = clean.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 0
            ? string.Empty
            : segments[^1].ToLowerInvariant();
    }

    private static bool? BoolQuery(IReadOnlyDictionary<string, string> query, string key)
    {
        if (!query.TryGetValue(key, out var value))
        {
            return null;
        }

        return value switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => null
        };
    }
}
