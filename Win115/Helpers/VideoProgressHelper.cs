using RestSharp;
using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Tanovo.ExtensionMethods;
using Win115.Dtos;
using Win115.Properties;

namespace Win115.Helpers
{
    /// <summary>
    /// 记忆视频播放进度接口（/open/video/history）的读取与上报。
    /// 读取失败不会打断播放，统一按 0 处理；上报失败只记录日志。
    /// </summary>
    public static class VideoProgressHelper
    {
        /// <summary>
        /// 获取视频已记录的播放位置（秒）；没有记录或读取失败时返回 0。
        /// </summary>
        public static async Task<long> GetProgressSecondsAsync(string pickCode)
        {
            if (pickCode.IsBlank())
            {
                return 0;
            }

            try
            {
                var request = new RestRequest(ApiResource.OpenVideoHistory);
                request.AddQueryParameter("pick_code", pickCode);
                var response = await App.ProApiClient.GetAsync(request);
                if (!response.IsSuccessful || response.Content.IsBlank())
                {
                    await LogHelper.Error($"获取视频播放进度失败：{response.StatusCode} {response.ErrorMessage}");
                    return 0;
                }

                // 接口在没有记录时 data 为空数组，有记录时为对象，两种结构都要兼容
                try
                {
                    var arrayDto = AppJsonContext.Deserialize<ProResponseDTO<OpenVideoHistoryDTO[]?>>(response.Content);
                    if (arrayDto is null || !arrayDto.State)
                    {
                        await LogHelper.Error($"获取视频播放进度失败：{arrayDto?.Code} {arrayDto?.Message}");
                        return 0;
                    }

                    // 正常情况下只有一条记录；若返回多条则取最近添加的一条
                    return arrayDto.Data?
                        .OrderByDescending(item => item.AddTime ?? 0)
                        .Select(item => item.Time ?? 0)
                        .FirstOrDefault() ?? 0;
                }
                catch (JsonException)
                {
                    var objectDto = AppJsonContext.Deserialize<ProResponseDTO<OpenVideoHistoryDTO?>>(response.Content);
                    if (objectDto is null || !objectDto.State)
                    {
                        await LogHelper.Error($"获取视频播放进度失败：{objectDto?.Code} {objectDto?.Message}");
                        return 0;
                    }

                    return Math.Max(0, objectDto.Data?.Time ?? 0);
                }
            }
            catch (Exception ex)
            {
                await LogHelper.Error(ex);
                return 0;
            }
        }

        /// <summary>
        /// 上报视频播放进度；watchEnd 表示视频已播放完毕。
        /// </summary>
        public static async Task<bool> SaveProgressAsync(string pickCode, long seconds, bool watchEnd)
        {
            if (pickCode.IsBlank())
            {
                return false;
            }

            try
            {
                var request = new RestRequest(ApiResource.OpenVideoHistory, Method.Post);
                request.AddOrUpdateParameter("pick_code", pickCode);
                request.AddOrUpdateParameter("time", $"{Math.Max(0, seconds)}");
                request.AddOrUpdateParameter("watch_end", watchEnd ? "1" : "0");
                request.AlwaysMultipartFormData = true;

                var response = await App.ProApiClient.PostAsync(request);
                if (!response.IsSuccessful || response.Content.IsBlank())
                {
                    await LogHelper.Error($"上报视频播放进度失败：{response.StatusCode} {response.ErrorMessage}");
                    return false;
                }

                var dto = AppJsonContext.Deserialize<ProResponseDTO>(response.Content);
                if (dto is null || !dto.State)
                {
                    await LogHelper.Error($"上报视频播放进度失败：{dto?.Code} {dto?.Message}");
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                await LogHelper.Error(ex);
                return false;
            }
        }
    }
}
