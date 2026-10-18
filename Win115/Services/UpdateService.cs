using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Win115.Helpers;

namespace Win115.Services
{
    public partial class UpdateService : ObservableObject
    {
        private const string VersionUrl = "https://raw.githubusercontent.com/haozekang/Win115/main/.version";
        private static readonly HttpClient HttpClient = new()
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

        private readonly SemaphoreSlim _checkLock = new(1, 1);

        [ObservableProperty]
        public partial bool IsUpdateAvailable { get; private set; }

        [ObservableProperty]
        public partial Version? LatestVersion { get; private set; }

        public Version CurrentVersion { get; } = ResolveCurrentVersion();

        /// <summary>
        /// 解析当前运行程序的版本号。
        /// 打包运行（MSIX）时读取已安装包清单的版本，与 Microsoft Store 上显示的版本一致；
        /// 未打包运行时回退读取 exe/dll 的文件版本；都取不到时再回退到程序集版本。
        /// </summary>
        private static Version ResolveCurrentVersion()
        {
            try
            {
                var version = Windows.ApplicationModel.Package.Current.Id.Version;
                return new Version(version.Major, version.Minor, version.Build, version.Revision);
            }
            catch
            {
                // 没有包上下文（未打包运行）时忽略，继续走文件版本回退。
            }

            try
            {
                var exePath = Assembly.GetEntryAssembly()?.Location;
                if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                {
                    var fileVersion = FileVersionInfo.GetVersionInfo(exePath).FileVersion;
                    if (Version.TryParse(fileVersion, out var parsed))
                    {
                        return parsed;
                    }
                }
            }
            catch
            {
                // 读取文件版本失败时忽略，继续走程序集版本回退。
            }

            return Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0, 0);
        }

        public async Task<bool> CheckForUpdatesAsync()
        {
            await _checkLock.WaitAsync();

            try
            {
                var versionText = (await HttpClient.GetStringAsync(VersionUrl)).Trim();
                if (!Version.TryParse(versionText, out var latestVersion) ||
                    latestVersion.Revision < 0)
                {
                    await LogHelper.Error($"GitHub .version 内容无效：{versionText}");
                    return false;
                }

                LatestVersion = latestVersion;
                IsUpdateAvailable = latestVersion > CurrentVersion;
                return true;
            }
            catch (Exception ex)
            {
                await LogHelper.Trace(ex);
                return false;
            }
            finally
            {
                _checkLock.Release();
            }
        }
    }
}
