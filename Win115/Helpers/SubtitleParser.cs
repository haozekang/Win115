using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Win115.Models;

namespace Win115.Helpers
{
    /// <summary>
    /// 字幕解析器，支持 SRT、ASS/SSA、WebVTT 以及 STL（Spruce 文本与 EBU 二进制）
    /// </summary>
    public static class SubtitleParser
    {
        /// <summary>
        /// 时间轴行：兼容 SRT 的 HH:MM:SS,mmm、VTT 的 HH:MM:SS.mmm 以及省略小时的 MM:SS.mmm
        /// </summary>
        private static readonly Regex TimeLineRegex = new(
            @"^\s*(?:(\d{1,3}):)?(\d{1,2}):(\d{1,2})[,.](\d{1,3})\s*-->\s*(?:(\d{1,3}):)?(\d{1,2}):(\d{1,2})[,.](\d{1,3})",
            RegexOptions.Compiled);

        private static readonly Regex AssOverrideRegex = new(@"\{[^}]*\}", RegexOptions.Compiled);

        private static readonly Regex HtmlTagRegex = new(@"<[^>]*>", RegexOptions.Compiled);

        private static readonly Regex AssAlignmentRegex = new(@"\\an(\d)", RegexOptions.Compiled);

        /// <summary>
        /// Spruce STL 文本格式：HH:MM:SS:FF , HH:MM:SS:FF , 文本
        /// </summary>
        private static readonly Regex SpruceTimeRegex = new(
            @"^\s*(\d{1,2}):(\d{2}):(\d{2})[:;.,](\d{1,3})\s*,\s*(\d{1,2}):(\d{2}):(\d{2})[:;.,](\d{1,3})\s*,\s*(.*)$",
            RegexOptions.Compiled);

        private static readonly string[] DefaultAssFormat =
        {
            "Layer", "Start", "End", "Style", "Name", "MarginL", "MarginR", "MarginV", "Effect", "Text"
        };

        static SubtitleParser()
        {
            // GB18030 等代码页需要注册 CodePagesEncodingProvider；通过反射注册，
            // 避免为单个编码引用额外程序集。
            try
            {
                Type? providerType = Type.GetType(
                    "System.Text.CodePagesEncodingProvider, System.Text.Encoding.CodePages",
                    throwOnError: false);
                object? instance = providerType?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                if (instance is EncodingProvider provider)
                {
                    Encoding.RegisterProvider(provider);
                }
            }
            catch
            {
                // 忽略：无法注册时仍可解析 UTF-8 字幕
            }
        }

        /// <summary>
        /// 解析字幕文件内容。typeHint 为接口返回的字幕类型（srt/ass/ssa/vtt/stl），
        /// 实际以文件内容特征优先识别，typeHint 作为兜底。
        /// </summary>
        public static SubtitleDocument Parse(byte[] data, string? typeHint = null, string? sourceUrl = null)
        {
            if (data is null || data.Length == 0)
            {
                return new SubtitleDocument("未知", Array.Empty<SubtitleCue>());
            }

            if (LooksLikeEbuStl(data))
            {
                try
                {
                    return ParseEbuStl(data);
                }
                catch
                {
                    // 按 EBU 解析失败时继续尝试文本格式
                }
            }

            string text = DecodeText(data);
            string hint = NormalizeType(typeHint, sourceUrl);
            string trimmed = text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');

            SubtitleDocument? document = null;
            try
            {
                if (trimmed.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
                {
                    document = ParseVtt(text);
                }
                else if (trimmed.Contains("[Events]", StringComparison.OrdinalIgnoreCase))
                {
                    document = ParseAss(text);
                }
                else if (LooksLikeSpruceStl(trimmed))
                {
                    document = ParseSpruceStl(text);
                }
                else if (trimmed.Contains("-->", StringComparison.Ordinal))
                {
                    document = hint is "vtt" or "webvtt" ? ParseVtt(text) : ParseSrt(text);
                }
            }
            catch
            {
                // 继续尝试兜底解析
            }

            if (document is not null && document.Cues.Count > 0)
            {
                return document;
            }

            Func<string, SubtitleDocument>[] parsers = hint switch
            {
                "ass" or "ssa" => new Func<string, SubtitleDocument>[] { ParseAss, ParseVtt, ParseSrt },
                "vtt" or "webvtt" => new Func<string, SubtitleDocument>[] { ParseVtt, ParseSrt, ParseAss },
                "stl" => new Func<string, SubtitleDocument>[] { ParseSpruceStl, ParseSrt, ParseVtt, ParseAss },
                _ => new Func<string, SubtitleDocument>[] { ParseSrt, ParseVtt, ParseSpruceStl, ParseAss }
            };

            foreach (Func<string, SubtitleDocument> parser in parsers)
            {
                try
                {
                    SubtitleDocument candidate = parser(text);
                    if (candidate.Cues.Count > 0)
                    {
                        return candidate;
                    }

                    document ??= candidate;
                }
                catch
                {
                    // 忽略单个解析器的异常，继续尝试
                }
            }

            return document ?? new SubtitleDocument("未知", Array.Empty<SubtitleCue>());
        }

        private static SubtitleDocument ParseSrt(string text)
        {
            string[] lines = NormalizeLines(text);
            List<SubtitleCue> cues = new();
            int index = 0;
            while (index < lines.Length)
            {
                Match match = TimeLineRegex.Match(lines[index]);
                if (!match.Success)
                {
                    index++;
                    continue;
                }

                TimeSpan start = ParseTimestamp(match, 1);
                TimeSpan end = ParseTimestamp(match, 5);
                index++;

                List<string> textLines = new();
                while (index < lines.Length)
                {
                    string line = lines[index];
                    if (line.Trim().Length == 0 || TimeLineRegex.IsMatch(line))
                    {
                        break;
                    }

                    textLines.Add(line);
                    index++;
                }

                AddCue(cues, start, end, BuildCueText(textLines), false);

                while (index < lines.Length && lines[index].Trim().Length == 0)
                {
                    index++;
                }
            }

            return new SubtitleDocument("SRT", cues);
        }

        private static SubtitleDocument ParseVtt(string text)
        {
            string[] lines = NormalizeLines(text);
            List<SubtitleCue> cues = new();
            int index = 0;
            while (index < lines.Length)
            {
                string line = lines[index].Trim();
                if (line.Length == 0)
                {
                    index++;
                    continue;
                }

                if (index == 0 && line.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
                {
                    index++;
                    continue;
                }

                if (line.StartsWith("NOTE", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("STYLE", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("REGION", StringComparison.OrdinalIgnoreCase))
                {
                    while (index < lines.Length && lines[index].Trim().Length > 0)
                    {
                        index++;
                    }

                    continue;
                }

                if (!line.Contains("-->", StringComparison.Ordinal))
                {
                    // 可能是 cue 标识行，跳过并等待下一行时间轴
                    index++;
                    continue;
                }

                Match match = TimeLineRegex.Match(lines[index]);
                if (!match.Success)
                {
                    index++;
                    continue;
                }

                TimeSpan start = ParseTimestamp(match, 1);
                TimeSpan end = ParseTimestamp(match, 5);
                index++;

                List<string> textLines = new();
                while (index < lines.Length && lines[index].Trim().Length > 0)
                {
                    textLines.Add(lines[index]);
                    index++;
                }

                AddCue(cues, start, end, BuildCueText(textLines), false);
            }

            return new SubtitleDocument("VTT", cues);
        }

        private static SubtitleDocument ParseAss(string text)
        {
            string[] lines = NormalizeLines(text);
            List<SubtitleCue> cues = new();
            List<string>? format = null;
            string section = string.Empty;
            Dictionary<string, bool> styleIsTopMap = new(StringComparer.OrdinalIgnoreCase);
            bool defaultStyleIsTop = false;

            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    section = line[1..^1].Trim();
                    format = null;
                    continue;
                }

                bool isV4PlusStyles = section.Equals("V4+ Styles", StringComparison.OrdinalIgnoreCase);
                bool isV4Styles = section.Equals("V4 Styles", StringComparison.OrdinalIgnoreCase);
                if (isV4PlusStyles || isV4Styles)
                {
                    if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                    {
                        format = SplitAssFormat(line["Format:".Length..]);
                    }
                    else if (line.StartsWith("Style:", StringComparison.OrdinalIgnoreCase) && format is not null)
                    {
                        List<string> fields = SplitAssFields(line["Style:".Length..].Trim(), format.Count);
                        string? name = GetAssField(fields, format, "Name");
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            continue;
                        }

                        bool styleIsTop = false;
                        string? alignmentText = GetAssField(fields, format, "Alignment");
                        if (int.TryParse(alignmentText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int alignment))
                        {
                            styleIsTop = isV4PlusStyles
                                ? alignment is 7 or 8 or 9
                                : alignment is 5 or 6 or 7;
                        }

                        styleIsTopMap[name] = styleIsTop;
                        if (name.Equals("Default", StringComparison.OrdinalIgnoreCase))
                        {
                            defaultStyleIsTop = styleIsTop;
                        }
                    }

                    continue;
                }

                if (!section.Equals("Events", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                {
                    format = SplitAssFormat(line["Format:".Length..]);
                    continue;
                }

                if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                List<string> eventFormat = format is not null && GetAssFieldIndex(format, "Start") >= 0
                    ? format
                    : new List<string>(DefaultAssFormat);

                List<string> eventFields = SplitAssFields(line["Dialogue:".Length..].TrimStart(), eventFormat.Count);
                string? startText = GetAssField(eventFields, eventFormat, "Start");
                string? endText = GetAssField(eventFields, eventFormat, "End");
                string? eventText = GetAssField(eventFields, eventFormat, "Text");
                string? styleName = GetAssField(eventFields, eventFormat, "Style");
                if (!TryParseAssTime(startText, out TimeSpan start) || !TryParseAssTime(endText, out TimeSpan end))
                {
                    continue;
                }

                bool eventStyleIsTop = styleName is not null && styleIsTopMap.TryGetValue(styleName, out bool isTopStyle)
                    ? isTopStyle
                    : defaultStyleIsTop;
                string cleaned = CleanAssText(eventText ?? string.Empty, eventStyleIsTop, out bool isTop);
                AddCue(cues, start, end, cleaned, isTop);
            }

            return new SubtitleDocument("ASS/SSA", cues);
        }

        private static SubtitleDocument ParseSpruceStl(string text)
        {
            const double FramesPerSecond = 25.0;
            List<SubtitleCue> cues = new();
            foreach (string rawLine in NormalizeLines(text))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("//") || line.StartsWith('$'))
                {
                    continue;
                }

                Match match = SpruceTimeRegex.Match(line);
                if (!match.Success)
                {
                    continue;
                }

                TimeSpan start = ToSpruceTime(match, 1, FramesPerSecond);
                TimeSpan end = ToSpruceTime(match, 5, FramesPerSecond);
                AddCue(cues, start, end, CleanInlineMarkup(match.Groups[9].Value), false);
            }

            return new SubtitleDocument("STL", cues);
        }

        private static SubtitleDocument ParseEbuStl(byte[] data)
        {
            string dfc = Encoding.ASCII.GetString(data, 3, Math.Min(8, data.Length - 3));
            int framesPerSecond = dfc.Contains("30", StringComparison.Ordinal)
                ? 30
                : dfc.Contains("24", StringComparison.Ordinal)
                    ? 24
                    : 25;

            string cct = data.Length >= 14 ? Encoding.ASCII.GetString(data, 12, 2) : "00";
            int blockCount = (data.Length - 1024) / 128;
            List<(int Ebn, TimeSpan Start, TimeSpan End, byte[] Text)> blocks = new(blockCount);
            List<byte> allText = new(blockCount * 112);
            for (int i = 0; i < blockCount; i++)
            {
                int offset = 1024 + (i * 128);
                int ebn = data[offset + 1];
                TimeSpan start = ReadEbuTimeCode(data, offset + 3, framesPerSecond);
                TimeSpan end = ReadEbuTimeCode(data, offset + 7, framesPerSecond);
                byte[] textBytes = new byte[112];
                Buffer.BlockCopy(data, offset + 14, textBytes, 0, textBytes.Length);
                blocks.Add((ebn, start, end, textBytes));
                allText.AddRange(textBytes);
            }

            Encoding encoding = DetectEbuEncoding(cct, allText.ToArray());
            List<SubtitleCue> cues = new();
            List<byte> pending = new(112);
            TimeSpan cueStart = TimeSpan.Zero;
            TimeSpan cueEnd = TimeSpan.Zero;

            void Flush()
            {
                if (pending.Count == 0)
                {
                    return;
                }

                byte[] textBytes = pending.ToArray();
                for (int i = 0; i < textBytes.Length; i++)
                {
                    // EBU STL 使用 0x8A 表示换行，先归一化避免影响 UTF-8 解码
                    if (textBytes[i] == 0x8A)
                    {
                        textBytes[i] = (byte)'\n';
                    }
                }

                string cueText = CleanEbuText(encoding.GetString(textBytes));
                AddCue(cues, cueStart, cueEnd, cueText, false);
                pending.Clear();
            }

            foreach ((int ebn, TimeSpan start, TimeSpan end, byte[] textBytes) in blocks)
            {
                if (ebn == 0)
                {
                    Flush();
                    cueStart = start;
                }
                else if (pending.Count == 0)
                {
                    cueStart = start;
                }

                pending.AddRange(textBytes);
                cueEnd = end;

                if (ebn == 0xFF)
                {
                    Flush();
                }
            }

            Flush();
            return new SubtitleDocument("STL", cues);
        }

        private static TimeSpan ReadEbuTimeCode(byte[] data, int offset, int framesPerSecond)
        {
            int hours = data[offset];
            int minutes = data[offset + 1];
            int seconds = data[offset + 2];
            int frames = data[offset + 3];
            double totalSeconds = (hours * 3600) + (minutes * 60) + seconds;
            if (framesPerSecond > 0)
            {
                totalSeconds += (double)frames / framesPerSecond;
            }

            return TimeSpan.FromSeconds(totalSeconds);
        }

        private static Encoding DetectEbuEncoding(string cct, byte[] textBytes)
        {
            try
            {
                byte[] utf8Bytes = new byte[textBytes.Length];
                for (int i = 0; i < textBytes.Length; i++)
                {
                    utf8Bytes[i] = textBytes[i] == 0x8A ? (byte)'\n' : textBytes[i];
                }

                string utf8Text = new UTF8Encoding(false, true).GetString(utf8Bytes);
                if (utf8Text.Any(c => c > '\u007F' && c != '\u008A'))
                {
                    return Encoding.UTF8;
                }
            }
            catch (DecoderFallbackException)
            {
                // 非 UTF-8，继续按字符表解码
            }

            try
            {
                return cct switch
                {
                    "00" => Encoding.Latin1,
                    "01" => Encoding.GetEncoding(28595),
                    "02" => Encoding.GetEncoding(28596),
                    "03" => Encoding.GetEncoding(28597),
                    "04" => Encoding.GetEncoding(28598),
                    "05" => Encoding.GetEncoding(28599),
                    "06" => Encoding.GetEncoding(28600),
                    "07" => Encoding.GetEncoding(28601),
                    "08" => Encoding.GetEncoding(28602),
                    "09" => Encoding.GetEncoding(28603),
                    "0A" => Encoding.GetEncoding(28604),
                    "0B" => Encoding.GetEncoding(28605),
                    _ => Encoding.Latin1
                };
            }
            catch
            {
                return Encoding.Latin1;
            }
        }

        private static string CleanEbuText(string text)
        {
            StringBuilder builder = new(text.Length);
            foreach (char c in text)
            {
                if (c == '\u008A')
                {
                    builder.Append('\n');
                    continue;
                }

                if (c is '\0' or '\uFEFF')
                {
                    continue;
                }

                if (c < ' ')
                {
                    if (c is '\n' or '\t')
                    {
                        builder.Append(c);
                    }

                    continue;
                }

                if (c is >= '\u0080' and <= '\u009F')
                {
                    continue;
                }

                builder.Append(c);
            }

            return NormalizeCueText(builder.ToString());
        }

        private static string DecodeText(byte[] data)
        {
            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            {
                return Encoding.UTF8.GetString(data, 3, data.Length - 3);
            }

            if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
            {
                return Encoding.Unicode.GetString(data, 2, data.Length - 2);
            }

            if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
            {
                return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
            }

            if (data.Length >= 4 && data[0] != 0 && data[1] == 0 && data[2] != 0 && data[3] == 0)
            {
                return Encoding.Unicode.GetString(data);
            }

            if (data.Length >= 4 && data[0] == 0 && data[1] != 0 && data[2] == 0 && data[3] != 0)
            {
                return Encoding.BigEndianUnicode.GetString(data);
            }

            try
            {
                return new UTF8Encoding(false, true).GetString(data);
            }
            catch (DecoderFallbackException)
            {
                try
                {
                    // 常见的中文字幕编码
                    return Encoding.GetEncoding(54936).GetString(data);
                }
                catch
                {
                    return Encoding.Latin1.GetString(data);
                }
            }
        }

        private static string NormalizeType(string? typeHint, string? sourceUrl)
        {
            string value = (typeHint ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();
            if (value.Length == 0 && !string.IsNullOrWhiteSpace(sourceUrl))
            {
                string path = sourceUrl.Split('?', '#')[0];
                value = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
            }

            return value switch
            {
                "subrip" => "srt",
                "webvtt" => "vtt",
                _ => value
            };
        }

        private static bool LooksLikeEbuStl(byte[] data)
        {
            return data.Length >= 1024 + 128
                && data[3] == (byte)'S'
                && data[4] == (byte)'T'
                && data[5] == (byte)'L';
        }

        private static bool LooksLikeSpruceStl(string text)
        {
            int checkedLines = 0;
            foreach (string line in NormalizeLines(text))
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                if (SpruceTimeRegex.IsMatch(trimmed))
                {
                    return true;
                }

                checkedLines++;
                if (checkedLines >= 40)
                {
                    break;
                }
            }

            return false;
        }

        private static string[] NormalizeLines(string text)
        {
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            if (text.Length > 0 && text[0] == '\uFEFF')
            {
                text = text[1..];
            }

            return text.Split('\n');
        }

        private static TimeSpan ParseTimestamp(Match match, int groupOffset)
        {
            int hours = match.Groups[groupOffset].Success ? ParseInt(match.Groups[groupOffset].Value) : 0;
            int minutes = ParseInt(match.Groups[groupOffset + 1].Value);
            int seconds = ParseInt(match.Groups[groupOffset + 2].Value);
            string fraction = match.Groups[groupOffset + 3].Value;
            int milliseconds = 0;
            if (fraction.Length > 0)
            {
                string value = fraction.Length >= 3 ? fraction[..3] : fraction.PadRight(3, '0');
                _ = int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out milliseconds);
            }

            long ticks = (((hours * 3600L) + (minutes * 60L) + seconds) * TimeSpan.TicksPerSecond)
                + (milliseconds * TimeSpan.TicksPerMillisecond);
            return TimeSpan.FromTicks(ticks);
        }

        private static TimeSpan ToSpruceTime(Match match, int groupOffset, double framesPerSecond)
        {
            int hours = ParseInt(match.Groups[groupOffset].Value);
            int minutes = ParseInt(match.Groups[groupOffset + 1].Value);
            int seconds = ParseInt(match.Groups[groupOffset + 2].Value);
            int frames = ParseInt(match.Groups[groupOffset + 3].Value);
            return TimeSpan.FromSeconds(hours * 3600 + minutes * 60 + seconds + (frames / framesPerSecond));
        }

        private static bool TryParseAssTime(string? value, out TimeSpan result)
        {
            result = TimeSpan.Zero;
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            string[] parts = value.Trim().Split(':');
            if (parts.Length != 3
                || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hours)
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutes)
                || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
            {
                return false;
            }

            result = TimeSpan.FromHours(hours) + TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds);
            return true;
        }

        private static string CleanAssText(string raw, bool styleIsTop, out bool isTop)
        {
            isTop = styleIsTop;
            foreach (Match overrideMatch in AssOverrideRegex.Matches(raw))
            {
                Match alignment = AssAlignmentRegex.Match(overrideMatch.Value);
                if (alignment.Success && int.TryParse(alignment.Groups[1].Value, out int value))
                {
                    isTop = value is 7 or 8 or 9;
                }
            }

            string text = AssOverrideRegex.Replace(raw, string.Empty);
            text = text.Replace("\\N", "\n").Replace("\\n", "\n").Replace("\\h", " ");
            text = HtmlTagRegex.Replace(text, string.Empty);
            text = WebUtility.HtmlDecode(text);
            return NormalizeCueText(text);
        }

        private static string BuildCueText(IEnumerable<string> lines)
        {
            List<string> cleaned = new();
            foreach (string line in lines)
            {
                string value = CleanInlineMarkup(line);
                if (value.Length > 0)
                {
                    cleaned.Add(value);
                }
            }

            return NormalizeCueText(string.Join("\n", cleaned));
        }

        private static string CleanInlineMarkup(string line)
        {
            string value = HtmlTagRegex.Replace(line, string.Empty);
            value = WebUtility.HtmlDecode(value);
            return value.Trim();
        }

        private static string NormalizeCueText(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            string[] rawLines = text.Split('\n');
            List<string> lines = new(rawLines.Length);
            foreach (string rawLine in rawLines)
            {
                lines.Add(rawLine.TrimEnd());
            }

            while (lines.Count > 0 && lines[0].Length == 0)
            {
                lines.RemoveAt(0);
            }

            while (lines.Count > 0 && lines[^1].Length == 0)
            {
                lines.RemoveAt(lines.Count - 1);
            }

            StringBuilder builder = new();
            bool previousBlank = false;
            foreach (string line in lines)
            {
                bool blank = line.Length == 0;
                if (blank && previousBlank)
                {
                    continue;
                }

                if (builder.Length > 0)
                {
                    builder.Append('\n');
                }

                builder.Append(line);
                previousBlank = blank;
            }

            return builder.ToString().Trim();
        }

        private static void AddCue(List<SubtitleCue> cues, TimeSpan start, TimeSpan end, string text, bool isTop)
        {
            if (string.IsNullOrWhiteSpace(text) || end <= start)
            {
                return;
            }

            if (start < TimeSpan.Zero)
            {
                start = TimeSpan.Zero;
            }

            cues.Add(new SubtitleCue
            {
                Start = start,
                End = end,
                Text = text,
                IsTop = isTop
            });
        }

        private static List<string> SplitAssFormat(string value)
        {
            string[] parts = value.Split(',');
            List<string> result = new(parts.Length);
            foreach (string part in parts)
            {
                result.Add(part.Trim());
            }

            return result;
        }

        private static List<string> SplitAssFields(string value, int count)
        {
            if (count <= 0)
            {
                count = 1;
            }

            string[] parts = value.Split(new[] { ',' }, count);
            List<string> result = new(parts.Length);
            foreach (string part in parts)
            {
                result.Add(part.Trim());
            }

            return result;
        }

        private static int GetAssFieldIndex(IReadOnlyList<string> format, string name)
        {
            for (int i = 0; i < format.Count; i++)
            {
                if (format[i].Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            return -1;
        }

        private static string? GetAssField(IReadOnlyList<string> fields, IReadOnlyList<string> format, string name)
        {
            int index = GetAssFieldIndex(format, name);
            return index >= 0 && index < fields.Count ? fields[index] : null;
        }

        private static int ParseInt(string value)
        {
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result) ? result : 0;
        }
    }
}
