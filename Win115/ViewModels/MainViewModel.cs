using Autofac;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Messaging.Messages;
using LiteDB;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using RestSharp;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Tanovo.ExtensionMethods;
using Win115.Dtos;
using Win115.Entities;
using Win115.Enums;
using Win115.Helpers;
using Win115.Models;
using Win115.Properties;
using Win115.Services;
using Win115.Views;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace Win115.ViewModels
{
    public partial class MainViewModel : ObservableRecipient
    {
        private LiteDatabase _db;
        private DownloadListViewModel _downloadListViewModel { get; set; }
        private readonly SemaphoreSlim _historyLock = new(1, 1);
        // 已经恢复过历史任务的用户，避免重复查询数据库
        private string _historyLoadedUserId = string.Empty;
        public Frame? _rootFrame { get; set; }
        public Type? _currentPageType { get; set; }

        [ObservableProperty]
        public partial UserInfoModel User { get; set; }

        [ObservableProperty]
        public partial string? Title { get; set; } = "115 Plus";

        [ObservableProperty]
        public partial ObservableCollection<NavigationViewItem> MenuItems { get; set; } = new ObservableCollection<NavigationViewItem>()
        {
            new NavigationViewItem { Icon = new FontIcon() { Glyph = "\uE977" }, Content = "我的文件", Tag = MenuKeys.MyFiles },
            new NavigationViewItem { Icon = new FontIcon() { Glyph = "\uE74D" }, Content = "回收站", Tag = MenuKeys.BackStation },
            new NavigationViewItem { Icon = new FontIcon() { Glyph = "\uEBD3" }, Content = "云下载", Tag = MenuKeys.CloudDownload },
            new NavigationViewItem { Icon = new FontIcon() { Glyph = "\uE896" }, Content = "下载列表", Tag = MenuKeys.DownloadList },
            new NavigationViewItem { Icon = new FontIcon() { Glyph = "\uE898" }, Content = "上传列表", Tag = MenuKeys.UploadList },
            new NavigationViewItem { Icon = new FontIcon() { Glyph = "\uEDE4" }, Content = "搜索", Tag = MenuKeys.SearchFiles },
        };

        [ObservableProperty]
        public partial ObservableCollection<NavigationViewItem> FooterMenuItems { get; set; } = new ObservableCollection<NavigationViewItem>()
        {
            new NavigationViewItem { Icon = new FontIcon() { Glyph = "\uE946" }, Content = "关于", Tag = MenuKeys.About },
            new NavigationViewItem { Icon = new FontIcon() { Glyph = "\uE705" }, Content = "隐私策略", Tag = MenuKeys.PrivacyPolicy },
            new NavigationViewItem { Icon = new FontIcon() { Glyph = "\uE713" }, Content = "设置", Tag = MenuKeys.Settings },
        };

        [ObservableProperty]
        public partial object? SelectedItem { get; set; } = null;

        public MainViewModel(UserInfoModel user, LiteDatabase db, DownloadListViewModel downloadListViewModel, UpdateService updateService)
        {
            User = user;
            _db = db;
            _downloadListViewModel = downloadListViewModel;
            var aboutItem = FooterMenuItems.First(item => (MenuKeys)item.Tag == MenuKeys.About);
            var updateBadge = new InfoBadge
            {
                Background = new SolidColorBrush(Microsoft.UI.Colors.Red),
                Visibility = Visibility.Collapsed
            };
            aboutItem.InfoBadge = updateBadge;
            updateService.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(UpdateService.IsUpdateAvailable))
                {
                    updateBadge.Visibility = updateService.IsUpdateAvailable
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                }
            };
            // 登录状态或用户变化时（自动登录、扫码登录、切换账号），重新载入历史传输记录
            User.PropertyChanged += User_PropertyChanged;
            _ = AutoLoginAsync();
        }

        /// <summary>
        /// 登录成功后载入历史下载、上传记录，保证重启应用后任务列表不丢失
        /// </summary>
        private void User_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is not (nameof(UserInfoModel.IsLogin) or nameof(UserInfoModel.UserId)))
            {
                return;
            }
            if (User.IsLogin != true || User.UserId.IsBlank())
            {
                // 登出或用户信息被清空，允许下次登录时重新恢复
                _historyLoadedUserId = string.Empty;
                return;
            }
            _ = LoadHistory();
        }

        private async Task AutoLoginAsync()
        {
            if (App.CodeVerifier.IsBlank())
            {
                App.CodeVerifier = string.Join("", "QWERTYUIOPASDFGHJKLZXCVBNMqwertyuiopasdfghjklzxcvbnm0123456789".ToCharArray().GetRandomItems(64)!);
            }
            var col = _db.GetCollection<TokenEntity>(CollectionResource.Tokens);
            var find = col.Query().Where(x => x.RefreshExpiresIn > DateTime.Now).OrderByDescending(x => x.Id).FirstOrDefault();
            if (find is null)
            {
                return;
            }
            var um = App.Resolve<UserInfoModel>();
            var token = find.AccessToken;
            var tokenExpiresIn = find.AccessExpiresIn;
            var refreshToken = find.RefreshToken;
            var refreshExpiresIn = find.RefreshExpiresIn;
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(refreshToken))
            {
                return;
            }
            um.RefreshToken = refreshToken;
            um.AccessToken = token;
            um.ExpiresIn = find.AccessExpiresIn;
            try
            {
                var reqUserInfo = new RestRequest(ApiResource.OpenUserInfo);
                var resUserInfo = await App.ProApiClient.GetAsync(reqUserInfo);
                if (resUserInfo is null || resUserInfo.Content is null)
                {
                    return;
                }
                await LogHelper.Trace(resUserInfo.Content);
                var state = JsonSerializer.Deserialize<ProResponseDTO>(resUserInfo.Content!);
                if (state is null)
                {
                    return;
                }
                if (state.State != true)
                {
                    if (state.Code == 40140123 
                        || state.Code == 40140124
                        || state.Code == 40140125
                        || state.Code == 40140126)
                    {
                        User.ExpiresIn = DateTime.MinValue;
                        resUserInfo = await App.ProApiClient.GetAsync(reqUserInfo);
                    }
                    else
                    {
                        await App.ShowMessageBar($"{state.Message}", "错误", severity: InfoBarSeverity.Error, autoClose: TimeSpan.FromSeconds(5));
                        return;
                    }
                }
                var userInfo = JsonSerializer.Deserialize<ProResponseDTO<OpenUserInfoDTO>>(resUserInfo.Content!);
                if (userInfo is null || userInfo.Data is null)
                {
                    return;
                }
                um.IsLogin = true;
                um.UserId = $"{userInfo.Data.UserId}";
                um.UserName = userInfo.Data.UserName!;
                um.FaceS = userInfo.Data.UserFaceS!;
                um.FaceM = userInfo.Data.UserFaceM!;
                um.FaceL = userInfo.Data.UserFaceL!;
                um.AllTotalSize = userInfo.Data.RtSpaceInfo?.AllTotal?.Size ?? 0;
                um.AllTotalFormat = userInfo.Data.RtSpaceInfo?.AllTotal?.SizeFormat ?? string.Empty;
                um.AllRemainSize = userInfo.Data.RtSpaceInfo?.AllRemain?.Size ?? 0;
                um.AllRemainFormat = userInfo.Data.RtSpaceInfo?.AllRemain?.SizeFormat ?? string.Empty;
                um.AllUseSize = userInfo.Data.RtSpaceInfo?.AllUse?.Size ?? 0;
                um.AllUseFormat = userInfo.Data.RtSpaceInfo?.AllUse?.SizeFormat ?? string.Empty;
                um.VipLevelName = userInfo.Data.VipInfo?.LevelName ?? string.Empty;
                um.VipExpire = userInfo.Data.VipInfo?.Expire > 0 ? DateTimeOffset.FromUnixTimeSeconds(userInfo.Data.VipInfo.Expire.Value).AddHours(8).DateTime : null;

                var vm = App.Resolve<MyFilesViewModel>();
                await App.ShowMessageBar($"用户【{um.UserName}】登录成功，欢迎您使用！", "信息", severity: InfoBarSeverity.Success, autoClose: TimeSpan.FromSeconds(3));
                await App.SetFace(um.FaceS);
                await vm.RefreshFilesCommand.ExecuteAsync(null);
                await LoadHistory();
            }
            catch (Exception ex)
            {
                await LogHelper.Error(ex);
            }
        }

        [RelayCommand]
        public async Task LoadHistory()
        {
            if (User.IsLogin != true || User.UserId.IsBlank())
            {
                return;
            }
            await _historyLock.WaitAsync();
            try
            {
                // 双重检查：等待锁期间用户可能已登出或已切换账号
                var userId = User.UserId;
                if (User.IsLogin != true || userId.IsBlank())
                {
                    return;
                }
                if (string.Equals(_historyLoadedUserId, userId, StringComparison.Ordinal))
                {
                    return;
                }

                // 载入历史下载记录
                await _downloadListViewModel.RestorePersistedTasksAsync();

                // 载入历史上传记录
                await App.Resolve<UploadListViewModel>().RestorePersistedTasksAsync();

                // 恢复过程中可能已登出/切换账号，只在仍是同一账号时记录
                if (User.IsLogin == true && string.Equals(User.UserId, userId, StringComparison.Ordinal))
                {
                    _historyLoadedUserId = userId;
                }
            }
            catch (Exception ex)
            {
                await LogHelper.Error(ex);
            }
            finally
            {
                _historyLock.Release();
            }
        }

        [RelayCommand]
        public async Task OfflineDownload()
        {
            if (User.IsLogin != true)
            {
                await App.ShowMessageBar($"请登录后再使用！", "警告", severity: InfoBarSeverity.Warning, autoClose: TimeSpan.FromSeconds(3));
                return;
            }
            var title = new StackPanel
            {
                Orientation = Orientation.Horizontal,
            };
            title.Children.Add(new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 24,
                FontWeight = FontWeights.Bold,
                Text = "添加离线下载",
                Margin = new Thickness(10, 0, 0, 0),
            });
            using var scope = App.CreateScope();
            var vm = scope.Resolve<NewCloudDownloadViewModel>();
            NewCloudDownloadContentDialog dialog = new NewCloudDownloadContentDialog(vm);
            dialog.XamlRoot = App.XamlRoot;
            dialog.Title = title;
            dialog.PrimaryButtonText = "保存";
            dialog.SecondaryButtonText = "取消";
            dialog.DefaultButton = ContentDialogButton.Primary;
            dialog.PrimaryButtonCommand = OfflineAddTaskCommand;
            dialog.PrimaryButtonCommandParameter = vm;
            await dialog.ShowAsync();
        }

        [RelayCommand]
        public async Task OfflineAddTask(NewCloudDownloadViewModel vm)
        {
            if (vm is null)
            {
                return;
            }
            var req = new RestRequest(ApiResource.OpenOfflineAddTaskUrls);
            req.AddParameter("urls", vm.Urls);
            req.AddParameter("wp_path_id", $"{vm.SavePathId}");
            var res = await App.ProApiClient.PostAsync(req);
            if (!res.IsSuccessful || res.Content.IsBlank())
            {
                return;
            }
            var dto = JsonSerializer.Deserialize<ProResponseDTO>(res.Content);
            if (dto is null)
            {
                return;
            }
            if (!dto.State)
            {
                return;
            }
            await App.JumpPage(MenuKeys.CloudDownload);
            var viewModel = App.Resolve<CloudDownloadViewModel>();
            await viewModel.RefreshTasksCommand.ExecuteAsync(null);
        }

        [RelayCommand]
        public async Task Login()
        {
            if (User.IsLogin)
            {
                return;
            }
            var title = new StackPanel
            {
                Orientation = Orientation.Horizontal,
            };
            title.Children.Add(new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 24,
                FontWeight = FontWeights.Bold,
                Text = "登录",
                Margin = new Thickness(10, 0, 0, 0),
            });
            using var scope = App.CreateScope();
            var vm = scope.Resolve<LoginViewModel>();
            ContentDialog dialog = new ContentDialog();
            dialog.XamlRoot = App.XamlRoot;
            dialog.Style = Application.Current.Resources["DefaultContentDialogStyle"] as Style;
            dialog.Title = title;
            dialog.PrimaryButtonText = "取消";
            dialog.DefaultButton = ContentDialogButton.Primary;
            dialog.Content = new LoginPage(vm)
            {
                Tag = dialog
            };
            await dialog.ShowAsync();
            GC.Collect();
        }

        [RelayCommand]
        public void UserInfo()
        {
            NavigateToPage(typeof(UserPage));
        }

        [RelayCommand]
        public async Task SignOut()
        {
            // 清理登录记录
            try
            {
                var col = _db.GetCollection<TokenEntity>(CollectionResource.Tokens);
                col.DeleteAll();
            }
            catch (Exception ex)
            {
                await LogHelper.Error(ex);
            }

            // 清理视图
            try
            {
                User.IsLogin = false;
                User.UserId = string.Empty;
                User.UserName = string.Empty;
                User.FaceS = string.Empty;
                User.FaceM = string.Empty;
                User.FaceL = string.Empty;
                User.AllTotalSize = 0;
                User.AllTotalFormat = string.Empty;
                User.AllRemainSize = 0;
                User.AllRemainFormat = string.Empty;
                User.AllUseSize = 0;
                User.AllUseFormat = string.Empty;
                User.VipLevelName = string.Empty;
                User.VipExpire = null;

                WeakReferenceMessenger.Default.Send(new ValueChangedMessage<WeakMessengerTypes>(WeakMessengerTypes.SignOut), nameof(MainViewModel));
            }
            catch(Exception ex)
            {
                await LogHelper.Error(ex);
            }

        }

        public void NavigateToPage(Type? type)
        {
            if (_rootFrame is null || type is null)
            {
                return;
            }
            if (_currentPageType == type)
            {
                return;
            }
            // 用户\搜索结果 没有按钮
            if (type == typeof(UserPage) || type == typeof(SearchFilesPage))
            {
                SelectedItem = null;
            }
            DispatcherQueue.GetForCurrentThread().TryEnqueue(() =>
            {
                _rootFrame.Navigate(type);
                _currentPageType = type;
            });
        }

        public void NavigateToBlank()
        {
            if (_rootFrame is null)
            {
                return;
            }
            if (_currentPageType is null)
            {
                return;
            }
            DispatcherQueue.GetForCurrentThread().TryEnqueue(() =>
            {
                _rootFrame.Content = null;
                _currentPageType = null;
            });
        }
    }
}
