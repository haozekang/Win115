using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging.Messages;
using CommunityToolkit.WinUI;
using LiteDB;
using RestSharp;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Tanovo.ExtensionMethods;
using Win115.Dtos;
using Win115.Entities;
using Win115.Enums;
using Win115.Handlers;
using Win115.Helpers;
using Win115.Models;
using Win115.Properties;
using Win115.Services;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace Win115.ViewModels
{
    public partial class DownloadListViewModel : ObservableRecipient
    {
        private SemaphoreSlim _semaphoreSlim = new SemaphoreSlim(1, 1);
        private LiteDatabase _db;
        private readonly DownloadEngine _downloadEngine;
        private readonly SystemInfoModel _system;
        private bool _isQueuePaused;
        private Channel<DownloadItemModel> DownloadQueue = Channel.CreateUnbounded<DownloadItemModel>();

        [ObservableProperty]
        public partial UserInfoModel User { get; set; }

        [ObservableProperty]
        public partial ObservableCollection<DownloadItemModel> DownloadItems { get; set; }

        public DownloadListViewModel(UserInfoModel user, SystemInfoModel system, LiteDatabase db, DownloadEngine downloadEngine)
        {
            User = user;
            _db = db;
            _downloadEngine = downloadEngine;
            _system = system;
            DownloadItems = new();

            Task.Factory.StartNew(ReadTask);
            Task.Factory.StartNew(CheckTaskState);

            Messenger.Register<ObservableRecipient, ValueChangedMessage<WeakMessengerTypes>, string>(this, nameof(MainViewModel), (r, msgType) =>
            {
                switch (msgType.Value)
                {
                    case WeakMessengerTypes.SignOut:
                        ClearData();
                        break;
                }
            });
        }

        /// <summary>
        /// 登出后，清理
        /// </summary>
        public void ClearData()
        {
            try
            {
                var col = _db.GetCollection<DownloadTaskEntity>(CollectionResource.DownloadTask);
                // 处理尚在队列，未读取到的任务（TryRead 避免等待一个永远不会结束的通道）
                while (DownloadQueue.Reader.TryRead(out var down))
                {
                    var find = col.Query().Where(x => x.Id == down.TaskId).SingleOrDefault();
                    if (find is null)
                    {
                        continue;
                    }
                    find.State = DownloadTaskStateEnum.Queued;
                    find.Size = down.Size;
                    find.Progress = down.Progress;
                    find.SavePath = down.SavePath;
                    find.Url = down.Url;
                    find.PickCode = down.PickCode;
                    col.Update(find);
                }
                // 处理正在处理的任务
                foreach (var down in DownloadItems)
                {
                    var find = col.Query().Where(x => x.Id == down.TaskId).SingleOrDefault();
                    if (find is null)
                    {
                        continue;
                    }
                    if (down.State == DownloadTaskStateEnum.Downloading)
                    {
                        find.State = DownloadTaskStateEnum.Paused;
                    }
                    find.Size = down.Size;
                    find.Progress = down.Progress;
                    find.SavePath = down.SavePath;
                    find.Url = down.Url;
                    find.PickCode = down.PickCode;
                    col.Update(find);
                }
                DownloadItems.Clear();
            }
            catch (Exception ex)
            {
                _ = LogHelper.Error(ex);
            }
        }

        /// <summary>
        /// 从数据库恢复当前账号的历史下载任务。
        /// 应用重启后调用，保证下载列表不丢失；已存在于列表中的任务会被跳过，可安全重复调用。
        /// </summary>
        public async Task RestorePersistedTasksAsync()
        {
            var userId = User.UserId;
            if (userId.IsBlank())
            {
                return;
            }
            try
            {
                var collection = _db.GetCollection<DownloadTaskEntity>(CollectionResource.DownloadTask);
                // 按 Id 倒序取，保证恢复后列表顺序与运行期一致（新任务在最上面）
                var entities = collection
                    .Find(x => x.UserId == userId)
                    .OrderByDescending(x => x.Id)
                    .ToList();
                if (entities.Count == 0)
                {
                    return;
                }
                if (App.DispatcherQueue is null)
                {
                    return;
                }
                await LogHelper.Trace($"恢复历史下载任务 {entities.Count} 条（用户 {userId}）");
                await App.DispatcherQueue.EnqueueAsync(() =>
                {
                    var existingIds = DownloadItems
                        .Where(item => item.TaskId is > 0)
                        .Select(item => item.TaskId!.Value)
                        .ToHashSet();
                    foreach (var down in entities)
                    {
                        if (!existingIds.Add(down.Id))
                        {
                            continue;
                        }
                        DownloadItems.Add(new DownloadItemModel
                        {
                            TaskId = down.Id,
                            Name = down.Name,
                            Progress = down.Progress,
                            Size = down.Size,
                            ParentTaskId = down.ParentTaskId,
                            IsFolder = down.IsFolder,
                            TotalFiles = down.TotalFiles,
                            State = down.State switch
                            {
                                DownloadTaskStateEnum.Failed => DownloadTaskStateEnum.Failed,
                                DownloadTaskStateEnum.Completed => DownloadTaskStateEnum.Completed,
                                DownloadTaskStateEnum.Canceled => DownloadTaskStateEnum.Canceled,
                                _ => DownloadTaskStateEnum.Paused
                            },
                            SavePath = down.SavePath,
                            PickCode = down.PickCode,
                            Url = down.Url,
                            SourceFolderId = down.SourceFolderId
                        });
                    }
                });
            }
            catch (Exception ex)
            {
                await LogHelper.Error(ex);
            }
        }

        private async Task ReadTask()
        {
            Debug.WriteLine($"===>Download task reader start!");
            try
            {
                await foreach (var item in DownloadQueue.Reader.ReadAllAsync())
                {
                    App.DispatcherQueue?.TryEnqueue(() =>
                    {
                        DownloadItems.Insert(0, item);
                    });
                }
            }
            finally
            {
            }
            Debug.WriteLine($"===>Download task reader close!");
        }

        private async Task CheckTaskState()
        {
            Debug.WriteLine($"===>Download task checker start!");
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
                try
                {
                    await App.DispatcherQueue!.EnqueueAsync(UpdateFolderAggregates);
                    await _semaphoreSlim.WaitAsync();
                    if (_isQueuePaused)
                    {
                        continue;
                    }
                    var downloadingTasks = DownloadItems.Where(t => !t.IsFolder && t.State == DownloadTaskStateEnum.Downloading);
                    var concurrentTasks = Math.Clamp(_system.DownloadConcurrentTasks, 1, DownloadSettings.MaxConcurrentTasks);
                    if (downloadingTasks.Count() >= concurrentTasks)
                    {
                        continue;
                    }
                    var newCount = concurrentTasks - downloadingTasks.Count();
                    var newStartTasks = DownloadItems.Where(t => !t.IsFolder && t.State == DownloadTaskStateEnum.Queued).Take(newCount);
                    foreach (var task in newStartTasks)
                    {
                        _ = DownloadFileAsync(task);
                    }
                }
                finally
                {
                    _semaphoreSlim.Release();
                }
            }
        }

        private async Task DownloadFileAsync(DownloadItemModel task)
        {
            if (task.State != DownloadTaskStateEnum.Queued)
            {
                return;
            }

            if (App.DispatcherQueue is not null)
            {
                await App.DispatcherQueue.EnqueueAsync(() =>
                {
                    if (task.State == DownloadTaskStateEnum.Queued)
                    {
                        task.Speed = 0;
                        task.RemainingTime = null;
                        task.State = DownloadTaskStateEnum.Downloading;
                    }
                });
            }
            else
            {
                task.Speed = 0;
                task.RemainingTime = null;
                task.State = DownloadTaskStateEnum.Downloading;
            }
            if (task.State != DownloadTaskStateEnum.Downloading)
            {
                return;
            }
            var collection = _db.GetCollection<DownloadTaskEntity>(CollectionResource.DownloadTask);
            var entity = collection.FindById(task.TaskId);
            if (entity is null)
            {
                task.State = DownloadTaskStateEnum.Failed;
                return;
            }

            try
            {
                if (task.Url.IsBlank() || task.SavePath.IsBlank() || task.Size is null or <= 0)
                {
                    throw new InvalidOperationException("下载任务缺少地址、保存路径或文件大小。");
                }

                DownloadResult? result = null;
                for (var urlRefreshAttempt = 0; urlRefreshAttempt <= 2; urlRefreshAttempt++)
                {
                    try
                    {
                        result = await _downloadEngine.DownloadAsync(
                            new Uri(task.Url),
                            task.SavePath,
                            task.Size.Value,
                            entity.DownloadedSize ?? 0,
                            entity.Segments,
                            () => task.State == DownloadTaskStateEnum.Downloading,
                            async progress =>
                            {
                                var progressValue = progress.TotalBytes > 0
                                    ? progress.DownloadedBytes * 1.0 / progress.TotalBytes
                                    : 0;
                                entity.DownloadedSize = progress.DownloadedBytes;
                                entity.Size = progress.TotalBytes;
                                entity.Progress = progressValue;
                                entity.Segments = progress.Segments;
                                collection.Update(entity);
                                if (App.DispatcherQueue is not null)
                                {
                                    await App.DispatcherQueue.EnqueueAsync(() =>
                                    {
                                        task.Size = progress.TotalBytes;
                                        task.Progress = progressValue;
                                        task.Speed = progress.BytesPerSecond;
                                        if (progress.BytesPerSecond > 0 && progress.TotalBytes > progress.DownloadedBytes)
                                        {
                                            task.RemainingTime = TimeSpan.FromSeconds(
                                                (progress.TotalBytes - progress.DownloadedBytes) / (double)progress.BytesPerSecond);
                                        }
                                    });
                                }
                            });
                        break;
                    }
                    catch (HttpRequestException ex) when (
                        ex.StatusCode == System.Net.HttpStatusCode.Forbidden &&
                        urlRefreshAttempt < 2 &&
                        task.State == DownloadTaskStateEnum.Downloading)
                    {
                        var refreshedUrl = await RefreshDownloadUrlAsync(task.PickCode!);
                        if (refreshedUrl.IsBlank() || string.Equals(refreshedUrl, task.Url, StringComparison.Ordinal))
                        {
                            throw;
                        }

                        task.Url = refreshedUrl;
                        entity.Url = refreshedUrl;
                        collection.Update(entity);
                        await Task.Delay(TimeSpan.FromSeconds(urlRefreshAttempt + 1));
                    }
                }

                if (result is null)
                {
                    throw new InvalidOperationException("下载地址刷新后仍无法继续下载。");
                }

                var resultTotal = result.TotalBytes > 0 ? result.TotalBytes : task.Size.Value;
                var resultProgress = resultTotal > 0 ? result.DownloadedBytes * 1.0 / resultTotal : 0;
                entity.Size = resultTotal;
                entity.DownloadedSize = result.DownloadedBytes;
                entity.Progress = resultProgress;
                entity.Segments = result.Segments;
                entity.State = result.IsCompleted ? DownloadTaskStateEnum.Completed : task.State;
                collection.Update(entity);
                await App.DispatcherQueue!.EnqueueAsync(() =>
                {
                    task.Size = resultTotal;
                    task.Progress = resultProgress;
                    task.Speed = 0;
                    task.RemainingTime = null;
                    if (result.IsCompleted)
                    {
                        task.State = DownloadTaskStateEnum.Completed;
                    }
                });
            }
            catch (Exception ex)
            {
                entity.State = DownloadTaskStateEnum.Failed;
                collection.Update(entity);
                App.DispatcherQueue?.TryEnqueue(() => task.State = DownloadTaskStateEnum.Failed);
                await LogHelper.Error(ex);
            }
        }

        private static async Task<string?> RefreshDownloadUrlAsync(string pickCode)
        {
            var request = new RestRequest(ApiResource.OpenUfileDownurl);
            request.AddOrUpdateParameter("pick_code", pickCode);
            request.AlwaysMultipartFormData = true;
            var response = await App.ProApiClient.PostAsync(request);
            if (!response.IsSuccessful || response.Content.IsBlank())
            {
                return null;
            }

            var dto = JsonSerializer.Deserialize<ProResponseDTO<Dictionary<string, OpenUfileDownurlDTO?>?>>(response.Content);
            return dto is { State: true, Data.Count: > 0 }
                ? dto.Data.First().Value?.Url?.Url
                : null;
        }

        /// <summary>
        /// 添加下载任务
        /// </summary>
        /// <param name="pk">文件唯一提取码</param>
        /// <param name="fileName">文件名称</param>
        /// <param name="fileSize">文件大小</param>
        /// <param name="saveDirPath">文件下载路径（为空时取默认下载目录）</param>
        /// <param name="start">立即启动下载（默认true）</param>
        /// <param name="progress">当前进度（默认0）</param>
        /// <returns></returns>
        public async Task AddTask(string pk, string fileName, long? fileSize, string saveDirPath = "", bool start = true, double progress = 0, int? parentTaskId = null)
        {
            if (pk.IsBlank())
            {
                return;
            }
            try
            {
                var req = new RestRequest(ApiResource.OpenUfileDownurl);
                req.AddOrUpdateParameter("pick_code", pk);
                req.AlwaysMultipartFormData = true;
                var res = await App.ProApiClient.PostAsync(req);
                if (!res.IsSuccessful || res.Content.IsBlank())
                {
                    return;
                }
                var dto = JsonSerializer.Deserialize<ProResponseDTO<Dictionary<string, OpenUfileDownurlDTO?>?>>(res.Content);
                if (dto is null || !dto.State || dto.Data is null || dto.Data.Count == 0)
                {
                    return;
                }
                // 下载记录
                var col = _db.GetCollection<DownloadTaskEntity>(CollectionResource.DownloadTask);
                var id = col.Insert(new DownloadTaskEntity
                {
                    Name = fileName,
                    Progress = progress,
                    State = start ? DownloadTaskStateEnum.Queued : DownloadTaskStateEnum.Paused,
                    SavePath = Path.Combine(saveDirPath, fileName),
                    Size = fileSize,
                    PickCode = pk,
                    Url = dto.Data.First().Value?.Url?.Url,
                    UserId = User.UserId,
                    ParentTaskId = parentTaskId
                });

                await DownloadQueue.Writer.WriteAsync(new DownloadItemModel
                {
                    TaskId = id,
                    Name = fileName,
                    Progress = progress,
                    State = start ? DownloadTaskStateEnum.Queued : DownloadTaskStateEnum.Paused,
                    SavePath = Path.Combine(saveDirPath, fileName),
                    Size = fileSize,
                    PickCode = pk,
                    Url = dto.Data.First().Value?.Url?.Url,
                    ParentTaskId = parentTaskId
                });
            }
            catch (Exception ex)
            {
                await LogHelper.Error(ex);
            }
        }

        [RelayCommand]
        public async Task ClearFinish()
        {
            if (DownloadItems.IsBlank())
            {
                return;
            }
            var col = _db.GetCollection<DownloadTaskEntity>(CollectionResource.DownloadTask);
            var pks = DownloadItems.Where(x => x.State == DownloadTaskStateEnum.Completed).Select(x => x.PickCode).ToArray();
            foreach (var pk in pks)
            {
                var item = DownloadItems.FirstOrDefault(x => x.PickCode == pk);
                if (item is null)
                {
                    continue;
                }
                col.DeleteMany(x => x.PickCode == item.PickCode && x.Name == item.Name && x.Size == item.Size && x.SavePath == item.SavePath && x.Url == item.Url);
                DownloadItems.Remove(item);
            }
        }

        [RelayCommand]
        public async Task PauseAll()
        {
            await _semaphoreSlim.WaitAsync();
            try
            {
                _isQueuePaused = true;
                var tasks = DownloadItems
                    .Where(item => item.State is DownloadTaskStateEnum.Downloading or DownloadTaskStateEnum.Queued)
                    .ToList();
                if (tasks.Count == 0)
                {
                    _isQueuePaused = false;
                    return;
                }

                await App.DispatcherQueue!.EnqueueAsync(() =>
                {
                    foreach (var task in tasks)
                    {
                        task.Speed = 0;
                        task.State = DownloadTaskStateEnum.Paused;
                    }
                });
                SaveTaskStates(tasks, DownloadTaskStateEnum.Paused);
            }
            finally
            {
                _semaphoreSlim.Release();
            }
        }

        public async Task<int> BeginFolderTaskAsync(string folderName, string savePath, string sourceFolderId)
        {
            var collection = _db.GetCollection<DownloadTaskEntity>(CollectionResource.DownloadTask);
            var entity = new DownloadTaskEntity
            {
                UserId = User.UserId,
                Name = folderName,
                SavePath = savePath,
                SourceFolderId = sourceFolderId,
                IsFolder = true,
                Progress = 0,
                State = DownloadTaskStateEnum.Queued,
                CreateTime = DateTime.Now
            };
            var id = collection.Insert(entity).AsInt32;
            var item = new DownloadItemModel
            {
                TaskId = id,
                Name = folderName,
                SavePath = savePath,
                SourceFolderId = sourceFolderId,
                IsFolder = true,
                Progress = 0,
                State = DownloadTaskStateEnum.Queued
            };
            await App.DispatcherQueue!.EnqueueAsync(() => DownloadItems.Insert(0, item));
            return id;
        }

        public void CompleteFolderCollection(int taskId, int totalFiles, long totalSize)
        {
            var folder = DownloadItems.FirstOrDefault(item => item.TaskId == taskId);
            if (folder is not null)
            {
                folder.TotalFiles = totalFiles;
                folder.Size = totalSize;
                if (totalFiles == 0)
                {
                    folder.Progress = 1;
                    folder.State = DownloadTaskStateEnum.Completed;
                }
            }
            var collection = _db.GetCollection<DownloadTaskEntity>(CollectionResource.DownloadTask);
            var entity = collection.FindById(taskId);
            if (entity is not null)
            {
                entity.TotalFiles = totalFiles;
                entity.Size = totalSize;
                if (totalFiles == 0)
                {
                    entity.Progress = 1;
                    entity.State = DownloadTaskStateEnum.Completed;
                }
                collection.Update(entity);
            }
            UpdateFolderAggregates();
        }

        private void UpdateFolderAggregates()
        {
            var collection = _db.GetCollection<DownloadTaskEntity>(CollectionResource.DownloadTask);
            foreach (var folder in DownloadItems.Where(item => item.IsFolder).ToList())
            {
                var children = DownloadItems.Where(item => item.ParentTaskId == folder.TaskId).ToList();
                if (children.Count == 0)
                {
                    continue;
                }

                var downloaded = children.Sum(item => (long)Math.Clamp((item.Size ?? 0) * (item.Progress ?? 0), 0, item.Size ?? 0));
                folder.TotalFiles = children.Count;
                folder.Size = children.Sum(item => item.Size ?? 0);
                folder.Progress = folder.Size > 0 ? downloaded / (double)folder.Size : 0;
                folder.Speed = children.Where(item => item.State == DownloadTaskStateEnum.Downloading).Sum(item => item.Speed ?? 0);
                folder.RemainingTime = folder.Speed > 0 && folder.Size > downloaded
                    ? TimeSpan.FromSeconds((folder.Size.Value - downloaded) / (double)folder.Speed.Value)
                    : null;
                folder.State = DeriveFolderState(children);

                var entity = collection.FindById(folder.TaskId);
                if (entity is not null)
                {
                    entity.DownloadedSize = downloaded;
                    entity.Size = folder.Size;
                    entity.TotalFiles = folder.TotalFiles;
                    entity.Progress = folder.Progress;
                    entity.State = folder.State;
                    collection.Update(entity);
                }
            }
        }

        private static DownloadTaskStateEnum DeriveFolderState(IReadOnlyCollection<DownloadItemModel> children)
        {
            if (children.All(item => item.State == DownloadTaskStateEnum.Completed)) return DownloadTaskStateEnum.Completed;
            if (children.Any(item => item.State == DownloadTaskStateEnum.Downloading)) return DownloadTaskStateEnum.Downloading;
            if (children.Any(item => item.State == DownloadTaskStateEnum.Queued)) return DownloadTaskStateEnum.Queued;
            if (children.All(item => item.State == DownloadTaskStateEnum.Paused)) return DownloadTaskStateEnum.Paused;
            if (children.Any(item => item.State == DownloadTaskStateEnum.Failed)) return DownloadTaskStateEnum.Failed;
            return DownloadTaskStateEnum.Canceled;
        }

        public async Task RetryTaskAsync(DownloadItemModel task)
        {
            var retryTasks = task.IsFolder
                ? DownloadItems.Where(item => item.ParentTaskId == task.TaskId
                    && item.State is DownloadTaskStateEnum.Failed or DownloadTaskStateEnum.Canceled).ToList()
                : [task];

            if (task.IsFolder && retryTasks.Count == 0)
            {
                if (task.SourceFolderId.IsNotBlank())
                {
                    await App.Resolve<MyFilesViewModel>().RestartFolderDownloadAsync(task);
                }
                return;
            }

            await App.DispatcherQueue!.EnqueueAsync(() =>
            {
                foreach (var item in retryTasks)
                {
                    item.Speed = 0;
                    item.RemainingTime = null;
                    item.State = DownloadTaskStateEnum.Queued;
                }
                if (task.IsFolder) task.State = DownloadTaskStateEnum.Queued;
            });
            SaveTaskStates(retryTasks, DownloadTaskStateEnum.Queued);
            UpdateFolderAggregates();
        }

        public void MarkFolderCollectionFailed(int taskId)
        {
            var folder = DownloadItems.FirstOrDefault(item => item.TaskId == taskId);
            if (folder is not null) folder.State = DownloadTaskStateEnum.Failed;
            var entity = _db.GetCollection<DownloadTaskEntity>(CollectionResource.DownloadTask).FindById(taskId);
            if (entity is not null)
            {
                entity.State = DownloadTaskStateEnum.Failed;
                _db.GetCollection<DownloadTaskEntity>(CollectionResource.DownloadTask).Update(entity);
            }
        }

        [RelayCommand]
        public async Task StartAll()
        {
            await _semaphoreSlim.WaitAsync();
            try
            {
                var tasks = DownloadItems
                    .Where(item => item.State == DownloadTaskStateEnum.Paused)
                    .ToList();
                if (tasks.Count == 0)
                {
                    _isQueuePaused = false;
                    return;
                }

                await App.DispatcherQueue!.EnqueueAsync(() =>
                {
                    foreach (var task in tasks)
                    {
                        task.State = DownloadTaskStateEnum.Queued;
                    }
                });
                _isQueuePaused = false;
                SaveTaskStates(tasks, DownloadTaskStateEnum.Queued);
            }
            finally
            {
                _semaphoreSlim.Release();
            }
        }

        private void SaveTaskStates(IEnumerable<DownloadItemModel> tasks, DownloadTaskStateEnum state)
        {
            var collection = _db.GetCollection<DownloadTaskEntity>(CollectionResource.DownloadTask);
            foreach (var task in tasks)
            {
                if (task.TaskId is not > 0)
                {
                    continue;
                }

                var entity = collection.FindById(task.TaskId.Value);
                if (entity is null)
                {
                    continue;
                }

                entity.State = state;
                collection.Update(entity);
            }
        }
    }
}
