using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Win115.Dtos
{
    /// <summary>
    /// 接口文档中 time 标注为 int，但实际响应可能是数字或字符串，这里统一读取为秒数。
    /// </summary>
    public sealed class VideoProgressSecondsConverter : JsonConverter<long?>
    {
        public override long? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            return reader.TokenType switch
            {
                JsonTokenType.Number => reader.TryGetInt64(out long seconds) ? Math.Max(0, seconds) : 0,
                JsonTokenType.String => long.TryParse(
                    reader.GetString(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long parsed) ? Math.Max(0, parsed) : 0,
                JsonTokenType.Null => null,
                _ => null,
            };
        }

        public override void Write(Utf8JsonWriter writer, long? value, JsonSerializerOptions options)
        {
            if (value is null)
            {
                writer.WriteNullValue();
                return;
            }

            writer.WriteNumberValue(value.Value);
        }
    }
}
