using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.WinUI.Animations;
using LiteDB;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using RestSharp;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tanovo.ExtensionMethods;
using Win115.Dtos;
using Win115.Entities;
using Win115.Helpers;
using Win115.Models;
using Win115.Properties;
using Win115.Services;
using Win115.ViewModels;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Foundation;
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
        private readonly SystemInfoModel _system;
        private bool _isClosed;
        private CancellationTokenSource? _loadCts;
        private double _volume = VideoSettings.DefaultVolumePercent / 100.0;
        private bool _suppressVolumeChange;
        private bool _volumeSettingDirty;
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
        /// 每 1 分钟上报一次当前视频的播放进度
        /// </summary>
        private readonly DispatcherTimer _progressReportTimer = new() { Interval = TimeSpan.FromMinutes(1) };

        /// <summary>
        /// 当前正在播放的视频提取码，用于上报播放进度
        /// </summary>
        private string? _currentPickCode;

        /// <summary>
        /// 上一次上报的播放位置，避免重复上报相同进度
        /// </summary>
        private long _lastReportedSeconds = -1;

        /// <summary>
        /// 当前视频是否已上报过“播放完毕”
        /// </summary>
        private bool _watchEndReported;

        /// <summary>
        /// 距离结尾不足该秒数的进度视为已播放完毕，再次打开时从头播放
        /// </summary>
        private const long ResumeFinishedThresholdSeconds = 5;

        /// <summary>
        /// 字幕抽屉中的可选项（包含“不使用字幕”）
        /// </summary>
        private readonly ObservableCollection<SubtitleOptionModel> _subtitleOptions = new()
        {
            SubtitleOptionModel.CreateNoneOption()
        };

        private static readonly HttpClient _subtitleHttpClient = CreateSubtitleHttpClient();

        private CancellationTokenSource? _subtitleCts;
        private SubtitleDocument? _subtitleDocument;
        private string? _currentSubtitleText;
        private int _subtitleSessionId;
        private bool _suppressSubtitleSelection;
        private bool _isAutoSelectingSubtitle;
        private bool _userSelectedSubtitle;
        private bool _isSubtitleListLoading;
        private bool _isSubtitleFileLoading;
        private bool _isSubtitleListPopulated;
        private bool _isSubtitleDrawerOpen;
        private bool _subtitleAtTop;
        private bool _hasVideoContentRect;
        private double _videoContentLeft;
        private double _videoContentTop;
        private double _videoContentWidth;
        private double _videoContentHeight;
        private DateTime _suppressControlsShowUntil;
        private Point _lastPointerPosition;
        private bool _hasLastPointerPosition;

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
            _system = App.Resolve<SystemInfoModel>();
            _viewModel = viewModel;
            ExtendsContentIntoTitleBar = true;

            // 初始化阶段滑块默认值可能触发 ValueChanged，先屏蔽，避免覆盖已保存的音量
            _suppressVolumeChange = true;
            try
            {
                InitializeComponent();
            }
            finally
            {
                _suppressVolumeChange = false;
            }

            lvSubtitles.ItemsSource = _subtitleOptions;

            // 音量是应用级设置，打开任何视频都沿用上次调整的值
            _volume = Math.Clamp(
                _system.VideoVolume,
                VideoSettings.MinVolumePercent,
                VideoSettings.MaxVolumePercent) / 100.0;
            UpdateVolumeUi(_volume * 100);

            this.SetTitleBar(titleBar);
            Closed += ViewMediasWindow_Closed;
            rootGrid.Loaded += RootGrid_Loaded;
            rootGrid.SizeChanged += RootGrid_SizeChanged;
            sc.SizeChanged += Sc_SizeChanged;
            rootGrid.PointerMoved += RootGrid_PointerActivity;
            rootGrid.PointerPressed += RootGrid_PointerPressed;
            playbackControls.PointerEntered += PlaybackControls_PointerEntered;
            playbackControls.PointerExited += PlaybackControls_PointerExited;
            _controlsIdleTimer.Tick += ControlsIdleTimer_Tick;
            _progressReportTimer.Tick += ProgressReportTimer_Tick;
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
            // 切换视频前先记录上一个视频的播放进度
            ReportPlaybackProgress();
            StopProgressReportTimer();

            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = new CancellationTokenSource();
            var token = _loadCts.Token;

            ResetSubtitleState();
            int subtitleVersion = _subtitleSessionId;

            _viewModel.IsMediaLoading = true;
            var item = lv.SelectedItem as MyFileItemModel;
            _viewModel.SelectedMediaItem = item;

            _currentPickCode = null;
            _lastReportedSeconds = -1;
            _watchEndReported = false;

            if (item is null || item.PickCode.IsBlank() || item.VideoUrl.IsBlank())
            {
                App.DispatcherQueue?.TryEnqueue(async () =>
                {
                    await ShowMessageBar("数据异常！", "错误", InfoBarSeverity.Error);
                });
                _viewModel.IsMediaLoading = false;
                return;
            }

            _currentPickCode = item.PickCode;

            // 字幕与播放地址并行加载，视频起播后字幕会立即生效
            _ = LoadSubtitleTracksAsync(item.PickCode!, subtitleVersion, token);

            string? videoUrl = null;

            // 播放进度与播放地址并行请求，避免读取进度拖慢起播
            Task<long> progressTask = VideoProgressHelper.GetProgressSecondsAsync(item.PickCode!);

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

            // 读取上次播放位置；读取失败时按 0 处理，不影响正常起播
            long playTimeSeconds = await progressTask;
            if (IsPlaybackSessionInvalid(token))
            {
                return;
            }

            ResetProgressUi();

            long playLongSeconds = 0;
            if (double.TryParse(dtoPlay.Data.PlayLong, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedPlayLong) && parsedPlayLong > 0)
            {
                playLongSeconds = (long)parsedPlayLong;
                ApplyDuration(TimeSpan.FromSeconds(parsedPlayLong));
            }

            // 已播放到结尾的视频不再续播，否则打开后会立即结束
            if (playTimeSeconds > 0 && playLongSeconds > 0 && playTimeSeconds >= playLongSeconds - ResumeFinishedThresholdSeconds)
            {
                playTimeSeconds = 0;
            }

            _pendingSeekSeconds = playTimeSeconds;
            if (_pendingSeekSeconds > 0)
            {
                UpdateProgressUi(TimeSpan.FromSeconds(_pendingSeekSeconds), _duration);
                await ShowMessageBar(
                    $"已从上次播放位置 {FormatPlaybackTime(TimeSpan.FromSeconds(_pendingSeekSeconds), _duration)} 继续播放",
                    "播放进度",
                    InfoBarSeverity.Informational,
                    showClose: false,
                    autoClose: TimeSpan.FromSeconds(4));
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
            UpdateVideoContentRect();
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
            // 关闭窗口时记录一次播放进度；必须在释放播放器之前读取当前位置
            ReportPlaybackProgress();
            StopProgressReportTimer();
            SaveVolumeSetting();

            _isClosed = true;
            _appWindow.Changed -= AppWindow_Changed;
            rootGrid.Loaded -= RootGrid_Loaded;
            rootGrid.SizeChanged -= RootGrid_SizeChanged;
            sc.SizeChanged -= Sc_SizeChanged;
            rootGrid.PointerMoved -= RootGrid_PointerActivity;
            rootGrid.PointerPressed -= RootGrid_PointerPressed;
            playbackControls.PointerEntered -= PlaybackControls_PointerEntered;
            playbackControls.PointerExited -= PlaybackControls_PointerExited;
            _controlsIdleTimer.Stop();
            _controlsIdleTimer.Tick -= ControlsIdleTimer_Tick;
            _progressReportTimer.Tick -= ProgressReportTimer_Tick;
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = null;
            _subtitleCts?.Cancel();
            _subtitleCts?.Dispose();
            _subtitleCts = null;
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
            _subtitleDocument = null;
            HideSubtitleText();
            ResetProgressUi();
            _currentPickCode = null;
            _lastReportedSeconds = -1;
            _watchEndReported = false;
            _viewModel.UpdateUI(false);
        }

        private void btn_list_Click(object sender, RoutedEventArgs e)
        {
            sv.IsPaneOpen = !sv.IsPaneOpen;
            if (sv.IsPaneOpen)
            {
                SetSubtitleDrawerOpen(false);
            }
        }

        private void btn_subtitle_Click(object sender, RoutedEventArgs e)
        {
            SetSubtitleDrawerOpen(!_isSubtitleDrawerOpen);
        }

        private void btn_close_subtitles_Click(object sender, RoutedEventArgs e)
        {
            SetSubtitleDrawerOpen(false);
        }

        /// <summary>
        /// 显示/隐藏右侧字幕抽屉；打开时收起播放列表抽屉
        /// </summary>
        private void SetSubtitleDrawerOpen(bool open)
        {
            if (_isSubtitleDrawerOpen == open)
            {
                return;
            }

            _isSubtitleDrawerOpen = open;
            if (open)
            {
                if (sv.IsPaneOpen)
                {
                    sv.IsPaneOpen = false;
                }

                subtitleDrawer.Visibility = Visibility.Visible;
                ShowPlaybackControls();
                ResetControlsIdleTimer();
            }
            else
            {
                subtitleDrawer.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>
        /// 获取当前视频的字幕列表，自动载入接口返回的默认字幕
        /// </summary>
        private async Task LoadSubtitleTracksAsync(string pickCode, int version, CancellationToken token)
        {
            RunOnUiThread(() =>
            {
                if (version != _subtitleSessionId)
                {
                    return;
                }

                _isSubtitleListLoading = true;
                UpdateSubtitleBusyUi();
            });

            try
            {
                var req = new RestRequest(ApiResource.OpenVideoSubtitle);
                req.AddQueryParameter("pick_code", pickCode);
                var res = await App.ProApiClient.GetAsync(req);
                if (version != _subtitleSessionId || IsPlaybackSessionInvalid(token))
                {
                    return;
                }

                if (!res.IsSuccessful || string.IsNullOrWhiteSpace(res.Content))
                {
                    await LogHelper.Error($"获取视频字幕列表失败：{res.StatusCode} {res.ErrorMessage}");
                    return;
                }

                using JsonDocument document = JsonDocument.Parse(res.Content);
                JsonElement root = document.RootElement;
                bool state = root.TryGetProperty("state", out JsonElement stateElement)
                    && stateElement.ValueKind == JsonValueKind.True;
                if (!state)
                {
                    string code = root.TryGetProperty("code", out JsonElement codeElement) ? codeElement.ToString() : string.Empty;
                    string message = root.TryGetProperty("message", out JsonElement messageElement) ? messageElement.ToString() : string.Empty;
                    await LogHelper.Error($"获取视频字幕列表失败：{code} {message}");
                    return;
                }

                OpenVideoSubtitleDTO? data = null;
                if (root.TryGetProperty("data", out JsonElement dataElement) && dataElement.ValueKind == JsonValueKind.Object)
                {
                    data = dataElement.Deserialize<OpenVideoSubtitleDTO>();
                }

                RunOnUiThread(() => PopulateSubtitleOptions(data, version));
            }
            catch (Exception ex)
            {
                await LogHelper.Error(ex);
            }
            finally
            {
                RunOnUiThread(() =>
                {
                    if (version == _subtitleSessionId)
                    {
                        _isSubtitleListLoading = false;
                        if (!_isSubtitleListPopulated)
                        {
                            txtSubtitleHint.Text = "字幕列表获取失败，请稍后重试";
                            txtSubtitleHint.Visibility = Visibility.Visible;
                        }
                        UpdateSubtitleBusyUi();
                    }
                });
            }
        }

        /// <summary>
        /// 填充字幕抽屉；接口有默认字幕时自动选中并立即加载
        /// </summary>
        private void PopulateSubtitleOptions(OpenVideoSubtitleDTO? data, int version)
        {
            if (version != _subtitleSessionId || _isClosed)
            {
                return;
            }

            SubtitleOptionModel? autoOption = null;
            _isSubtitleListPopulated = true;
            _suppressSubtitleSelection = true;
            try
            {
                _subtitleOptions.Clear();
                _subtitleOptions.Add(SubtitleOptionModel.CreateNoneOption());

                HashSet<string> seen = new(StringComparer.Ordinal);
                foreach (OpenVideoSubtitleItemDTO track in data?.List ?? Enumerable.Empty<OpenVideoSubtitleItemDTO>())
                {
                    // 过滤没有地址、也没有任何名称/类型信息的占位项
                    if (track is null
                        || string.IsNullOrWhiteSpace(track.Url)
                        || (string.IsNullOrWhiteSpace(track.Title)
                            && string.IsNullOrWhiteSpace(track.FileName)
                            && string.IsNullOrWhiteSpace(track.Type)))
                    {
                        continue;
                    }

                    string key = !string.IsNullOrWhiteSpace(track.Sid) ? track.Sid! : track.Url!;
                    if (!seen.Add(key))
                    {
                        continue;
                    }

                    _subtitleOptions.Add(SubtitleOptionModel.FromItem(track));
                }

                OpenVideoSubtitleItemDTO? autoload = data?.Autoload;
                if (autoload is not null && !string.IsNullOrWhiteSpace(autoload.Url))
                {
                    autoOption = _subtitleOptions.Skip(1).FirstOrDefault(o => IsSameSubtitle(o.Item, autoload));
                    if (autoOption is null)
                    {
                        autoOption = SubtitleOptionModel.FromItem(autoload);
                        _subtitleOptions.Insert(1, autoOption);
                    }
                }

                // 接口未给出默认字幕时，优先自动载入视频自带的内嵌/内置字幕
                autoOption ??= _subtitleOptions.Skip(1).FirstOrDefault(o =>
                    o.Item?.UserSub == 1
                    || o.Item?.IsCaptionMap == 1
                    || !string.IsNullOrWhiteSpace(o.Item?.Key));

                txtSubtitleHint.Text = "未检测到可用字幕，视频可能未附带字幕";
                txtSubtitleHint.Visibility = _subtitleOptions.Count <= 1 ? Visibility.Visible : Visibility.Collapsed;
                lvSubtitles.SelectedIndex = 0;
            }
            finally
            {
                _suppressSubtitleSelection = false;
            }

            if (autoOption is not null && !_userSelectedSubtitle)
            {
                _isAutoSelectingSubtitle = true;
                try
                {
                    lvSubtitles.SelectedItem = autoOption;
                }
                finally
                {
                    _isAutoSelectingSubtitle = false;
                }
            }
            else
            {
                MarkActiveSubtitle(_subtitleOptions.FirstOrDefault());
            }
        }

        private static bool IsSameSubtitle(OpenVideoSubtitleItemDTO? left, OpenVideoSubtitleItemDTO right)
        {
            if (left is null)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(left.Sid) && !string.IsNullOrWhiteSpace(right.Sid))
            {
                return string.Equals(left.Sid, right.Sid, StringComparison.Ordinal);
            }

            if (!string.IsNullOrWhiteSpace(left.Url) && !string.IsNullOrWhiteSpace(right.Url))
            {
                return string.Equals(left.Url, right.Url, StringComparison.Ordinal);
            }

            return false;
        }

        private async void lvSubtitles_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressSubtitleSelection)
            {
                return;
            }

            if (lvSubtitles.SelectedItem is not SubtitleOptionModel option)
            {
                return;
            }

            if (!_isAutoSelectingSubtitle)
            {
                _userSelectedSubtitle = true;
            }

            if (option.IsNone || option.Item is null || string.IsNullOrWhiteSpace(option.Item.Url))
            {
                DisableSubtitle(option);
                return;
            }

            await ApplySubtitleOptionAsync(option, _subtitleSessionId);
        }

        /// <summary>
        /// 下载并解析选中的字幕文件，完成后立即在当前播放位置显示
        /// </summary>
        private async Task ApplySubtitleOptionAsync(SubtitleOptionModel option, int version)
        {
            OpenVideoSubtitleItemDTO? item = option.Item;
            if (item is null || string.IsNullOrWhiteSpace(item.Url))
            {
                return;
            }

            _subtitleCts?.Cancel();
            _subtitleCts?.Dispose();
            _subtitleCts = new CancellationTokenSource();
            CancellationTokenSource cts = _subtitleCts;
            CancellationToken token = cts.Token;

            _isSubtitleFileLoading = true;
            _subtitleDocument = null;
            HideSubtitleText();
            UpdateSubtitleBusyUi();

            try
            {
                byte[] bytes = await _subtitleHttpClient.GetByteArrayAsync(item.Url!, token);
                if (version != _subtitleSessionId || token.IsCancellationRequested)
                {
                    return;
                }

                SubtitleDocument document = await Task.Run(
                    () => SubtitleParser.Parse(bytes, item.Type, item.Url),
                    token);

                if (version != _subtitleSessionId || token.IsCancellationRequested)
                {
                    return;
                }

                RunOnUiThread(() =>
                {
                    if (version != _subtitleSessionId || token.IsCancellationRequested)
                    {
                        return;
                    }

                    _subtitleDocument = document;
                    _currentSubtitleText = null;
                    MarkActiveSubtitle(option);
                    ToolTipService.SetToolTip(btn_subtitle, $"字幕：{option.Title}");

                    if (sc.MediaPlayer is not null)
                    {
                        UpdateSubtitleForPosition(sc.MediaPlayer.PlaybackSession.Position);
                    }
                });

                if (document.Cues.Count == 0)
                {
                    await ShowMessageBar("字幕文件为空或格式无法识别", "字幕", InfoBarSeverity.Warning, autoClose: TimeSpan.FromSeconds(5));
                    RunOnUiThread(() =>
                    {
                        if (version == _subtitleSessionId)
                        {
                            SelectNoneSubtitle();
                        }
                    });
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                await LogHelper.Error(ex);
                if (version == _subtitleSessionId)
                {
                    await ShowMessageBar("字幕加载失败，请稍后重试", "字幕", InfoBarSeverity.Error, autoClose: TimeSpan.FromSeconds(5));
                    RunOnUiThread(() =>
                    {
                        if (version == _subtitleSessionId)
                        {
                            SelectNoneSubtitle();
                        }
                    });
                }
            }
            finally
            {
                RunOnUiThread(() =>
                {
                    if (version == _subtitleSessionId && ReferenceEquals(_subtitleCts, cts))
                    {
                        _isSubtitleFileLoading = false;
                        UpdateSubtitleBusyUi();
                    }
                });
            }
        }

        private void SelectNoneSubtitle()
        {
            if (_subtitleOptions.Count == 0)
            {
                return;
            }

            _suppressSubtitleSelection = true;
            try
            {
                lvSubtitles.SelectedIndex = 0;
            }
            finally
            {
                _suppressSubtitleSelection = false;
            }

            DisableSubtitle(_subtitleOptions[0]);
        }

        /// <summary>
        /// 关闭字幕显示，并清空当前正在渲染的字幕
        /// </summary>
        private void DisableSubtitle(SubtitleOptionModel option)
        {
            _subtitleCts?.Cancel();
            _subtitleCts?.Dispose();
            _subtitleCts = null;
            _subtitleDocument = null;
            _isSubtitleFileLoading = false;
            UpdateSubtitleBusyUi();
            HideSubtitleText();
            MarkActiveSubtitle(option);
            ToolTipService.SetToolTip(btn_subtitle, "字幕");
        }

        private void MarkActiveSubtitle(SubtitleOptionModel? active)
        {
            foreach (SubtitleOptionModel option in _subtitleOptions)
            {
                option.IsActive = ReferenceEquals(option, active);
            }
        }

        /// <summary>
        /// 切换视频时重置字幕状态，并取消上一个视频的字幕请求
        /// </summary>
        private void ResetSubtitleState()
        {
            _subtitleSessionId++;
            _subtitleCts?.Cancel();
            _subtitleCts?.Dispose();
            _subtitleCts = null;
            _subtitleDocument = null;
            _currentSubtitleText = null;
            _userSelectedSubtitle = false;
            _isAutoSelectingSubtitle = false;
            _isSubtitleListLoading = false;
            _isSubtitleFileLoading = false;
            _isSubtitleListPopulated = false;
            HideSubtitleText();

            _suppressSubtitleSelection = true;
            try
            {
                _subtitleOptions.Clear();
                _subtitleOptions.Add(SubtitleOptionModel.CreateNoneOption());
                lvSubtitles.SelectedIndex = 0;
            }
            finally
            {
                _suppressSubtitleSelection = false;
            }

            txtSubtitleHint.Visibility = Visibility.Collapsed;
            MarkActiveSubtitle(_subtitleOptions.Count > 0 ? _subtitleOptions[0] : null);
            UpdateSubtitleBusyUi();
            ToolTipService.SetToolTip(btn_subtitle, "字幕");
        }

        private void UpdateSubtitleBusyUi()
        {
            bool busy = _isSubtitleListLoading || _isSubtitleFileLoading;
            subtitleRing.IsActive = busy;
            subtitleRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// 根据当前播放位置更新字幕覆盖层
        /// </summary>
        private void UpdateSubtitleForPosition(TimeSpan position)
        {
            if (_subtitleDocument is null || _subtitleDocument.Cues.Count == 0)
            {
                HideSubtitleText();
                return;
            }

            IReadOnlyList<SubtitleCue> active = _subtitleDocument.GetActiveCues(position);
            if (active.Count == 0)
            {
                HideSubtitleText();
                return;
            }

            string text = string.Join("\n", active.Select(cue => cue.Text));
            if (!string.Equals(_currentSubtitleText, text, StringComparison.Ordinal))
            {
                _currentSubtitleText = text;
                subtitleText.Text = text;
                subtitleShadowText.Text = text;
            }

            bool isTop = active.Any(cue => cue.IsTop);
            if (!_hasVideoContentRect)
            {
                UpdateVideoContentRect();
            }
            if (isTop != _subtitleAtTop)
            {
                ApplySubtitleOverlayLayout(isTop);
            }

            if (subtitleOverlay.Visibility != Visibility.Visible)
            {
                subtitleOverlay.Visibility = Visibility.Visible;
            }
        }

        private void HideSubtitleText()
        {
            _currentSubtitleText = null;
            if (subtitleOverlay.Visibility != Visibility.Collapsed)
            {
                subtitleOverlay.Visibility = Visibility.Collapsed;
            }
        }

        private void Sc_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateVideoContentRect();
        }

        /// <summary>
        /// 计算视频画面在 MediaPlayerElement 中的实际显示区域（扣除黑边），
        /// 字幕覆盖层只覆盖该区域。
        /// </summary>
        private void UpdateVideoContentRect()
        {
            double containerWidth = sc.ActualWidth;
            double containerHeight = sc.ActualHeight;
            if (containerWidth <= 0 || containerHeight <= 0)
            {
                _hasVideoContentRect = false;
                return;
            }

            double videoWidth = 0;
            double videoHeight = 0;
            MediaPlayer? player = sc.MediaPlayer;
            if (player is not null)
            {
                videoWidth = player.PlaybackSession.NaturalVideoWidth;
                videoHeight = player.PlaybackSession.NaturalVideoHeight;
            }

            if (videoWidth <= 0 || videoHeight <= 0)
            {
                // 视频尚未打开时先按整个播放区域布局，打开后会自动校正
                _videoContentLeft = 0;
                _videoContentTop = 0;
                _videoContentWidth = containerWidth;
                _videoContentHeight = containerHeight;
            }
            else
            {
                double scale = Math.Min(containerWidth / videoWidth, containerHeight / videoHeight);
                double contentWidth = videoWidth * scale;
                double contentHeight = videoHeight * scale;
                _videoContentLeft = (containerWidth - contentWidth) / 2;
                _videoContentTop = (containerHeight - contentHeight) / 2;
                _videoContentWidth = contentWidth;
                _videoContentHeight = contentHeight;
            }

            _hasVideoContentRect = true;
            ApplySubtitleOverlayLayout(_subtitleAtTop);
        }

        /// <summary>
        /// 将字幕覆盖层限制在视频可视画面内；字幕位置不再随控制栏显示/隐藏变化。
        /// </summary>
        private void ApplySubtitleOverlayLayout(bool isTop)
        {
            _subtitleAtTop = isTop;
            if (!_hasVideoContentRect)
            {
                return;
            }

            subtitleOverlay.HorizontalAlignment = HorizontalAlignment.Left;
            subtitleOverlay.VerticalAlignment = VerticalAlignment.Top;
            subtitleOverlay.Width = _videoContentWidth;
            subtitleOverlay.Height = _videoContentHeight;
            subtitleOverlay.Margin = new Thickness(_videoContentLeft, _videoContentTop, 0, 0);

            double fontSize = Math.Clamp(_videoContentHeight * 0.042, 18, 34);
            double lineHeight = Math.Round(fontSize * 1.35);
            double maxWidth = Math.Max(320, _videoContentWidth * 0.82);
            double offset = Math.Clamp(_videoContentHeight * 0.045, 16, 56);
            Thickness textMargin = isTop
                ? new Thickness(0, offset, 0, 0)
                : new Thickness(0, 0, 0, offset);
            VerticalAlignment verticalAlignment = isTop ? VerticalAlignment.Top : VerticalAlignment.Bottom;

            subtitleText.FontSize = fontSize;
            subtitleText.LineHeight = lineHeight;
            subtitleText.MaxWidth = maxWidth;
            subtitleText.VerticalAlignment = verticalAlignment;
            subtitleText.Margin = textMargin;

            subtitleShadowText.FontSize = fontSize;
            subtitleShadowText.LineHeight = lineHeight;
            subtitleShadowText.MaxWidth = maxWidth;
            subtitleShadowText.VerticalAlignment = verticalAlignment;
            subtitleShadowText.Margin = textMargin;
        }

        private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateVideoContentRect();
        }

        private void RunOnUiThread(Action action)
        {
            if (_isClosed)
            {
                return;
            }

            if (DispatcherQueue.HasThreadAccess)
            {
                action();
            }
            else
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_isClosed)
                    {
                        action();
                    }
                });
            }
        }

        private static HttpClient CreateSubtitleHttpClient()
        {
            HttpClient client = new()
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36 Edg/140.0.0.0");
            client.DefaultRequestHeaders.Referrer = new Uri("https://115.com/");
            return client;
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
            _volumeSettingDirty = true;
        }

        /// <summary>
        /// 音量浮层关闭时写入应用设置，避免拖动过程中频繁写数据库
        /// </summary>
        private void volumeFlyout_Closed(object sender, object e)
        {
            SaveVolumeSetting();
        }

        /// <summary>
        /// 把当前音量保存为应用级设置，下次打开任何视频都沿用
        /// </summary>
        private void SaveVolumeSetting()
        {
            if (!_volumeSettingDirty)
            {
                return;
            }

            _volumeSettingDirty = false;
            int percent = (int)Math.Round(Math.Clamp(_volume, 0, 1) * 100);
            _system.VideoVolume = percent;

            try
            {
                var db = App.Resolve<LiteDatabase>();
                var collection = db.GetCollection<SystemEntity>(CollectionResource.System);
                var setting = collection.Query().Where(item => item.Type == VideoSettings.VolumeKey).SingleOrDefault();
                if (setting is null)
                {
                    collection.Insert(new SystemEntity
                    {
                        Type = VideoSettings.VolumeKey,
                        Value = percent.ToString(),
                    });
                }
                else
                {
                    setting.Value = percent.ToString();
                    collection.Update(setting);
                }
            }
            catch (Exception ex)
            {
                _ = LogHelper.Error(ex);
            }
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
            if (_isSubtitleDrawerOpen)
            {
                SetSubtitleDrawerOpen(false);
                args.Handled = true;
                return;
            }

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
            Point current = e.GetCurrentPoint(rootGrid).Position;

            if (_hasLastPointerPosition)
            {
                double dx = current.X - _lastPointerPosition.X;
                double dy = current.Y - _lastPointerPosition.Y;
                if (Math.Abs(dx) < 4 && Math.Abs(dy) < 4)
                {
                    // 点击隐藏控制栏后，布局变化可能产生一次同位置的指针移动事件，忽略它
                    return;
                }

                _hasLastPointerPosition = false;
            }

            if (DateTime.UtcNow < _suppressControlsShowUntil)
            {
                return;
            }

            NotifyUserActivity();
        }

        /// <summary>
        /// 单击画面切换控制栏显示/隐藏；控制栏、字幕抽屉、播放列表等区域的点击不参与切换。
        /// </summary>
        private void RootGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (e.OriginalSource is DependencyObject source
                && (IsDescendantOf(source, playbackControls)
                    || IsDescendantOf(source, subtitleDrawer)
                    || IsDescendantOf(source, lv)
                    || IsDescendantOf(source, msgBar)))
            {
                return;
            }

            if (sc.ActualWidth <= 0 || sc.ActualHeight <= 0)
            {
                return;
            }

            var pointerPoint = e.GetCurrentPoint(rootGrid);
            if (!pointerPoint.Properties.IsLeftButtonPressed)
            {
                return;
            }

            GeneralTransform transform = sc.TransformToVisual(rootGrid);
            Rect videoBounds = transform.TransformBounds(new Rect(0, 0, sc.ActualWidth, sc.ActualHeight));
            Point position = pointerPoint.Position;
            if (!videoBounds.Contains(position))
            {
                return;
            }

            if (playbackControls.Visibility == Visibility.Visible)
            {
                HidePlaybackControls();
                _controlsIdleTimer.Stop();
                // 避免本次点击产生的指针移动事件立刻又把控制栏显示出来
                _lastPointerPosition = position;
                _hasLastPointerPosition = true;
                _suppressControlsShowUntil = DateTime.UtcNow.AddMilliseconds(400);
            }
            else
            {
                _hasLastPointerPosition = false;
                ShowPlaybackControls();
                ResetControlsIdleTimer();
            }
        }

        private static bool IsDescendantOf(DependencyObject? element, DependencyObject ancestor)
        {
            while (element is not null)
            {
                if (ReferenceEquals(element, ancestor))
                {
                    return true;
                }

                try
                {
                    element = VisualTreeHelper.GetParent(element);
                }
                catch
                {
                    return false;
                }
            }

            return false;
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
            player.PlaybackSession.NaturalVideoSizeChanged += PlaybackSession_NaturalVideoSizeChanged;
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
                _hookedPlayer.PlaybackSession.NaturalVideoSizeChanged -= PlaybackSession_NaturalVideoSizeChanged;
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
                UpdateVideoContentRect();
                RefreshProgressFromPlayer();
                UpdateSubtitleForPosition(sender.PlaybackSession.Position);
                StartProgressReportTimer();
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
                _progressTrackingEnabled = false;
                StopProgressReportTimer();
                _currentPickCode = null;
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
                // 播放完毕立即上报，避免下次打开时又从结尾续播
                long endSeconds = (long)_duration.TotalSeconds;
                ReportPlaybackProgress(watchEnd: true, seconds: endSeconds > 0 ? endSeconds : null);
                StopProgressReportTimer();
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

        private void PlaybackSession_NaturalVideoSizeChanged(MediaPlaybackSession sender, object args)
        {
            int sessionId = _playbackSessionId;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isClosed || sessionId != _playbackSessionId)
                {
                    return;
                }

                UpdateVideoContentRect();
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

                // 播放结束后重新播放时恢复进度记录
                if (state == MediaPlaybackState.Playing && !_progressReportTimer.IsEnabled)
                {
                    StartProgressReportTimer();
                }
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

                // 播放完毕后从头重播时，重新开始记录进度
                if (_watchEndReported && position < TimeSpan.FromSeconds(1))
                {
                    _watchEndReported = false;
                    _lastReportedSeconds = -1;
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
                // 已播放到结尾的进度视为播放完毕，从头开始播放
                if (target >= duration - TimeSpan.FromSeconds(ResumeFinishedThresholdSeconds))
                {
                    target = TimeSpan.Zero;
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
            StopProgressReportTimer();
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

        /// <summary>
        /// 上报当前视频的播放进度；watchEnd 表示视频已播放完毕。
        /// </summary>
        private void ReportPlaybackProgress(bool watchEnd = false, long? seconds = null)
        {
            string? pickCode = _currentPickCode;
            if (pickCode.IsBlank())
            {
                return;
            }

            long progressSeconds = seconds ?? GetCurrentPlaybackSeconds();
            if (!watchEnd && progressSeconds <= 0)
            {
                return;
            }

            // 只有仍停留在结尾时才沿用“播放完毕”状态，避免重播后用旧状态覆盖进度
            long durationSeconds = (long)_duration.TotalSeconds;
            bool atEnd = durationSeconds > 0 && progressSeconds >= durationSeconds - ResumeFinishedThresholdSeconds;
            bool effectiveWatchEnd = watchEnd || (_watchEndReported && atEnd);
            if (progressSeconds == _lastReportedSeconds && effectiveWatchEnd == _watchEndReported)
            {
                return;
            }

            _lastReportedSeconds = progressSeconds;
            _watchEndReported = effectiveWatchEnd;
            _ = VideoProgressHelper.SaveProgressAsync(pickCode!, progressSeconds, effectiveWatchEnd);
        }

        /// <summary>
        /// 当前播放位置（秒）；播放器尚未就绪时返回 0。
        /// </summary>
        private long GetCurrentPlaybackSeconds()
        {
            MediaPlayer? player = sc.MediaPlayer;
            if (player is null)
            {
                return 0;
            }

            TimeSpan position = player.PlaybackSession.Position;
            return position > TimeSpan.Zero ? (long)position.TotalSeconds : 0;
        }

        private void StartProgressReportTimer()
        {
            if (_isClosed)
            {
                return;
            }

            _progressReportTimer.Stop();
            _progressReportTimer.Start();
        }

        private void StopProgressReportTimer()
        {
            _progressReportTimer.Stop();
        }

        private void ProgressReportTimer_Tick(object? sender, object e)
        {
            if (_isClosed)
            {
                StopProgressReportTimer();
                return;
            }

            ReportPlaybackProgress();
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

            UpdateSubtitleForPosition(position);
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
            if (_subtitleDocument is not null)
            {
                UpdateSubtitleForPosition(TimeSpan.FromSeconds(e.NewValue));
            }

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
