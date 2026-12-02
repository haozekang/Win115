using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.WinUI.Animations;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using RestSharp;
using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Tanovo.ExtensionMethods;
using Win115.Dtos;
using Win115.Helpers;
using Win115.Models;
using Win115.Properties;
using Win115.ViewModels;
using Windows.Media.Core;
using Windows.Media.Playback;
using WinRT.Interop;
using JsonSerializer = System.Text.Json.JsonSerializer;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace Win115.Views
{
    /// <summary>
    /// An empty window that can be used on its own or navigated to within a Frame.
    /// </summary>
    public sealed partial class ViewMediasWindow : Window
    {
        private ViewMediasViewModel _viewModel;
        private UserInfoModel? _user;
        private bool _isClosed;
        private CancellationTokenSource? _loadCts;
        private double _volume = 1.0;
        private bool _suppressVolumeChange;
        private bool _suppressProgressChange;
        private bool _isUserSeeking;
        private bool _progressTrackingEnabled;
        private int _playbackSessionId;
        private long _pendingSeekSeconds;
        private long _lastProgressUiTick;
        private TimeSpan _duration = TimeSpan.Zero;
        private MediaPlayer? _hookedPlayer;
        private readonly AppWindow _appWindow;
        private AppWindowPresenterKind _restorePresenterKind = AppWindowPresenterKind.Overlapped;
        private bool _restoreMaximized;
        private readonly DispatcherTimer _controlsIdleTimer = new() { Interval = TimeSpan.FromSeconds(5) };
        private bool _pointerOverControls;

        /// <summary>
        /// 是否正在从窗口模式切入全屏；用于忽略切换过程中杂散的 Presenter 变化事件
        /// </summary>
        private bool _enteringFullScreen;

        /// <summary>
        /// 当前窗口是否处于全屏演示模式
        /// </summary>
        private bool IsFullScreen => _appWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

        public ViewMediasWindow(ViewMediasViewModel viewModel)
        {
            _user = App.Resolve<UserInfoModel>();
            _viewModel = viewModel;
            ExtendsContentIntoTitleBar = true;
            InitializeComponent();

            this.SetTitleBar(titleBar);
            Closed += ViewMediasWindow_Closed;
            rootGrid.Loaded += RootGrid_Loaded;
            rootGrid.PointerMoved += RootGrid_PointerActivity;
            rootGrid.PointerPressed += RootGrid_PointerActivity;
            playbackControls.PointerEntered += PlaybackControls_PointerEntered;
            playbackControls.PointerExited += PlaybackControls_PointerExited;
            _controlsIdleTimer.Tick += ControlsIdleTimer_Tick;
            sliderProgress.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(sliderProgress_PointerPressed), true);
            sliderProgress.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(sliderProgress_PointerReleased), true);
            sliderProgress.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(sliderProgress_PointerCaptureLost), true);

            var hwnd = WindowNative.GetWindowHandle(this);
            var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
            _appWindow = AppWindow.GetFromWindowId(windowId);

            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(true, false);
            }
            _appWindow.SetIcon("Assets/favicon.ico");
            _appWindow.Changed += AppWindow_Changed;
        }

        private async void lv_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = new CancellationTokenSource();
            var token = _loadCts.Token;

            _viewModel.IsMediaLoading = true;
            var item = lv.SelectedItem as MyFileItemModel;
            _viewModel.SelectedMediaItem = item;

            if (item is null || item.PickCode.IsBlank() || item.VideoUrl.IsBlank())
            {
                App.DispatcherQueue?.TryEnqueue(async () =>
                {
                    await ShowMessageBar("数据异常！", "错误", InfoBarSeverity.Error);
                });
                _viewModel.IsMediaLoading = false;
                return;
            }

            string? videoUrl = null;
            long playTimeSeconds = 0;
            // 获取视频播放进度
            var reqHistory = new RestRequest(ApiResource.OpenVideoHistory);
            reqHistory.AddQueryParameter("pick_code", item.PickCode);
            var resHistory = await App.ProApiClient.GetAsync(reqHistory);
            if (IsPlaybackSessionInvalid(token))
            {
                return;
            }
            if (!resHistory.IsSuccessful || resHistory.Content.IsBlank())
            {
                return;
            }
            try
            {
                var dtoHistory = JsonSerializer.Deserialize<ProResponseDTO<OpenVideoHistoryDTO[]?>>(resHistory.Content);
                if (dtoHistory is null)
                {
                    App.DispatcherQueue?.TryEnqueue(async () =>
                    {
                        await ShowMessageBar("序列化失败！", "错误", InfoBarSeverity.Error);
                    });
                    return;
                }
                if (dtoHistory.State != true)
                {
                    App.DispatcherQueue?.TryEnqueue(async () =>
                    {
                        await ShowMessageBar(dtoHistory.Message ?? "未知错误", "错误", InfoBarSeverity.Error, autoClose: TimeSpan.FromSeconds(5));
                    });
                    return;
                }
                playTimeSeconds = dtoHistory.Data?.OrderByDescending(h => h.AddTime)?.Select(h => h.Time).FirstOrDefault()?.ToLong() ?? 0;
            }
            catch
            {
                try
                {
                    var dtoHistory = JsonSerializer.Deserialize<ProResponseDTO<OpenVideoHistoryDTO?>>(resHistory.Content);
                    if (dtoHistory is null)
                    {
                        App.DispatcherQueue?.TryEnqueue(async () =>
                        {
                            await ShowMessageBar("序列化失败！", "错误", InfoBarSeverity.Error);
                        });
                        return;
                    }
                    if (dtoHistory.State != true)
                    {
                        App.DispatcherQueue?.TryEnqueue(async () =>
                        {
                            await ShowMessageBar(dtoHistory.Message ?? "未知错误", "错误", InfoBarSeverity.Error, autoClose: TimeSpan.FromSeconds(5));
                        });
                        return;
                    }
                    playTimeSeconds = dtoHistory.Data?.Time.ToLong() ?? 0;
                }
                catch
                {
                    playTimeSeconds = 0;
                }
            }

            // 获取播放地址
            RestResponse? resPlay = null;
            bool code409ErrorShow = false;
            var reqPlay = new RestRequest(ApiResource.OpenVideoPlay);
            reqPlay.AddQueryParameter("pick_code", item.PickCode);
        lab: resPlay = await App.ProApiClient.GetAsync(reqPlay);
            if (IsPlaybackSessionInvalid(token))
            {
                return;
            }
            if (!resPlay.IsSuccessful || resPlay.Content.IsBlank())
            {
                return;
            }
            ProResponseDTO<OpenVideoPlayDTO>? dtoPlay = null;
            try
            {
                dtoPlay = JsonSerializer.Deserialize<ProResponseDTO<OpenVideoPlayDTO>>(resPlay.Content);
            }
            catch (Exception ex)
            {
                await LogHelper.Error(ex); 
                await LogHelper.Error(resPlay.Content);
            }
            if (dtoPlay is null)
            {
                App.DispatcherQueue?.TryEnqueue(async () =>
                {
                    await ShowMessageBar("序列化失败！", "错误", InfoBarSeverity.Error);
                });
                return;
            }
            if (dtoPlay.State != true)
            {
                if (!code409ErrorShow)
                {
                    App.DispatcherQueue?.TryEnqueue(async () =>
                    {
                        await ShowMessageBar("服务端正在转码，请稍等，视频会自动刷新！", "错误", InfoBarSeverity.Error, autoClose: TimeSpan.FromSeconds(5));
                    });
                }
                if (dtoPlay.Code == 409)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    if (IsPlaybackSessionInvalid(token))
                    {
                        return;
                    }
                    goto lab;
                }
                return;
            }
            if (dtoPlay.Data is null || dtoPlay.Data.VideoUrl is null || dtoPlay.Data.VideoUrl.Count == 0)
            {
                App.DispatcherQueue?.TryEnqueue(async () =>
                {
                    await ShowMessageBar("序列化数据中VideoUrl找不到", "错误", InfoBarSeverity.Error, autoClose: TimeSpan.FromSeconds(5));
                });
                _viewModel.IsMediaLoading = false;
                return;
            }
            int userDef = dtoPlay.Data.UserDef ?? 100;
            int userRotate = dtoPlay.Data.UserRotate ?? 0;
            int userTurn = dtoPlay.Data.UserTurn ?? 0;
            var video = dtoPlay.Data.VideoUrl.FirstOrDefault(v => v.DefinitionN == userDef) ?? dtoPlay.Data.VideoUrl.First();
            videoUrl = video.Url;
            if (videoUrl.IsBlank())
            {
                App.DispatcherQueue?.TryEnqueue(async () =>
                {
                    await ShowMessageBar("VideoUrl为空", "错误", InfoBarSeverity.Error, autoClose: TimeSpan.FromSeconds(5));
                });
                _viewModel.IsMediaLoading = false;
                return;
            }
            if (IsPlaybackSessionInvalid(token))
            {
                return;
            }
            ResetProgressUi();
            _pendingSeekSeconds = playTimeSeconds;
            if (double.TryParse(dtoPlay.Data.PlayLong, NumberStyles.Float, CultureInfo.InvariantCulture, out double playLongSeconds) && playLongSeconds > 0)
            {
                ApplyDuration(TimeSpan.FromSeconds(playLongSeconds));
                if (_pendingSeekSeconds > 0)
                {
                    UpdateProgressUi(TimeSpan.FromSeconds(_pendingSeekSeconds), _duration);
                }
            }
            EnsurePlaybackEvents();
            sc.Source = MediaSource.CreateFromUri(new Uri(videoUrl));
            ApplyVolume();
            _viewModel.IsMediaLoading = false;
            _viewModel.UpdateUI(true);
        }

        internal void SetSelectedItem(MyFileItemModel? selectedItem)
        {
            if (selectedItem is null)
            {
                _viewModel.IsMediaLoading = false;
                return;
            }
            int index = _viewModel.MediaFileItems.IndexOf(selectedItem);
            if (index < 0)
            {
                return;
            }
            lv.SelectedIndex = index;
            lv.ScrollIntoView(selectedItem);
        }

        private void RootGrid_Loaded(object sender, RoutedEventArgs e)
        {
            rootGrid.Focus(FocusState.Programmatic);
            // 首次打开不播放 Show 动画，避免 Offset/Translation 把控制栏钉到顶部
            if (rootGrid.Resources["ShowControlsTransitions"] is ImplicitAnimationSet showAnimations)
            {
                Implicit.SetShowAnimations(playbackControls, showAnimations);
            }
            ResetControlsIdleTimer();
        }

        private void btn_max_Click(object sender, RoutedEventArgs e)
        {
            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                if (presenter.State != OverlappedPresenterState.Maximized)
                {
                    presenter.Maximize();
                }
                else
                {
                    presenter.Restore();
                }
            }
        }

        private void btn_close_Click(object sender, RoutedEventArgs e)
        {
            this.Close();
        }

        private void ViewMediasWindow_Closed(object sender, WindowEventArgs args)
        {
            _isClosed = true;
            _appWindow.Changed -= AppWindow_Changed;
            rootGrid.Loaded -= RootGrid_Loaded;
            rootGrid.PointerMoved -= RootGrid_PointerActivity;
            rootGrid.PointerPressed -= RootGrid_PointerActivity;
            playbackControls.PointerEntered -= PlaybackControls_PointerEntered;
            playbackControls.PointerExited -= PlaybackControls_PointerExited;
            _controlsIdleTimer.Stop();
            _controlsIdleTimer.Tick -= ControlsIdleTimer_Tick;
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = null;
            StopAndReleasePlayback();
        }

        private bool IsPlaybackSessionInvalid(CancellationToken token)
        {
            return _isClosed || token.IsCancellationRequested;
        }

        private void StopAndReleasePlayback()
        {
            try
            {
                DetachPlaybackEvents();
                MediaPlayer? player = sc.MediaPlayer;
                if (player is not null)
                {
                    player.Pause();
                    player.Source = null;
                }
                sc.Source = null;
                sc.SetMediaPlayer(null);
                player?.Dispose();
            }
            catch
            {
            }
            ResetProgressUi();
            _viewModel.UpdateUI(false);
        }

        private void btn_list_Click(object sender, RoutedEventArgs e)
        {
            sv.IsPaneOpen = !sv.IsPaneOpen;
        }

        private void volumeFlyout_Opening(object sender, object e)
        {
            _suppressVolumeChange = true;
            try
            {
                double percent = Math.Clamp(_volume * 100, 0, 100);
                sliderVolume.Value = percent;
                UpdateVolumeUi(percent);
            }
            finally
            {
                _suppressVolumeChange = false;
            }
        }

        private void sliderVolume_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (_suppressVolumeChange)
            {
                return;
            }

            double percent = Math.Clamp(e.NewValue, 0, 100);
            _volume = percent / 100.0;
            UpdateVolumeUi(percent);
            ApplyVolume();
        }

        private void ApplyVolume()
        {
            MediaPlayer? player = sc.MediaPlayer;
            if (player is null)
            {
                return;
            }

            player.Volume = _volume;
            player.IsMuted = _volume <= 0;
        }

        private void UpdateVolumeUi(double percent)
        {
            int display = (int)Math.Round(percent);
            if (txtVolume is not null)
            {
                txtVolume.Text = $"{display}%";
            }
            if (iconVolume is not null)
            {
                iconVolume.Glyph = percent <= 0
                    ? "\uE74F"
                    : percent < 34
                        ? "\uE993"
                        : percent < 67
                            ? "\uE994"
                            : "\uE995";
            }
            if (btn_volume is not null)
            {
                ToolTipService.SetToolTip(btn_volume, $"音量 {display}%");
            }
        }

        private bool CanSeekRelative() => !_isClosed && sc.MediaPlayer is not null && _duration > TimeSpan.Zero;

        /// <summary>
        /// 后退 15 秒；左右方向键与按钮共用此命令
        /// </summary>
        [RelayCommand(CanExecute = nameof(CanSeekRelative))]
        private void Rewind15()
        {
            SeekRelative(TimeSpan.FromSeconds(-15));
            NotifyUserActivity();
        }

        /// <summary>
        /// 前进 15 秒；左右方向键与按钮共用此命令
        /// </summary>
        [RelayCommand(CanExecute = nameof(CanSeekRelative))]
        private void Forward15()
        {
            SeekRelative(TimeSpan.FromSeconds(15));
            NotifyUserActivity();
        }

        /// <summary>
        /// 相对当前进度跳转，并限制在 [0, 时长] 范围内
        /// </summary>
        private void SeekRelative(TimeSpan offset)
        {
            MediaPlayer? player = sc.MediaPlayer;
            if (player is null)
            {
                return;
            }

            TimeSpan duration = player.PlaybackSession.NaturalDuration;
            if (duration <= TimeSpan.Zero)
            {
                duration = _duration;
            }

            TimeSpan target = player.PlaybackSession.Position + offset;
            if (target < TimeSpan.Zero)
            {
                target = TimeSpan.Zero;
            }
            if (duration > TimeSpan.Zero && target > duration)
            {
                target = duration;
            }

            _pendingSeekSeconds = 0;
            player.PlaybackSession.Position = target;
            UpdateProgressUi(target, duration);
        }

        private void NotifySeekCommandStateChanged()
        {
            Rewind15Command.NotifyCanExecuteChanged();
            Forward15Command.NotifyCanExecuteChanged();
        }

        private bool CanEnterFullScreen() => !_isClosed && !IsFullScreen;

        private bool CanExitFullScreen() => !_isClosed && IsFullScreen;

        /// <summary>
        /// 进入全屏；Enter 键使用此命令
        /// </summary>
        [RelayCommand(CanExecute = nameof(CanEnterFullScreen))]
        private void EnterFullScreen()
        {
            if (IsFullScreen)
            {
                return;
            }

            _restorePresenterKind = _appWindow.Presenter.Kind;
            _restoreMaximized = _appWindow.Presenter is OverlappedPresenter overlapped
                && overlapped.State == OverlappedPresenterState.Maximized;

            // 必须在切换 Presenter 之前收起自定义标题栏并关闭“内容延伸到标题栏”。
            // 全屏后已经没有标题栏可延伸，继续延伸会让 WinUI 在屏幕顶端保留 1px 白边。
            _enteringFullScreen = true;
            ApplyFullScreenChrome(true);

            _appWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        }

        /// <summary>
        /// 退出全屏并恢复进入前的窗口尺寸；Esc 使用此命令
        /// </summary>
        [RelayCommand(CanExecute = nameof(CanExitFullScreen))]
        private void ExitFullScreen()
        {
            if (!IsFullScreen)
            {
                return;
            }

            _enteringFullScreen = false;
            _appWindow.SetPresenter(_restorePresenterKind);

            // 立即恢复窗口模式的外观，避免 Changed 事件到达前闪出系统标题栏
            ApplyFullScreenChrome(false);

            if (_restoreMaximized && _appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.Maximize();
            }
        }

        /// <summary>
        /// 切换全屏；全屏按钮与双击播放区域使用此命令
        /// </summary>
        [RelayCommand]
        private void ToggleFullScreen()
        {
            if (IsFullScreen)
            {
                ExitFullScreen();
            }
            else
            {
                EnterFullScreen();
            }
        }

        private void VideoArea_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            if (ToggleFullScreenCommand.CanExecute(null))
            {
                ToggleFullScreenCommand.Execute(null);
            }
            e.Handled = true;
        }

        private void RewindAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            if (Rewind15Command.CanExecute(null))
            {
                Rewind15Command.Execute(null);
                args.Handled = true;
            }
        }

        private void ForwardAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            if (Forward15Command.CanExecute(null))
            {
                Forward15Command.Execute(null);
                args.Handled = true;
            }
        }

        private void EnterFullScreenAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            if (EnterFullScreenCommand.CanExecute(null))
            {
                EnterFullScreenCommand.Execute(null);
                args.Handled = true;
            }
        }

        private void ExitFullScreenAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            if (ExitFullScreenCommand.CanExecute(null))
            {
                ExitFullScreenCommand.Execute(null);
                args.Handled = true;
            }
        }

        private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (!args.DidPresenterChange)
            {
                return;
            }

            // 进入全屏时先关闭“内容延伸到标题栏”，这一操作可能触发一次 Presenter
            // 仍是 Overlapped 的杂散事件；此时若按窗口模式恢复，白边会重新出现。
            if (!IsFullScreen && _enteringFullScreen)
            {
                return;
            }

            UpdateFullScreenUi();
            EnterFullScreenCommand.NotifyCanExecuteChanged();
            ExitFullScreenCommand.NotifyCanExecuteChanged();
        }

        /// <summary>
        /// 按全屏状态更新标题栏、控制栏自动隐藏和按钮提示
        /// </summary>
        private void UpdateFullScreenUi()
        {
            bool isFullScreen = IsFullScreen;
            if (isFullScreen)
            {
                _enteringFullScreen = false;
            }

            ApplyFullScreenChrome(isFullScreen);

            btn_fullscreen.Icon = new SymbolIcon(isFullScreen ? Symbol.BackToWindow : Symbol.FullScreen);
            ToolTipService.SetToolTip(btn_fullscreen, isFullScreen ? "退出全屏" : "全屏");

            ShowPlaybackControls();
            ResetControlsIdleTimer();
        }

        /// <summary>
        /// 切换全屏/窗口模式下的标题栏外观。
        /// 全屏下不把内容延伸进标题栏：此时已没有标题栏，继续延伸会让 WinUI
        /// 在屏幕顶端留下 1px 白边（浅色主题下尤其明显）。
        /// </summary>
        private void ApplyFullScreenChrome(bool isFullScreen)
        {
            titleBar.Visibility = isFullScreen ? Visibility.Collapsed : Visibility.Visible;
            titleBarRow.Height = isFullScreen ? new GridLength(0) : GridLength.Auto;

            if (isFullScreen)
            {
                // 注意：进入全屏时必须先关闭延伸再切换 Presenter，
                // 切换之后才关闭的话白边依然存在。
                ExtendsContentIntoTitleBar = false;
                if (AppWindowTitleBar.IsCustomizationSupported())
                {
                    _appWindow.TitleBar.ExtendsContentIntoTitleBar = false;
                }
                return;
            }

            // 恢复窗口模式：重新把内容延伸进标题栏，并恢复自定义标题栏的拖动区域
            ExtendsContentIntoTitleBar = true;
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                _appWindow.TitleBar.ExtendsContentIntoTitleBar = true;
                _appWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
            }
            SetTitleBar(titleBar);
        }

        private void RootGrid_PointerActivity(object sender, PointerRoutedEventArgs e)
        {
            NotifyUserActivity();
        }

        private void PlaybackControls_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _pointerOverControls = true;
            NotifyUserActivity();
        }

        private void PlaybackControls_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            _pointerOverControls = false;
            ResetControlsIdleTimer();
        }

        /// <summary>
        /// 用户有操作时重新显示控制栏，并重置 5 秒隐藏计时
        /// </summary>
        private void NotifyUserActivity()
        {
            ShowPlaybackControls();
            ResetControlsIdleTimer();
        }

        private void ResetControlsIdleTimer()
        {
            _controlsIdleTimer.Stop();
            if (_isClosed)
            {
                return;
            }
            _controlsIdleTimer.Start();
        }

        private void ControlsIdleTimer_Tick(object? sender, object e)
        {
            _controlsIdleTimer.Stop();
            if (_pointerOverControls || _isUserSeeking || volumeFlyout.IsOpen)
            {
                _controlsIdleTimer.Start();
                return;
            }
            HidePlaybackControls();
        }

        private void ShowPlaybackControls()
        {
            if (playbackControls.Visibility != Visibility.Visible)
            {
                playbackControls.Visibility = Visibility.Visible;
            }
        }

        private void HidePlaybackControls()
        {
            if (playbackControls.Visibility != Visibility.Collapsed)
            {
                playbackControls.Visibility = Visibility.Collapsed;
            }
        }

        private void btn_play_Click(object sender, RoutedEventArgs e)
        {
            ApplyVolume();
            sc.MediaPlayer.Play();
            _viewModel.UpdateUI(true);
        }

        private void btn_pause_Click(object sender, RoutedEventArgs e)
        {
            sc.MediaPlayer.Pause();
            RefreshProgressFromPlayer();
            _viewModel.UpdateUI(false);
        }

        private void EnsurePlaybackEvents()
        {
            MediaPlayer? player = sc.MediaPlayer;
            if (player is null)
            {
                player = new MediaPlayer
                {
                    AutoPlay = true,
                    Volume = _volume,
                    IsMuted = _volume <= 0
                };
                sc.SetMediaPlayer(player);
            }

            if (ReferenceEquals(_hookedPlayer, player))
            {
                return;
            }

            DetachPlaybackEvents();
            _hookedPlayer = player;
            player.MediaOpened += MediaPlayer_MediaOpened;
            player.MediaFailed += MediaPlayer_MediaFailed;
            player.MediaEnded += MediaPlayer_MediaEnded;
            player.PlaybackSession.PositionChanged += PlaybackSession_PositionChanged;
            player.PlaybackSession.NaturalDurationChanged += PlaybackSession_NaturalDurationChanged;
            player.PlaybackSession.PlaybackStateChanged += PlaybackSession_PlaybackStateChanged;
            NotifySeekCommandStateChanged();
        }

        private void DetachPlaybackEvents()
        {
            if (_hookedPlayer is null)
            {
                return;
            }

            try
            {
                _hookedPlayer.MediaOpened -= MediaPlayer_MediaOpened;
                _hookedPlayer.MediaFailed -= MediaPlayer_MediaFailed;
                _hookedPlayer.MediaEnded -= MediaPlayer_MediaEnded;
                _hookedPlayer.PlaybackSession.PositionChanged -= PlaybackSession_PositionChanged;
                _hookedPlayer.PlaybackSession.NaturalDurationChanged -= PlaybackSession_NaturalDurationChanged;
                _hookedPlayer.PlaybackSession.PlaybackStateChanged -= PlaybackSession_PlaybackStateChanged;
            }
            catch
            {
            }

            _hookedPlayer = null;
        }

        private void MediaPlayer_MediaOpened(MediaPlayer sender, object args)
        {
            int sessionId = _playbackSessionId;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed || sessionId != _playbackSessionId)
                {
                    return;
                }

                ApplyVolume();
                ApplyDuration(sender.PlaybackSession.NaturalDuration);
                TryApplyPendingSeek(sender);
                _progressTrackingEnabled = true;
                RefreshProgressFromPlayer();
            });
        }

        private void MediaPlayer_MediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
        {
            int sessionId = _playbackSessionId;
            DispatcherQueue.TryEnqueue(async () =>
            {
                if (_isClosed || sessionId != _playbackSessionId)
                {
                    return;
                }

                _viewModel.IsMediaLoading = false;
                _viewModel.UpdateUI(false);
                sliderProgress.IsEnabled = false;
                await ShowMessageBar(string.IsNullOrWhiteSpace(args.ErrorMessage) ? "视频播放失败" : args.ErrorMessage, "错误", InfoBarSeverity.Error, autoClose: TimeSpan.FromSeconds(5));
            });
        }

        private void MediaPlayer_MediaEnded(MediaPlayer sender, object args)
        {
            int sessionId = _playbackSessionId;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed || sessionId != _playbackSessionId)
                {
                    return;
                }

                _viewModel.UpdateUI(false);
                if (sliderProgress.Maximum > 0)
                {
                    UpdateProgressUi(TimeSpan.FromSeconds(sliderProgress.Maximum), _duration);
                }
            });
        }

        private void PlaybackSession_NaturalDurationChanged(MediaPlaybackSession sender, object args)
        {
            int sessionId = _playbackSessionId;
            TimeSpan duration = sender.NaturalDuration;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed || sessionId != _playbackSessionId)
                {
                    return;
                }

                ApplyDuration(duration);
                if (_hookedPlayer is not null)
                {
                    TryApplyPendingSeek(_hookedPlayer);
                }
            });
        }

        private void PlaybackSession_PlaybackStateChanged(MediaPlaybackSession sender, object args)
        {
            int sessionId = _playbackSessionId;
            MediaPlaybackState state = sender.PlaybackState;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed || sessionId != _playbackSessionId)
                {
                    return;
                }

                bool playing = state is MediaPlaybackState.Playing or MediaPlaybackState.Buffering or MediaPlaybackState.Opening;
                _viewModel.UpdateUI(playing);
            });
        }

        private void PlaybackSession_PositionChanged(MediaPlaybackSession sender, object args)
        {
            if (_isClosed || _isUserSeeking || !_progressTrackingEnabled)
            {
                return;
            }

            long now = Environment.TickCount64;
            if (now - _lastProgressUiTick < 250)
            {
                return;
            }
            _lastProgressUiTick = now;

            int sessionId = _playbackSessionId;
            TimeSpan position = sender.Position;
            TimeSpan duration = sender.NaturalDuration;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed || _isUserSeeking || !_progressTrackingEnabled || sessionId != _playbackSessionId)
                {
                    return;
                }

                UpdateProgressUi(position, duration);
            });
        }

        private void TryApplyPendingSeek(MediaPlayer player)
        {
            if (_pendingSeekSeconds <= 0)
            {
                return;
            }

            TimeSpan duration = player.PlaybackSession.NaturalDuration;
            TimeSpan target = TimeSpan.FromSeconds(_pendingSeekSeconds);
            if (duration > TimeSpan.Zero)
            {
                if (target >= duration)
                {
                    target = duration - TimeSpan.FromSeconds(1);
                }
                if (target < TimeSpan.Zero)
                {
                    target = TimeSpan.Zero;
                }
                _pendingSeekSeconds = 0;
            }

            player.PlaybackSession.Position = target;
        }

        private void ResetProgressUi()
        {
            _playbackSessionId++;
            _pendingSeekSeconds = 0;
            _duration = TimeSpan.Zero;
            _isUserSeeking = false;
            _progressTrackingEnabled = false;
            _suppressProgressChange = true;
            try
            {
                sliderProgress.Value = 0;
                sliderProgress.Maximum = 1;
                sliderProgress.IsEnabled = false;
                txtPosition.Text = "00:00";
                txtDuration.Text = "00:00";
            }
            finally
            {
                _suppressProgressChange = false;
            }
            NotifySeekCommandStateChanged();
        }

        private void ApplyDuration(TimeSpan duration)
        {
            if (duration <= TimeSpan.Zero)
            {
                return;
            }

            if (sliderProgress.IsEnabled && Math.Abs(_duration.TotalSeconds - duration.TotalSeconds) < 0.5)
            {
                return;
            }

            _duration = duration;
            double seconds = duration.TotalSeconds;
            _suppressProgressChange = true;
            try
            {
                double current = sliderProgress.Value;
                sliderProgress.Maximum = seconds;
                if (current > seconds)
                {
                    sliderProgress.Value = seconds;
                }
                sliderProgress.IsEnabled = true;
                txtDuration.Text = FormatPlaybackTime(duration, duration);
                txtPosition.Text = FormatPlaybackTime(TimeSpan.FromSeconds(sliderProgress.Value), duration);
            }
            finally
            {
                _suppressProgressChange = false;
            }
            NotifySeekCommandStateChanged();
        }

        private void RefreshProgressFromPlayer()
        {
            MediaPlayer? player = sc.MediaPlayer;
            if (player is null)
            {
                return;
            }

            UpdateProgressUi(player.PlaybackSession.Position, player.PlaybackSession.NaturalDuration);
        }

        private void UpdateProgressUi(TimeSpan position, TimeSpan duration)
        {
            if (duration > TimeSpan.Zero)
            {
                ApplyDuration(duration);
            }

            _suppressProgressChange = true;
            try
            {
                if (_duration > TimeSpan.Zero)
                {
                    sliderProgress.Value = Math.Clamp(position.TotalSeconds, 0, _duration.TotalSeconds);
                }
                txtPosition.Text = FormatPlaybackTime(position, _duration);
            }
            finally
            {
                _suppressProgressChange = false;
            }
        }

        private void SeekToSliderValue()
        {
            MediaPlayer? player = sc.MediaPlayer;
            if (player is null || sliderProgress.Maximum <= 0)
            {
                return;
            }

            _pendingSeekSeconds = 0;
            player.PlaybackSession.Position = TimeSpan.FromSeconds(sliderProgress.Value);
        }

        private void sliderProgress_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (_suppressProgressChange)
            {
                return;
            }

            txtPosition.Text = FormatPlaybackTime(TimeSpan.FromSeconds(e.NewValue), _duration);
            if (!_isUserSeeking)
            {
                SeekToSliderValue();
            }
        }

        private void sliderProgress_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            _isUserSeeking = true;
        }

        private void sliderProgress_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            FinishUserSeek();
        }

        private void sliderProgress_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            FinishUserSeek();
        }

        private void FinishUserSeek()
        {
            if (!_isUserSeeking)
            {
                return;
            }

            _isUserSeeking = false;
            SeekToSliderValue();
        }

        private static string FormatPlaybackTime(TimeSpan time, TimeSpan duration)
        {
            if (time < TimeSpan.Zero)
            {
                time = TimeSpan.Zero;
            }

            bool showHours = duration.TotalHours >= 1 || time.TotalHours >= 1;
            int hours = (int)time.TotalHours;
            return showHours
                ? $"{hours}:{time.Minutes:D2}:{time.Seconds:D2}"
                : $"{time.Minutes:D2}:{time.Seconds:D2}";
        }

        public async Task ShowMessageBar(string msg, string title, InfoBarSeverity severity = InfoBarSeverity.Informational, bool showClose = true, TimeSpan? autoClose = null)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                msgBar.Message = msg;
                msgBar.Title = title;
                msgBar.Severity = severity;
                msgBar.IsClosable = showClose;
                msgBar.IsOpen = true;
                msgBar.Tag = null;
                if (autoClose is not null)
                {
                    msgBar.Tag = Guid.NewGuid();
                    DispatcherTimer timer = new DispatcherTimer();
                    timer.Interval = autoClose.Value;
                    timer.Tick += messageBar_Tick;
                    timer.Start();
                }
            });
        }

        private void messageBar_Tick(object? sender, object e)
        {
            if (sender is not DispatcherTimer timer || msgBar.Tag == null)
            {
                return;
            }
            msgBar.IsOpen = false;
            timer.Stop();
            GC.Collect();
        }
    }
}
