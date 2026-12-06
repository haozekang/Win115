using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.ComponentModel;
using Win115.Models;
using Win115.ViewModels;
using WinRT.Interop;
using WinUIEx;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace Win115.Views
{
    /// <summary>
    /// An empty window that can be used on its own or navigated to within a Frame.
    /// </summary>
    public sealed partial class ViewImagesWindow : Window
    {
        /// <summary>
        /// 底部缩略图的宽度与间距，需与 XAML 模板保持一致（ItemContainer Width=100 + StackLayout Spacing=8）
        /// </summary>
        private const double ThumbnailWidth = 100;

        private const double ThumbnailSpacing = 8;

        /// <summary>
        /// 缩略图与列表可视区边缘之间保留的距离，避免选中项紧贴边缘被裁掉
        /// </summary>
        private const double ThumbnailVisibilityMargin = 8;

        /// <summary>
        /// 滚轮一档（120）对应的滚动距离，约两张缩略图
        /// </summary>
        private const double ThumbnailWheelStepPerNotch = 2 * (ThumbnailWidth + ThumbnailSpacing);

        private const double WheelDeltaPerNotch = 120;

        private ViewImagesViewModel _viewModel;
        private UserInfoModel? _user;

        /// <summary>
        /// 窗口缩放后已排队等待校正缩略图位置的标记，避免连续缩放时反复滚动
        /// </summary>
        private bool _thumbnailScrollPending;

        /// <summary>
        /// 缩略图列表首次布局完成前不响应 SizeChanged，此时由 Iv_Loaded 负责初始定位
        /// </summary>
        private bool _thumbnailLayoutReady;

        /// <summary>
        /// 选择变化后的滚动是否还在等待落定校验
        /// </summary>
        private bool _thumbnailCheckPending;

        private int _thumbnailCheckFrames;
        private double _thumbnailCheckOffset = double.NaN;

        /// <summary>
        /// 滚轮连续滚动时累积的目标偏移。带动画滚动时如果每次都以"动画中的当前偏移"为基准，
        /// 位移会被动画吃掉，所以这里始终以累积目标为基准；滚轮停下后再清空。
        /// </summary>
        private double? _wheelTargetOffset;

        private readonly DispatcherTimer _wheelTargetResetTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

        public ViewImagesWindow(ViewImagesViewModel viewModel)
        {
            _user = App.Resolve<UserInfoModel>();
            _viewModel = viewModel;
            ExtendsContentIntoTitleBar = true;
            InitializeComponent();

            this.SetTitleBar(titleBar);

            _wheelTargetResetTimer.Tick += (_, _) =>
            {
                _wheelTargetResetTimer.Stop();
                _wheelTargetOffset = null;
            };
            iv.Loaded += Iv_Loaded;
            iv.SizeChanged += Iv_SizeChanged;
            Closed += (_, _) =>
            {
                _thumbnailLayoutReady = false;
                _wheelTargetResetTimer.Stop();
            };
            img.ImageOpened += Img_ImageOpened;
            img.ImageFailed += Img_ImageFailed;

            var hwnd = WindowNative.GetWindowHandle(this);
            // ViewModel 中的文件选择器、对话框需要图片窗口自身的句柄与 XamlRoot
            _viewModel.WindowHandle = hwnd;
            _viewModel.XamlRootProvider = () => img.XamlRoot;
            _viewModel.PropertyChanged += ViewModel_PropertyChanged;
            var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWindow = AppWindow.GetFromWindowId(windowId);

            if (appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(true, false);
            }
            appWindow.SetIcon("Assets/favicon.ico");
        }

        private void Img_ImageFailed(object sender, ExceptionRoutedEventArgs e)
        {
            _viewModel.IsImageLoading = false;
        }

        private void Img_ImageOpened(object sender, RoutedEventArgs e)
        {
            _viewModel.IsImageLoading = false;
            sc.ZoomTo(1f, null);
        }

        private void Iv_Loaded(object sender, RoutedEventArgs e)
        {
            iv.ScrollView.ViewChanged += ScrollView_ViewChanged;
            if (iv.ScrollView.Content is ItemsRepeater repeater)
            {
                repeater.BringIntoViewRequested += Repeater_BringIntoViewRequested;
            }
            iv.Loaded -= Iv_Loaded;
            // 窗口的 x:Bind 绑定在首次激活时才初始化，其中重新给 ItemsSource 赋值会清空选中项；
            // 待列表加载完成后重新同步选中项，并刷新命令的可用状态（下一张按钮在刚打开时依赖它）
            if (_viewModel.SelectedImageItem is { } selectedImageItem)
            {
                SelectInView(selectedImageItem);
                // 打开窗口时选中项可能已经由 MyFilesPage 通过 SetSelectedItem 写入（SelectInView 不会重复选中），
                // 这里再按选中项定位一次缩略图，避免打开靠后的图片时对应缩略图不在可视区
                int index = _viewModel.ImageFileItems.IndexOf(selectedImageItem);
                if (index >= 0)
                {
                    ScrollSelectedThumbnailIntoView(index);
                }
            }
            _thumbnailLayoutReady = true;
            _viewModel.NotifyImageCommandStateChanged();
        }

        private async void ScrollView_ViewChanged(ScrollView sender, object args)
        {
            double horizontalOffset = iv.ScrollView.HorizontalOffset;
            double scrollableWidth = iv.ScrollView.ScrollableWidth;
            if (scrollableWidth - horizontalOffset < 100)
            {
                if (_viewModel.ImageFileItems.HasMoreItems)
                {
                    await _viewModel.ImageFileItems.LoadMoreItemsAsync(30);
                }
            }
        }

        private void iv_SelectionChanged(ItemsView sender, ItemsViewSelectionChangedEventArgs args)
        {
            var item = sender.SelectedItem as MyFileItemModel;
            // ItemsView 重新设置 ItemsSource（窗口首次激活时 x:Bind 才会赋值）后会清空选中项，
            // 这里不能跟着把 ViewModel 中已选中的图片清掉，否则上一张/下一张会一直不可用
            if (item is null)
            {
                return;
            }
            _viewModel.IsImageLoading = true;
            // 由 ViewModel 驱动的选中项变化无需再回写
            if (!ReferenceEquals(_viewModel.SelectedImageItem, item))
            {
                _viewModel.SelectedImageItem = item;
            }
        }

        /// <summary>
        /// ViewModel 切换图片（上一张/下一张/删除后自动切换）时同步视图选中项
        /// </summary>
        private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(ViewImagesViewModel.SelectedImageItem))
            {
                return;
            }
            var selectedImageItem = _viewModel.SelectedImageItem;
            if (selectedImageItem is null)
            {
                // 图片被全部删除时清空视图选中项
                iv.DeselectAll();
                return;
            }
            SelectInView(selectedImageItem);
        }

        private void iv_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
        {
            var scrollView = iv.ScrollView;
            if (scrollView is null)
            {
                return;
            }
            var pointerPoint = e.GetCurrentPoint(sender as UIElement);
            int delta = pointerPoint.Properties.MouseWheelDelta;
            if (delta > 0)
            {
                if (scrollView.HorizontalOffset <= 0)
                {
                    e.Handled = true;
                    return;
                }
            }
            else if (delta < 0)
            {
                if (scrollView.ScrollableWidth <= scrollView.HorizontalOffset)
                {
                    e.Handled = true;
                    return;
                }
            }
            else
            {
                return;
            }
            // 带动画平滑滚动，但基准取累积目标而不是动画中的当前偏移，
            // 这样连续滚轮时位移不会被动画吃掉，手感既平滑又跟手
            double step = delta / WheelDeltaPerNotch * ThumbnailWheelStepPerNotch;
            double baseOffset = _wheelTargetOffset ?? scrollView.HorizontalOffset;
            double target = Math.Clamp(baseOffset - step, 0, scrollView.ScrollableWidth);
            _wheelTargetOffset = target;
            _wheelTargetResetTimer.Stop();
            _wheelTargetResetTimer.Start();
            ScrollThumbnailsTo(target, animate: true);
        }

        /// <summary>
        /// 清空滚轮累积的目标偏移；选中项变化等程序滚动时调用，避免累积目标与实际偏移不同步
        /// </summary>
        private void ResetWheelTarget()
        {
            _wheelTargetResetTimer.Stop();
            _wheelTargetOffset = null;
        }

        private void Window_Activated(object sender, WindowActivatedEventArgs args)
        {
        }

        internal void SetSelectedItem(MyFileItemModel? selectedImageItem)
        {
            if (selectedImageItem is null)
            {
                _viewModel.IsImageLoading = false;
                return;
            }
            // ViewModel 是选中项的唯一来源，命令（上一张/下一张等）的可用状态都依据它计算，
            // 这里必须显式回写，不能只依赖视图的选中回调
            _viewModel.SelectedImageItem = selectedImageItem;
            SelectInView(selectedImageItem);
        }

        /// <summary>
        /// 在图片列表中选中指定图片，并保证它在缩略图列表的可见范围内
        /// </summary>
        private void SelectInView(MyFileItemModel? selectedImageItem)
        {
            if (selectedImageItem is null)
            {
                return;
            }
            int index = _viewModel.ImageFileItems.IndexOf(selectedImageItem);
            if (index < 0)
            {
                return;
            }
            // 程序主动移动列表前先清掉滚轮的累积目标，避免两边目标不同步
            ResetWheelTarget();
            if (!ReferenceEquals(iv.SelectedItem, selectedImageItem))
            {
                // 由 ViewModel 驱动的切换（上一张/下一张、删除后自动切换）：选中后把当前项放到可视区起始位置
                iv.Select(index);
                ScrollSelectedThumbnailIntoView(index);
            }
            else
            {
                // 用户点击缩略图时视图已经选中了该项，此时不应再让列表大幅跳动，
                // 只需保证它没有被列表边缘裁掉（点到贴着边缘的半张缩略图时会出现这种情况）
                EnsureThumbnailVisible(index, animate: true);
            }
        }

        /// <summary>
        /// 把指定缩略图滚动到列表可视区的起始位置
        /// </summary>
        private void ScrollSelectedThumbnailIntoView(int index)
        {
            var scrollView = iv.ScrollView;
            if (scrollView is null)
            {
                return;
            }
            // 上一张/下一张切换到分页边界时会先加载下一页，集合刚变化时布局还没更新，
            // 这里先强制布局，否则会用旧的可滚动范围裁剪目标位置，选中项可能停在可视区外
            iv.UpdateLayout();

            if (TryGetThumbnailBounds(index, scrollView, out var bounds))
            {
                // 用容器的实际布局位置定位，不依赖固定的内边距/间距假设
                double visibleLeft = iv.Padding.Left + ThumbnailVisibilityMargin;
                ScrollThumbnailsTo(
                    scrollView.HorizontalOffset + bounds.X - visibleLeft,
                    animate: true);
            }
            else
            {
                // 目标项还没被实现：按索引估算，同样要让出 Padding 的内缩
                double itemLeft = iv.Padding.Left + index * (ThumbnailWidth + ThumbnailSpacing);
                double visibleLeft = iv.Padding.Left + ThumbnailVisibilityMargin;
                ScrollThumbnailsTo(itemLeft - visibleLeft, animate: true);
            }
            ScheduleThumbnailVisibilityCheck();
        }

        /// <summary>
        /// 保证当前选中的缩略图完整显示在列表可视区内
        /// </summary>
        private void EnsureSelectedThumbnailVisible(bool animate)
        {
            if (_viewModel.SelectedImageItem is not { } selectedImageItem)
            {
                return;
            }
            int index = _viewModel.ImageFileItems.IndexOf(selectedImageItem);
            if (index >= 0)
            {
                EnsureThumbnailVisible(index, animate);
            }
        }

        /// <summary>
        /// 保证指定缩略图完整显示在列表可视区内：只在被边缘挡住时做最小幅度的滚动，
        /// 已经完整可见时不动。窗口缩放后视图宽度变化，选中项可能被挤出可视区，也用它拉回来。
        /// 位置优先取容器的实际布局结果，容器还没被实现时才退化为按索引估算。
        /// </summary>
        private void EnsureThumbnailVisible(int index, bool animate)
        {
            var scrollView = iv.ScrollView;
            if (scrollView is null)
            {
                return;
            }
            // 加载更多图片、窗口缩放之后布局可能还没跑完，先强制布局，位置和可滚动范围才是最新的
            iv.UpdateLayout();

            if (TryGetThumbnailBounds(index, scrollView, out var bounds))
            {
                // 可见区是"视口再内缩 ItemsView.Padding"，因此左右边界都要把 Padding 算进去
                double visibleLeft = iv.Padding.Left + ThumbnailVisibilityMargin;
                double visibleRight = scrollView.ViewportWidth - iv.Padding.Right - ThumbnailVisibilityMargin;
                double target = double.NaN;
                if (bounds.X < visibleLeft)
                {
                    // 左侧被挡住：把该项右移到可见区留白处
                    target = scrollView.HorizontalOffset + bounds.X - visibleLeft;
                }
                else if (bounds.X + bounds.Width > visibleRight)
                {
                    // 右侧被挡住：把该项左移到可见区留白处
                    target = scrollView.HorizontalOffset + bounds.X + bounds.Width - visibleRight;
                }
                if (double.IsNaN(target))
                {
                    return;
                }
                ScrollThumbnailsTo(target, animate);
                if (animate)
                {
                    ScheduleThumbnailVisibilityCheck();
                }
                return;
            }

            // 目标项在可视区外、还没被实现：先按索引估算位置滚过去，落定后由校验按实际位置校正
            double itemLeft = iv.Padding.Left + index * (ThumbnailWidth + ThumbnailSpacing);
            double fallbackVisibleLeft = iv.Padding.Left + ThumbnailVisibilityMargin;
            ScrollThumbnailsTo(itemLeft - fallbackVisibleLeft, animate);
            if (animate)
            {
                ScheduleThumbnailVisibilityCheck();
            }
        }

        /// <summary>
        /// 取缩略图容器相对列表可视区的位置；容器不在已实现范围内时返回 false
        /// </summary>
        private bool TryGetThumbnailBounds(int index, ScrollView scrollView, out Windows.Foundation.Rect bounds)
        {
            bounds = default;
            if (scrollView.Content is not ItemsRepeater repeater
                || repeater.TryGetElement(index) is not FrameworkElement element
                || element.ActualWidth <= 0)
            {
                return false;
            }
            bounds = element.TransformToVisual(scrollView).TransformBounds(
                new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
            return true;
        }

        /// <summary>
        /// 选择变化引起的滚动结束后再校验一次：如果选中项仍被裁掉（例如被框架自带的带入可视区滚动覆盖），
        /// 就按实际位置立刻补正，保证选中项最终一定是完整可见的
        /// </summary>
        private void ScheduleThumbnailVisibilityCheck()
        {
            if (_thumbnailCheckPending)
            {
                return;
            }
            _thumbnailCheckPending = true;
            _thumbnailCheckFrames = 0;
            _thumbnailCheckOffset = double.NaN;
            CompositionTarget.Rendering += ThumbnailVisibilityCheckOnRendering;
        }

        private void ThumbnailVisibilityCheckOnRendering(object? sender, object e)
        {
            var scrollView = iv.ScrollView;
            if (!_thumbnailLayoutReady || scrollView is null)
            {
                StopThumbnailVisibilityCheck();
                return;
            }
            double horizontalOffset = scrollView.HorizontalOffset;
            if (double.IsNaN(_thumbnailCheckOffset))
            {
                _thumbnailCheckOffset = horizontalOffset;
                _thumbnailCheckFrames = 0;
                return;
            }
            if (Math.Abs(horizontalOffset - _thumbnailCheckOffset) > 0.5)
            {
                // 还在滚动，等它停下来
                _thumbnailCheckOffset = horizontalOffset;
                _thumbnailCheckFrames = 0;
                return;
            }
            if (++_thumbnailCheckFrames < 8)
            {
                return;
            }
            StopThumbnailVisibilityCheck();
            // 只在动画结束后按实际位置校正一次，不会和用户自己的滚动打架
            EnsureSelectedThumbnailVisible(animate: false);
        }

        private void StopThumbnailVisibilityCheck()
        {
            if (!_thumbnailCheckPending)
            {
                return;
            }
            _thumbnailCheckPending = false;
            CompositionTarget.Rendering -= ThumbnailVisibilityCheckOnRendering;
        }

        /// <summary>
        /// 缩略图进入列表可视区时才加载网络图片，避免还没滚动到的缩略图提前发起网络请求
        /// </summary>
        private void ThumbImage_EffectiveViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args)
        {
            LoadThumbIfVisible(sender);
        }

        /// <summary>
        /// 容器被实现（或复用）时检查一次；此时可能还没完成布局，延后一轮再判断
        /// </summary>
        private void ThumbImage_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is not Image image)
            {
                return;
            }
            App.DispatcherQueue?.TryEnqueue(() => LoadThumbIfVisible(image));
        }

        /// <summary>
        /// 容器被复用于另一张图片时，按新的数据项重新判断是否加载
        /// </summary>
        private void ThumbImage_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args)
        {
            LoadThumbIfVisible(sender);
        }

        /// <summary>
        /// 只在缩略图与列表可视区相交时设置网络图片源；已经加载过的不重复处理
        /// </summary>
        private void LoadThumbIfVisible(FrameworkElement element)
        {
            if (element is not Image image
                || (element.DataContext as MyFileItemModel ?? image.Tag as MyFileItemModel) is not { } item)
            {
                return;
            }
            var thumb = item.ThumbImg;
            if (thumb is null || ReferenceEquals(image.Source, thumb))
            {
                return;
            }
            var scrollView = iv.ScrollView;
            if (scrollView is null || !IsInThumbnailViewport(image, scrollView))
            {
                return;
            }
            image.Source = thumb;
        }

        /// <summary>
        /// 判断缩略图当前是否与列表可视区相交（不依赖缓存区大小，严格按实际坐标判断）。
        /// 注意：还没加载图片的 Image 尺寸是 0，此时退化为用左上角锚点判断，否则会永远判定为不可见。
        /// </summary>
        private static bool IsInThumbnailViewport(FrameworkElement element, ScrollView scrollView)
        {
            var origin = element.TransformToVisual(scrollView).TransformPoint(new Windows.Foundation.Point(0, 0));
            double width = element.ActualWidth;
            double height = element.ActualHeight;
            return origin.X + width > 0
                && origin.X < scrollView.ViewportWidth
                && origin.Y + height > 0
                && origin.Y < scrollView.ViewportHeight;
        }

        /// <summary>
        /// 窗口尺寸变化后保持选中缩略图可见
        /// </summary>
        private void Iv_SizeChanged(object sender, SizeChangedEventArgs e)
        {            if (!_thumbnailLayoutReady || _thumbnailScrollPending)
            {
                return;
            }
            _thumbnailScrollPending = true;
            // SizeChanged 在布局过程中触发，等本轮布局完成后再滚动；连续缩放时只排一次
            App.DispatcherQueue?.TryEnqueue(() =>
            {
                _thumbnailScrollPending = false;
                if (_thumbnailLayoutReady)
                {
                    // 窗口缩放会改变可滚动范围，先丢掉滚轮的累积目标再按实际位置校正
                    ResetWheelTarget();
                    EnsureSelectedThumbnailVisible(animate: false);
                }
            });
        }

        /// <summary>
        /// 点击缩略图或键盘聚焦时，框架会把它“带入可视区”，但只会贴到可视区的边缘。
        /// 这里给请求补上边缘留白，让选中项和窗口边缘之间始终保留距离，避免选中框紧贴甚至被裁掉。
        /// </summary>
        private void Repeater_BringIntoViewRequested(UIElement sender, BringIntoViewRequestedEventArgs args)
        {
            var scrollView = iv.ScrollView;
            if (scrollView is null)
            {
                return;
            }
            int index = GetThumbnailIndex(args.TargetElement);
            if (index < 0 || !TryGetThumbnailBounds(index, scrollView, out var bounds))
            {
                return;
            }
            // 框架只保证元素放进"视口"，不知道视口两侧还被 ItemsView.Padding 内缩了一圈，
            // 所以这里要连同 Padding 一起补上，否则元素仍会被裁掉那一条边
            double paddingLeft = iv.Padding.Left;
            double paddingRight = iv.Padding.Right;
            if (bounds.X < paddingLeft + ThumbnailVisibilityMargin)
            {
                // 左侧被挡住：少滚 Padding+留白 这么多，避免缩略图紧贴左边缘
                args.HorizontalOffset = paddingLeft + ThumbnailVisibilityMargin;
            }
            else if (bounds.X + bounds.Width > scrollView.ViewportWidth - paddingRight - ThumbnailVisibilityMargin)
            {
                // 右侧被挡住：多滚 Padding+留白 这么多，避免缩略图紧贴右边缘
                args.HorizontalOffset = -(paddingRight + ThumbnailVisibilityMargin);
            }
        }

        /// <summary>
        /// 取缩略图项在列表中的序号；目标元素不是缩略图时返回 -1
        /// </summary>
        private int GetThumbnailIndex(UIElement? target)
        {
            if (iv.ScrollView?.Content is not ItemsRepeater repeater || target is null)
            {
                return -1;
            }
            DependencyObject? current = target;
            while (current is not null && !ReferenceEquals(current, repeater))
            {
                DependencyObject? parent = VisualTreeHelper.GetParent(current);
                if (ReferenceEquals(parent, repeater) && current is UIElement element)
                {
                    return repeater.GetElementIndex(element);
                }
                current = parent;
            }
            return -1;
        }

        /// <summary>
        /// 滚动缩略图列表到指定偏移。
        /// 目标偏移必须夹在可滚动范围内：ScrollView 的动画滚动不会裁剪超范围的目标，
        /// 之前直接按 index*108 推算偏移（且未做限制），滚到列表后段时会先冲过 ScrollableWidth
        /// 再回弹到末尾，表现为“先超出一截、再回到当前项”。滚轮滚动也有同样的问题。
        /// </summary>
        private void ScrollThumbnailsTo(double offset, bool animate)
        {
            var scrollView = iv.ScrollView;
            if (scrollView is null)
            {
                return;
            }
            double targetOffset = Math.Clamp(offset, 0, scrollView.ScrollableWidth);
            if (Math.Abs(targetOffset - scrollView.HorizontalOffset) < 0.5)
            {
                return;
            }
            scrollView.ScrollTo(
                targetOffset,
                scrollView.VerticalOffset,
                new ScrollingScrollOptions(
                    animate ? ScrollingAnimationMode.Enabled : ScrollingAnimationMode.Disabled,
                    ScrollingSnapPointsMode.Ignore));
        }

        private void btn_max_Click(object sender, RoutedEventArgs e)
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
            var appWindow = AppWindow.GetFromWindowId(windowId);

            if (appWindow.Presenter is OverlappedPresenter presenter)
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
    }
}
