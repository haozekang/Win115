using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Win115.Dtos
{
    /// <summary>
    /// /open/video/subtitle 返回的视频字幕信息
    /// </summary>
    public class OpenVideoSubtitleDTO
    {
        /// <summary>
        /// 默认自动载入的字幕；无可用字幕时接口返回空数组
        /// </summary>
        [JsonPropertyName("autoload")]
        [JsonConverter(typeof(VideoSubtitleAutoloadConverter))]
        public OpenVideoSubtitleItemDTO? Autoload { get; set; }

        /// <summary>
        /// 用户字幕记忆状态：0 没有记忆；1 可用；2 已删除；3 在回收站；4 无权读取
        /// </summary>
        [JsonPropertyName("user_subtitle_state")]
        public int? UserSubtitleState { get; set; }

        /// <summary>
        /// 可用字幕列表
        /// </summary>
        [JsonPropertyName("list")]
        public List<OpenVideoSubtitleItemDTO>? List { get; set; }
    }

    public class OpenVideoSubtitleItemDTO
    {
        /// <summary>
        /// 字幕标识
        /// </summary>
        [JsonPropertyName("sid")]
        [JsonConverter(typeof(StringOrNumberConverter))]
        public string? Sid { get; set; }

        /// <summary>
        /// 字幕语言
        /// </summary>
        [JsonPropertyName("language")]
        public string? Language { get; set; }

        /// <summary>
        /// 字幕标题
        /// </summary>
        [JsonPropertyName("title")]
        public string? Title { get; set; }

        /// <summary>
        /// 字幕文件地址（具有时效性）
        /// </summary>
        [JsonPropertyName("url")]
        public string? Url { get; set; }

        /// <summary>
        /// 字幕文件类型，如 srt、ass、ssa、vtt、stl
        /// </summary>
        [JsonPropertyName("type")]
        public string? Type { get; set; }

        /// <summary>
        /// 内置字幕键，仅内置字幕返回
        /// </summary>
        [JsonPropertyName("key")]
        public string? Key { get; set; }

        /// <summary>
        /// 字幕文件哈希值
        /// </summary>
        [JsonPropertyName("sha1")]
        public string? Sha1 { get; set; }

        /// <summary>
        /// 外挂或内嵌字幕文件ID
        /// </summary>
        [JsonPropertyName("file_id")]
        [JsonConverter(typeof(StringOrNumberConverter))]
        public string? FileId { get; set; }

        /// <summary>
        /// 外挂或内嵌字幕文件名
        /// </summary>
        [JsonPropertyName("file_name")]
        public string? FileName { get; set; }

        /// <summary>
        /// 字幕所在的直接父目录名称
        /// </summary>
        [JsonPropertyName("parent_name")]
        public string? ParentName { get; set; }

        /// <summary>
        /// 外挂或内嵌字幕文件提取码
        /// </summary>
        [JsonPropertyName("pick_code")]
        [JsonConverter(typeof(StringOrNumberConverter))]
        public string? PickCode { get; set; }

        /// <summary>
        /// 内嵌字幕映射ID
        /// </summary>
        [JsonPropertyName("caption_map_id")]
        [JsonConverter(typeof(StringOrNumberConverter))]
        public string? CaptionMapId { get; set; }

        /// <summary>
        /// 是否为内嵌字幕，0：否；1：是
        /// </summary>
        [JsonPropertyName("is_caption_map")]
        public int? IsCaptionMap { get; set; }

        /// <summary>
        /// 字幕同步时间
        /// </summary>
        [JsonPropertyName("sync_time")]
        public double? SyncTime { get; set; }

        /// <summary>
        /// 记忆字幕来源标识
        /// </summary>
        [JsonPropertyName("from")]
        public int? From { get; set; }

        /// <summary>
        /// 是否为用户记忆字幕，1：是
        /// </summary>
        [JsonPropertyName("user_sub")]
        public int? UserSub { get; set; }
    }
}
