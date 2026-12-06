using System;
using System.Collections.Generic;
using System.Linq;

namespace Win115.Models
{
    /// <summary>
    /// 一条字幕：时间区间与显示文本
    /// </summary>
    public sealed class SubtitleCue
    {
        public TimeSpan Start { get; init; }

        public TimeSpan End { get; init; }

        public string Text { get; init; } = string.Empty;

        /// <summary>
        /// 是否显示在画面顶部（ASS/SSA 的 \an7-9 或顶部样式）
        /// </summary>
        public bool IsTop { get; init; }
    }

    /// <summary>
    /// 解析后的字幕文件，按开始时间排序，可按播放位置查询当前字幕
    /// </summary>
    public sealed class SubtitleDocument
    {
        private readonly SubtitleCue[] _cues;

        public SubtitleDocument(string formatName, IEnumerable<SubtitleCue> cues)
        {
            FormatName = formatName;
            _cues = cues.OrderBy(c => c.Start).ToArray();
        }

        public string FormatName { get; }

        public IReadOnlyList<SubtitleCue> Cues => _cues;

        /// <summary>
        /// 获取指定播放位置正在显示的字幕（可能有重叠的多条）
        /// </summary>
        public IReadOnlyList<SubtitleCue> GetActiveCues(TimeSpan position)
        {
            if (_cues.Length == 0)
            {
                return Array.Empty<SubtitleCue>();
            }

            int low = 0;
            int high = _cues.Length - 1;
            int candidate = -1;
            while (low <= high)
            {
                int middle = low + (high - low) / 2;
                if (_cues[middle].Start <= position)
                {
                    candidate = middle;
                    low = middle + 1;
                }
                else
                {
                    high = middle - 1;
                }
            }

            if (candidate < 0)
            {
                return Array.Empty<SubtitleCue>();
            }

            int first = candidate;
            while (first > 0 && _cues[first - 1].End > position)
            {
                first--;
            }

            List<SubtitleCue> active = new(2);
            for (int i = first; i < _cues.Length && _cues[i].Start <= position; i++)
            {
                if (_cues[i].End > position)
                {
                    active.Add(_cues[i]);
                }
            }

            return active;
        }
    }
}
