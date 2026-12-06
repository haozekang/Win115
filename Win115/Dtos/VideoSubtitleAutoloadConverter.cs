using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Win115.Dtos
{
    /// <summary>
    /// 视频字幕接口的 autoload 字段在没有字幕时返回空数组 []，
    /// 有字幕时返回对象；这里统一转换为 null 或字幕对象。
    /// </summary>
    public sealed class VideoSubtitleAutoloadConverter : JsonConverter<OpenVideoSubtitleItemDTO?>
    {
        public override OpenVideoSubtitleItemDTO? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType is JsonTokenType.Null or JsonTokenType.None)
            {
                return null;
            }

            if (reader.TokenType == JsonTokenType.StartArray)
            {
                using var document = JsonDocument.ParseValue(ref reader);
                return null;
            }

            return JsonSerializer.Deserialize<OpenVideoSubtitleItemDTO>(ref reader, options);
        }

        public override void Write(Utf8JsonWriter writer, OpenVideoSubtitleItemDTO? value, JsonSerializerOptions options)
        {
            if (value is null)
            {
                writer.WriteNullValue();
                return;
            }

            JsonSerializer.Serialize(writer, value, options);
        }
    }
}
