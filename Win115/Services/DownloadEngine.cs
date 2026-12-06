using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Win115.Entities;
using Win115.Enums;
using Win115.Handlers;
using Win115.Models;

namespace Win115.Services
{
    /// <summary>
    /// 迅雷式 HTTP 分段下载引擎：探测远端文件 → 预分配文件 → 多连接并行 Range 下载 →
    /// 分片级重试与续传，并以固定 1 秒节奏上报平滑后的下载速度。
    /// </summary>
    public sealed class DownloadEngine
    {
        private const int MaxRetryCount = 4;
        private const int BufferSize = 128 * 1024;
        private const long MinimumSegmentSize = 4L * 1024 * 1024;

        private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan IdleReadTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan SpeedWindow = TimeSpan.FromSeconds(4);

        private readonly HttpClient _httpClient;
        private readonly SystemInfoModel _system;
        private readonly object _throttleLock = new();
        private long _nextWriteTimestamp;
        private long _throttleBytesPerSecond;

        public DownloadEngine(SystemInfoModel system)
        {
            _system = system;
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(30),
                MaxConnectionsPerServer = DownloadSettings.MaxSegmentCount * DownloadSettings.MaxConcurrentTasks,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10)
            };
            var tokenHandler = new TokenRefreshHandler { InnerHandler = handler };
            _httpClient = new HttpClient(tokenHandler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/140.0.0.0 Safari/537.36");
        }

        public async Task<DownloadResult> DownloadAsync(
            Uri uri,
            string savePath,
            long expectedSize,
            long legacyDownloadedSize,
            IReadOnlyCollection<DownloadSegmentEntity>? persistedSegments,
            Func<bool> shouldContinue,
            Func<DownloadProgress, Task> reportProgressAsync,
            CancellationToken cancellationToken = default)
        {
            if (expectedSize <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(expectedSize));
            }

            var remote = await ProbeAsync(uri, expectedSize, cancellationToken);
            var totalBytes = remote.TotalBytes > 0 ? remote.TotalBytes : expectedSize;
            var sizeMatches = totalBytes == expectedSize;
            var completedPrefix = sizeMatches ? Math.Clamp(legacyDownloadedSize, 0, totalBytes) : 0;
            var segmentCount = Math.Clamp(_system.DownloadSegmentCount, 1, DownloadSettings.MaxSegmentCount);
            var segments = CreateSegments(
                totalBytes,
                completedPrefix,
                sizeMatches ? persistedSegments : null,
                remote.SupportsRanges,
                segmentCount);

            Directory.CreateDirectory(Path.GetDirectoryName(savePath)!);
            await using var output = new FileStream(
                savePath,
                FileMode.OpenOrCreate,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 1,
                FileOptions.Asynchronous | FileOptions.RandomAccess);
            if (output.Length != totalBytes)
            {
                output.SetLength(totalBytes);
            }

            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var progressTask = ReportProgressAsync(
                segments,
                totalBytes,
                shouldContinue,
                reportProgressAsync,
                linkedCancellation.Token);
            try
            {
                var downloads = segments
                    .Where(segment => segment.Downloaded < segment.End - segment.Start + 1)
                    .Select(segment => DownloadSegmentWithRetryAsync(
                        uri,
                        output.SafeFileHandle,
                        segment,
                        shouldContinue,
                        linkedCancellation.Token));
                await Task.WhenAll(downloads);
            }
            finally
            {
                linkedCancellation.Cancel();
                try
                {
                    await progressTask;
                }
                catch (OperationCanceledException)
                {
                }
            }

            var keepDownloading = shouldContinue();
            foreach (var segment in segments.Where(segment =>
                segment.State is DownloadSegmentStateEnum.Downloading or DownloadSegmentStateEnum.Pending))
            {
                segment.State = keepDownloading
                    ? DownloadSegmentStateEnum.Completed
                    : DownloadSegmentStateEnum.Paused;
            }

            var downloaded = segments.Sum(segment => segment.Downloaded);
            var isCompleted = segments.All(segment => segment.Downloaded == segment.End - segment.Start + 1);
            try
            {
                // 收尾快照只更新进度与分片状态，速度归零由界面按任务状态展示。
                await reportProgressAsync(new DownloadProgress(
                    downloaded,
                    totalBytes,
                    0,
                    CloneSegments(segments)));
            }
            catch
            {
                // 应用退出时界面可能已销毁，收尾上报失败不应影响下载结果。
            }

            return new DownloadResult(isCompleted, downloaded, totalBytes, CloneSegments(segments));
        }

        private sealed record RemoteFileInfo(long TotalBytes, bool SupportsRanges);

        /// <summary>
        /// 用 Range: bytes=0-0 探测：206 表示支持分段，Content-Range 里的 Length 是真实文件大小；
        /// 200 表示服务端忽略 Range，只能单连接下载。
        /// </summary>
        private async Task<RemoteFileInfo> ProbeAsync(Uri uri, long expectedSize, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Range = new RangeHeaderValue(0, 0);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(HeaderTimeout);

            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token);

            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                var contentRange = response.Content.Headers.ContentRange;
                if (contentRange?.From is not null && contentRange.From != 0)
                {
                    return new RemoteFileInfo(expectedSize, false);
                }

                var total = contentRange?.Length ?? expectedSize;
                return new RemoteFileInfo(total > 0 ? total : expectedSize, total > 0);
            }

            if (response.StatusCode == HttpStatusCode.OK)
            {
                var length = response.Content.Headers.ContentLength ?? expectedSize;
                return new RemoteFileInfo(length > 0 ? length : expectedSize, false);
            }

            // 403 等错误交给上层刷新下载地址：EnsureSuccessStatusCode 会把状态码带进 HttpRequestException。
            response.EnsureSuccessStatusCode();
            return new RemoteFileInfo(expectedSize, false);
        }

        private static List<DownloadSegmentEntity> CreateSegments(
            long fileSize,
            long completedPrefix,
            IReadOnlyCollection<DownloadSegmentEntity>? persistedSegments,
            bool supportsRanges,
            int configuredSegmentCount)
        {
            if (supportsRanges && HasValidSegments(persistedSegments, fileSize))
            {
                return persistedSegments!
                    .OrderBy(segment => segment.Start)
                    .Select(CloneSegment)
                    .Select((segment, index) =>
                    {
                        segment.Index = index;
                        segment.State = segment.Downloaded == segment.End - segment.Start + 1
                            ? DownloadSegmentStateEnum.Completed
                            : DownloadSegmentStateEnum.Pending;
                        return segment;
                    })
                    .ToList();
            }

            if (completedPrefix >= fileSize)
            {
                return
                [
                    new DownloadSegmentEntity
                    {
                        Index = 0,
                        Start = 0,
                        End = fileSize - 1,
                        Downloaded = fileSize,
                        State = DownloadSegmentStateEnum.Completed
                    }
                ];
            }

            if (!supportsRanges)
            {
                return
                [
                    new DownloadSegmentEntity { Index = 0, Start = 0, End = fileSize - 1 }
                ];
            }

            var remaining = fileSize - completedPrefix;
            if (remaining < MinimumSegmentSize)
            {
                return
                [
                    new DownloadSegmentEntity
                    {
                        Index = 0,
                        Start = 0,
                        End = fileSize - 1,
                        Downloaded = completedPrefix
                    }
                ];
            }

            var count = (int)Math.Min(configuredSegmentCount, Math.Max(1, remaining / MinimumSegmentSize));
            var result = new List<DownloadSegmentEntity>(count + (completedPrefix > 0 ? 1 : 0));
            if (completedPrefix > 0)
            {
                result.Add(new DownloadSegmentEntity
                {
                    Index = 0,
                    Start = 0,
                    End = completedPrefix - 1,
                    Downloaded = completedPrefix,
                    State = DownloadSegmentStateEnum.Completed
                });
            }

            var segmentSize = remaining / count;
            var offset = completedPrefix;
            for (var index = 0; index < count; index++)
            {
                var end = index == count - 1 ? fileSize - 1 : offset + segmentSize - 1;
                result.Add(new DownloadSegmentEntity
                {
                    Index = result.Count,
                    Start = offset,
                    End = end
                });
                offset = end + 1;
            }

            return result;
        }

        private static bool HasValidSegments(IReadOnlyCollection<DownloadSegmentEntity>? segments, long fileSize)
        {
            if (segments is not { Count: > 0 })
            {
                return false;
            }

            var ordered = segments.OrderBy(segment => segment.Start).ToList();
            if (ordered[0].Start != 0 || ordered[^1].End != fileSize - 1)
            {
                return false;
            }

            for (var index = 0; index < ordered.Count; index++)
            {
                var segment = ordered[index];
                if (segment.End < segment.Start || segment.End >= fileSize ||
                    segment.Downloaded < 0 || segment.Downloaded > segment.End - segment.Start + 1 ||
                    (index > 0 && ordered[index - 1].End + 1 != segment.Start))
                {
                    return false;
                }
            }

            return true;
        }

        private async Task DownloadSegmentWithRetryAsync(
            Uri uri,
            SafeFileHandle fileHandle,
            DownloadSegmentEntity segment,
            Func<bool> shouldContinue,
            CancellationToken cancellationToken)
        {
            segment.State = DownloadSegmentStateEnum.Downloading;
            for (var attempt = 0; ; attempt++)
            {
                if (!shouldContinue())
                {
                    segment.State = DownloadSegmentStateEnum.Paused;
                    return;
                }

                try
                {
                    await DownloadSegmentAsync(uri, fileHandle, segment, shouldContinue, cancellationToken);
                    segment.State = shouldContinue()
                        ? DownloadSegmentStateEnum.Completed
                        : DownloadSegmentStateEnum.Paused;
                    return;
                }
                catch (Exception ex) when (
                    IsRetryable(ex) &&
                    !cancellationToken.IsCancellationRequested &&
                    shouldContinue() &&
                    attempt < MaxRetryCount)
                {
                    // 指数退避 + 按分片错峰，避免所有连接同时重试打爆源站。
                    var jitterMilliseconds = segment.Index * 150;
                    await Task.Delay(
                        TimeSpan.FromMilliseconds(1000 * Math.Pow(2, attempt) + jitterMilliseconds),
                        cancellationToken);
                }
                catch
                {
                    segment.State = shouldContinue()
                        ? DownloadSegmentStateEnum.Failed
                        : DownloadSegmentStateEnum.Paused;
                    throw;
                }
            }
        }

        private async Task DownloadSegmentAsync(
            Uri uri,
            SafeFileHandle fileHandle,
            DownloadSegmentEntity segment,
            Func<bool> shouldContinue,
            CancellationToken cancellationToken)
        {
            var requestStart = segment.Start + segment.Downloaded;
            if (requestStart > segment.End)
            {
                return;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Range = new RangeHeaderValue(requestStart, segment.End);
            using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            headerTimeout.CancelAfter(HeaderTimeout);

            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                headerTimeout.Token);
            var contentRange = response.Content.Headers.ContentRange;
            var isRequestedRange = response.StatusCode == HttpStatusCode.PartialContent &&
                (contentRange?.From is null || contentRange.From == requestStart);
            var isCompleteResponse = response.StatusCode == HttpStatusCode.OK && requestStart == 0 && segment.Start == 0;
            if (!isRequestedRange && !isCompleteResponse)
            {
                var rawContentRange = response.Content.Headers.TryGetValues("Content-Range", out var values)
                    ? string.Join(",", values)
                    : "<缺失>";
                throw new HttpRequestException(
                    $"服务器未返回请求的字节范围：请求 bytes={requestStart}-{segment.End}，" +
                    $"HTTP {(int)response.StatusCode}，Content-Range={rawContentRange}。",
                    null,
                    response.StatusCode);
            }

            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var idleTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            idleTimeout.CancelAfter(IdleReadTimeout);

            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                while (shouldContinue())
                {
                    var downloaded = segment.Downloaded;
                    var remaining = segment.End - segment.Start + 1 - downloaded;
                    if (remaining <= 0)
                    {
                        return;
                    }

                    int bytesRead;
                    try
                    {
                        bytesRead = await input.ReadAsync(
                            buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)),
                            idleTimeout.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new IOException($"下载连接超过 {IdleReadTimeout.TotalSeconds:F0} 秒没有收到数据。");
                    }

                    if (bytesRead == 0)
                    {
                        throw new EndOfStreamException("下载响应在分片完成前结束。");
                    }

                    await ThrottleAsync(bytesRead, cancellationToken);
                    // 限速等待是主动行为，不应计入“连接无数据”的超时。
                    idleTimeout.CancelAfter(IdleReadTimeout);
                    await RandomAccess.WriteAsync(
                        fileHandle,
                        buffer.AsMemory(0, bytesRead),
                        segment.Start + downloaded,
                        cancellationToken);
                    segment.Downloaded = downloaded + bytesRead;
                    idleTimeout.CancelAfter(IdleReadTimeout);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private async Task ThrottleAsync(int bytes, CancellationToken cancellationToken)
        {
            var bytesPerSecond = (long)Math.Max(0, _system.DownloadSpeedLimitKbps) * 1024;
            if (bytesPerSecond == 0)
            {
                lock (_throttleLock)
                {
                    _nextWriteTimestamp = 0;
                }
                return;
            }

            long delayTicks;
            lock (_throttleLock)
            {
                var now = Stopwatch.GetTimestamp();
                if (_throttleBytesPerSecond != bytesPerSecond)
                {
                    _throttleBytesPerSecond = bytesPerSecond;
                    _nextWriteTimestamp = now;
                }
                var start = Math.Max(now, _nextWriteTimestamp);
                delayTicks = start - now;
                var durationTicks = (long)Math.Ceiling(
                    bytes * (double)Stopwatch.Frequency / bytesPerSecond);
                _nextWriteTimestamp = start + durationTicks;
            }

            if (delayTicks > 0)
            {
                var delay = TimeSpan.FromSeconds(delayTicks / (double)Stopwatch.Frequency);
                await Task.Delay(delay, cancellationToken);
            }
        }

        private static async Task ReportProgressAsync(
            IReadOnlyCollection<DownloadSegmentEntity> segments,
            long totalBytes,
            Func<bool> shouldContinue,
            Func<DownloadProgress, Task> reportProgressAsync,
            CancellationToken cancellationToken)
        {
            var meter = new SpeedMeter(segments.Sum(segment => segment.Downloaded));
            using var timer = new PeriodicTimer(ProgressInterval);
            while (shouldContinue() && await timer.WaitForNextTickAsync(cancellationToken))
            {
                var currentBytes = segments.Sum(segment => segment.Downloaded);
                var speed = meter.Sample(currentBytes);
                await reportProgressAsync(new DownloadProgress(
                    currentBytes,
                    totalBytes,
                    speed,
                    CloneSegments(segments)));
            }
        }

        private static bool IsRetryable(Exception exception) =>
            exception is HttpRequestException or IOException or TaskCanceledException;

        private static List<DownloadSegmentEntity> CloneSegments(IEnumerable<DownloadSegmentEntity> segments) =>
            segments.Select(CloneSegment).ToList();

        private static DownloadSegmentEntity CloneSegment(DownloadSegmentEntity segment) => new()
        {
            Index = segment.Index,
            Start = segment.Start,
            End = segment.End,
            State = segment.State,
            Downloaded = segment.Downloaded
        };

        /// <summary>
        /// 按时间窗口计算速度并做指数平滑，避免单次采样抖动让界面数字乱跳。
        /// </summary>
        private sealed class SpeedMeter
        {
            private readonly List<(double Seconds, long Bytes)> _samples = new();
            private long _smoothedBytesPerSecond;

            public SpeedMeter(long initialBytes)
            {
                _samples.Add((Now(), initialBytes));
            }

            public long Sample(long bytes)
            {
                var now = Now();
                _samples.Add((now, bytes));

                while (_samples.Count > 2 && now - _samples[0].Seconds > SpeedWindow.TotalSeconds)
                {
                    _samples.RemoveAt(0);
                }

                var first = _samples[0];
                var seconds = now - first.Seconds;
                if (seconds < 0.5)
                {
                    return _smoothedBytesPerSecond;
                }

                var rawSpeed = Math.Max(0, (bytes - first.Bytes) / seconds);
                _smoothedBytesPerSecond = _smoothedBytesPerSecond <= 0
                    ? (long)rawSpeed
                    : (long)((_smoothedBytesPerSecond * 0.55) + (rawSpeed * 0.45));
                return _smoothedBytesPerSecond;
            }

            private static double Now() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        }
    }

    public sealed record DownloadProgress(long DownloadedBytes, long TotalBytes, long BytesPerSecond, List<DownloadSegmentEntity> Segments);
    public sealed record DownloadResult(bool IsCompleted, long DownloadedBytes, long TotalBytes, List<DownloadSegmentEntity> Segments);
}
