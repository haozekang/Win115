using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using System;
using System.Collections.Generic;
using Win115.Dtos;

namespace Win115.Models
{
    /// <summary>
    /// 字幕抽屉中的可选项：“不使用字幕”或具体字幕轨道
    /// </summary>
    public partial class SubtitleOptionModel : ObservableObject
    {
        private static readonly Dictionary<string, string> LanguageNames = new(StringComparer.OrdinalIgnoreCase)
        {
            ["zh"] = "中文",
            ["chi"] = "中文",
            ["zho"] = "中文",
            ["zh-cn"] = "简体中文",
            ["zh-hans"] = "简体中文",
            ["zh-sg"] = "简体中文",
            ["zh-tw"] = "繁体中文",
            ["zh-hant"] = "繁体中文",
            ["zh-hk"] = "繁体中文",
            ["en"] = "英文",
            ["eng"] = "英文",
            ["ja"] = "日文",
            ["jpn"] = "日文",
            ["ko"] = "韩文",
            ["kor"] = "韩文",
            ["fr"] = "法文",
            ["fre"] = "法文",
            ["fra"] = "法文",
            ["de"] = "德文",
            ["ger"] = "德文",
            ["deu"] = "德文",
            ["es"] = "西班牙文",
            ["spa"] = "西班牙文",
            ["ru"] = "俄文",
            ["rus"] = "俄文",
            ["pt"] = "葡萄牙文",
            ["por"] = "葡萄牙文",
            ["it"] = "意大利文",
            ["ita"] = "意大利文",
            ["ar"] = "阿拉伯文",
            ["ara"] = "阿拉伯文",
            ["th"] = "泰文",
            ["tha"] = "泰文",
            ["vi"] = "越南文",
            ["vie"] = "越南文"
        };

        public string Title { get; init; } = string.Empty;

        public string Description { get; init; } = string.Empty;

        public bool IsNone { get; init; }

        public OpenVideoSubtitleItemDTO? Item { get; init; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsActiveVisibility))]
        public partial bool IsActive { get; set; }

        public Visibility IsActiveVisibility => IsActive ? Visibility.Visible : Visibility.Collapsed;

        public static SubtitleOptionModel CreateNoneOption()
        {
            return new SubtitleOptionModel
            {
                Title = "不使用字幕",
                Description = "关闭字幕显示",
                IsNone = true
            };
        }

        public static SubtitleOptionModel FromItem(OpenVideoSubtitleItemDTO item)
        {
            return new SubtitleOptionModel
            {
                Title = BuildTitle(item),
                Description = BuildDescription(item),
                Item = item
            };
        }

        private static string BuildTitle(OpenVideoSubtitleItemDTO item)
        {
            if (!string.IsNullOrWhiteSpace(item.Title))
            {
                return item.Title!;
            }

            if (!string.IsNullOrWhiteSpace(item.FileName))
            {
                return item.FileName!;
            }

            if (!string.IsNullOrWhiteSpace(item.Sid))
            {
                return item.Sid!;
            }

            return "未命名字幕";
        }

        private static string BuildDescription(OpenVideoSubtitleItemDTO item)
        {
            List<string> parts = new(3);
            string language = FormatLanguage(item.Language);
            if (language.Length > 0)
            {
                parts.Add(language);
            }

            string type = (item.Type ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant() switch
            {
                "subrip" => "SRT",
                "webvtt" => "VTT",
                "ass" => "ASS",
                "ssa" => "SSA",
                "stl" => "STL",
                "srt" => "SRT",
                "vtt" => "VTT",
                var other => other.ToUpperInvariant()
            };
            if (type.Length > 0)
            {
                parts.Add(type);
            }

            parts.Add(GetSourceLabel(item));
            return string.Join(" · ", parts);
        }

        private static string FormatLanguage(string? language)
        {
            if (string.IsNullOrWhiteSpace(language))
            {
                return string.Empty;
            }

            string value = language.Trim().Replace('_', '-');
            return LanguageNames.TryGetValue(value, out string? name) ? name : value;
        }

        private static string GetSourceLabel(OpenVideoSubtitleItemDTO item)
        {
            if (item.UserSub == 1)
            {
                return string.IsNullOrWhiteSpace(item.ParentName)
                    ? "用户记忆字幕"
                    : $"用户记忆字幕 · {item.ParentName}";
            }

            if (item.IsCaptionMap == 1)
            {
                return "内嵌字幕";
            }

            if (!string.IsNullOrWhiteSpace(item.Key))
            {
                return "内置字幕";
            }

            if (!string.IsNullOrWhiteSpace(item.FileId))
            {
                return "外挂字幕";
            }

            return "在线字幕";
        }
    }
}
