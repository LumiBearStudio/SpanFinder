using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.Extensions.DependencyInjection;
using Span.Helpers;
using Span.Models;
using Span.ViewModels;
using Span.Services;
using Span.Services.FileOperations;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace Span
{
    /// <summary>
    /// MainWindow의 드래그 앤 드롭 처리 부분 클래스.
    /// Miller Column 내 파일/폴더 드래그, 즐겨찾기 드롭, 폴더 간 드롭,
    /// 외부 애플리케이션 간 StorageItems 교환, 스프링 로디드 폴더,
    /// 컬럼 리사이즈 그립 등의 기능을 담당한다.
    /// </summary>
    public sealed partial class MainWindow
    {
        // 드래그 시각 피드백용 브러시 캐시 (매 이벤트 할당 방지)
        private static readonly SolidColorBrush _dragHighlightBrush = new(Microsoft.UI.Colors.White) { Opacity = 0.08 };
        private static readonly SolidColorBrush _transparentBrush = new(Microsoft.UI.Colors.Transparent);
        // Issue #62: 사이드바 hover는 테마 브러시(SpanBgHoverBrush)를 호출 시점에 조회한다.
        // 기존의 흰색 5% 고정값은 라이트 테마(거의 흰 배경)에서 사실상 보이지 않아
        // 드라이브/휴지통 클릭이 아무 반응 없는 것처럼 느껴졌다.
        private static readonly SolidColorBrush _gripHighlightBrush = new(Microsoft.UI.Colors.Gray) { Opacity = 0.3 };

        /// <summary>
        /// 내부 드래그 진행 중 플래그. 드래그 중 ActivePane 전환을 방지하기 위해 사용.
        /// </summary>
        internal bool IsDragInProgress { get; private set; }

        // Modifier key 폴링: 드래그 중 Ctrl/Shift/Alt 변경 시 DragOver 강제 재발생.
        // DispatcherTimer는 OLE 드래그 모달 루프 중 Tick이 발생하지 않으므로
        // System.Threading.Timer(스레드 풀 기반)를 사용한다.
        private System.Threading.Timer? _modifierPollTimer;
        private int _lastModifierSnapshot;
        private int _nudgeCountdown;

        /// <summary>
        /// Window the taskbar switched to while the user hovered one of its buttons during a drag
        /// (zero otherwise). Kept above Span for the rest of the drag.
        /// </summary>

        // 커스텀 드래그 오버레이: WinUI 기본 ListView 행 스크린샷 + 시스템 Caption 대신
        // 앱 폰트/테마에 맞는 경량 오버레이로 아이콘+파일명+작업 텍스트를 표시한다.
        private Border? _dragOverlay;
        private TextBlock? _dragOverlayItemText;
        private TextBlock? _dragOverlayOpText;
        private Border? _dragOverlayBadge;
        private TextBlock? _dragOverlayBadgeText;
        private TranslateTransform? _dragOverlayTransform;
        // 아이콘 스택 레이어 (최대 3개, 반투명 겹침)
        private readonly TextBlock[] _dragOverlayIcons = new TextBlock[3];
        // 드래그 시작 시 캡처한 항목 정보 (DragOver에서 사용)
        private int _dragItemCount;
        private string _dragItemName = "";
        private List<string> _dragItemIcons = new();

        // ── Explorer-like drag behaviour ──
        /// <summary>Last DragOver tick from any source; a long gap marks a new drag session.</summary>
        private long _lastDragOverTicks;
        /// <summary>True while the pointer rests in an auto-scroll edge zone of a list during a drag.</summary>
        private volatile bool _dragAutoScrollActive;
        /// <summary>Paths of an external (Explorer → Span) drag, resolved once per session for the Move/Copy default.</summary>
        /// <summary>Sidebar drives: "root exists" per drag session (network roots can be slow to probe).</summary>
        private readonly Dictionary<string, bool> _driveDropAvailability = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Inner ScrollViewer per list, for drag auto-scroll.</summary>
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ListViewBase, ScrollViewer> _dragScrollViewers = new();
        /// <summary>Right-button drag helpers of the Miller column lists (keyed by the column content Grid).</summary>
        private readonly Dictionary<Grid, Helpers.RightButtonDragHelper> _rightDragHelpers = new();
        private const double DragAutoScrollEdge = 32;
        private const double DragAutoScrollMaxStep = 20;
        /// <summary>Gap between DragOver events after which the next one starts a new session.</summary>
        private const int DragSessionGapMs = 1500;
        /// <summary>Poll timer lifetime after the last DragOver of an external drag.</summary>
        private const int ExternalDragIdleMs = 10000;

        #region Drag & Drop: Drag start and Favorites

        /// <summary>
        /// Miller Column ListView에서 드래그 시작 시 호출.
        /// 드래그 데이터에 경로 목록과 출처 패널 정보를 설정하고,
        /// 외부 앱 드롭을 위한 StorageItems를 지연 로딩으로 제공한다.
        /// 러버밴드 선택 중에는 드래그를 취소한다.
        /// </summary>
        private void OnDragItemsStarting(object sender, DragItemsStartingEventArgs e)
        {
            // Cancel file D&D if rubber-band selection is active
            if (_rubberBandHelpers.Values.Any(h => h.IsActive))
            { e.Cancel = true; return; }

            // Allow dragging both files and folders. No Explorer-style "select the dragged item"
            // here: selecting a folder in a Miller column navigates into it.
            var items = e.Items.OfType<FileSystemViewModel>().ToList();
            if (items.Count == 0) { e.Cancel = true; return; }

            BeginFileDrag(items, e.Data, DeterminePane(sender) == "Right", useIconService: false);
        }

        /// <summary>
        /// Common start of an internal file drag (left or right mouse button): captures the
        /// overlay info, fills the DataPackage and starts drag tracking.
        /// </summary>
        private void BeginFileDrag(IReadOnlyList<FileSystemViewModel> items, DataPackage data, bool isRightPane, bool useIconService)
        {
            CaptureDragOverlayInfo(items, useIconService);
            // 텍스트(CF_UNICODETEXT)는 싣지 않는다 — 탐색기처럼 파일 형식만 제공해야 Discord 등
            // Chromium/Electron 앱이 드롭을 텍스트가 아닌 파일 업로드로 처리한다. 내부 드롭은 SourcePaths 사용.
            Helpers.ViewDragDropHelper.PopulateDragData(data, items, isRightPane);
            BeginOutboundFileDrag();
        }

        /// <summary>드래그 오버레이용 항목 정보 캡처 (최대 3개 아이콘 — 스택 표시용).</summary>
        private void CaptureDragOverlayInfo(IReadOnlyList<FileSystemViewModel> items, bool useIconService)
        {
            _dragItemCount = items.Count;
            _dragItemName = items.Count > 0 ? items[0].Name : "";
            var iconSvc = Services.IconService.Current;
            _dragItemIcons = items.Take(3).Select(i =>
            {
                if (!useIconService && !string.IsNullOrEmpty(i.IconGlyph)) return i.IconGlyph;
                if (i is FolderViewModel) return iconSvc?.FolderGlyph ?? "\uED53";
                return iconSvc?.GetIcon(System.IO.Path.GetExtension(i.Path)) ?? "\uECE0";
            }).ToList();
        }

        /// <summary>
        /// 드래그 작업 완료(드롭 또는 취소) 시 IsDragInProgress 플래그를 해제한다.
        ///
        /// </summary>
        private void OnDragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
        {
            EndOutboundFileDrag();
        }

        /// <summary>
        /// Start outbound drag tracking (modifier poll for Copy/Move/Link caption + auto-scroll).
        /// </summary>
        private void BeginOutboundFileDrag()
        {
            _suppressDragActivation = _activationDeferred;
            _activationDeferred = false;
            IsDragInProgress = true;
            StartModifierPollTimer();
        }

        /// <summary>
        /// End outbound drag.
        /// </summary>
        private void EndOutboundFileDrag()
        {
            IsDragInProgress = false;
            _suppressDragActivation = false;
            _dragAutoScrollActive = false;
            HideFavoriteDropFeedback();
            StopModifierPollTimer();
            HideDragTooltip();
            _dragItemCount = 0;
        }


        /// <summary>
        /// Set while a press on an item of the inactive window keeps the window from activating:
        /// the release activates it, a drag start hands over to <see cref="_suppressDragActivation"/>.
        /// </summary>
        private bool _activationDeferred;

        /// <summary>
        /// True for an outbound drag that began in the inactive window. WinUI re-activates the drag
        /// source on every pointer move; that would push the window the user drags into behind us.
        /// </summary>
        private bool _suppressDragActivation;

        /// <summary>
        /// HCBT_ACTIVATE for this window. Explorer semantics: pressing an item of an inactive window
        /// does not raise it, so the item can be dragged straight into the app in front. A plain
        /// click activates the window on release instead.
        /// </summary>
        private bool ShouldBlockActivation()
        {
            if (_isClosed || _hwnd == IntPtr.Zero)
                return false;
            if (_suppressDragActivation && IsDragInProgress)
                return true;

            bool buttonDown = Helpers.NativeMethods.GetAsyncKeyState(Helpers.NativeMethods.VK_LBUTTON) < 0
                || Helpers.NativeMethods.GetAsyncKeyState(Helpers.NativeMethods.VK_RBUTTON) < 0;
            if (_activationDeferred)
            {
                if (buttonDown)
                    return true;
                _activationDeferred = false; // release never reached us; do not block for good
            }

            if (!buttonDown || Helpers.NativeMethods.GetForegroundWindow() == _hwnd)
                return false;
            if (!IsDraggableItemAtCursor())
                return false;

            _activationDeferred = true;
            Helpers.DebugLogger.Log("[DragDrop] press on item of inactive window, activation deferred");
            return true;
        }

        private void OnGlobalPointerReleased(object sender, PointerRoutedEventArgs e)
        {
            CompleteDeferredActivation();
        }

        /// <summary>
        /// Capture is lost when a drag takes over (button still down: leave the flags to the drag
        /// start) or when the release went elsewhere (button up: activate like a click).
        /// </summary>
        private void OnGlobalPointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            if (!_activationDeferred) return;
            bool buttonDown = Helpers.NativeMethods.GetAsyncKeyState(Helpers.NativeMethods.VK_LBUTTON) < 0
                || Helpers.NativeMethods.GetAsyncKeyState(Helpers.NativeMethods.VK_RBUTTON) < 0;
            if (!buttonDown)
                CompleteDeferredActivation();
        }

        /// <summary>Button released without a drag: activate now, like a normal click would have.</summary>
        private void CompleteDeferredActivation()
        {
            if (!_activationDeferred) return;
            _activationDeferred = false;
            if (Helpers.NativeMethods.GetForegroundWindow() != _hwnd)
            {
                Helpers.DebugLogger.Log("[DragDrop] deferred activation on release");
                Helpers.NativeMethods.SetForegroundWindow(_hwnd);
            }
        }

        /// <summary>True when the cursor is over an item of a list whose items can be dragged.</summary>
        private bool IsDraggableItemAtCursor()
        {
            if (_isClosed || Content is not UIElement root || root.XamlRoot == null)
                return false;
            try
            {
                Helpers.NativeMethods.GetCursorPos(out var pt);
                if (!Helpers.NativeMethods.ScreenToClient(_hwnd, ref pt))
                    return false;
                double scale = root.XamlRoot.RasterizationScale;
                var hit = VisualTreeHelper.FindElementsInHostCoordinates(new Point(pt.X / scale, pt.Y / scale), root).FirstOrDefault();
                for (DependencyObject? d = hit; d != null; d = VisualTreeHelper.GetParent(d))
                {
                    if (d is Microsoft.UI.Xaml.Controls.Primitives.SelectorItem container)
                        return ItemsControl.ItemsControlFromItemContainer(container) is ListViewBase list && list.CanDragItems;
                }
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[DragDrop] item hit test failed: {ex.Message}");
            }
            return false;
        }

        /// <summary>
        /// 이벤트 발신자(ListView)가 좌측/우측 탐색기 중 어느 패널에 속하는지 판단한다.
        /// </summary>
        private string DeterminePane(object sender)
        {
            if (sender is DependencyObject depObj)
            {
                if (IsDescendant(RightPaneContainer, depObj))
                    return "Right";
            }
            return "Left";
        }

        /// <summary>What a drop on the favorites sidebar does.</summary>
        private enum FavoriteDropKind
        {
            /// <summary>Add as favorite at the insertion line (GroupId + BeforePath).</summary>
            Insert,
            /// <summary>Add as favorite at the end of the group under the pointer (header row).</summary>
            IntoGroup,
            /// <summary>Copy/move the dragged items into the favorite folder under the pointer.</summary>
            IntoFolder
        }

        private readonly record struct FavoriteDropTarget(
            FavoriteDropKind Kind,
            string? GroupId,
            string? BeforePath,
            FavoriteItem? Folder,
            int RowIndex,
            double LineY);

        /// <summary>Row whose background is highlighted while dragging (IntoGroup/IntoFolder).</summary>
        private Panel? _favoritesDropHighlight;

        /// <summary>
        /// 즐겨찾기 사이드바 위 드래그: 행 가장자리 = 삽입선(즐겨찾기 추가), 폴더 행 가운데 = 그 폴더로 복사/이동,
        /// 그룹 헤더 = 그룹에 추가.
        /// </summary>
        private void OnFavoritesDragOver(object sender, DragEventArgs e)
        {
            TrackDragOver(e);
            bool hasSourcePaths = Helpers.OutboundFileDragHelper.TryGetSourcePaths(e.DataView, out var sourcePaths);
            if (!hasSourcePaths && !HasDroppableData(e))
                return;

            var target = ResolveFavoriteDropTarget(e, hasSourcePaths ? sourcePaths : null);
            e.Handled = true;
            e.DragUIOverride.IsCaptionVisible = false;
            e.DragUIOverride.IsGlyphVisible = false;
            ShowFavoriteDropFeedback(target);
            var relativeTo = sender as UIElement ?? (UIElement)Content;

            if (target.Kind == FavoriteDropKind.IntoFolder && target.Folder != null)
            {
                var mode = ResolveDragDropMode(e, target.Folder.Path);
                e.AcceptedOperation = ToAcceptedOperation(mode);
                UpdateDragTooltip(GetDragCaption(mode, target.Folder.Name), e, relativeTo);
                return;
            }

            // Link (not Move) so the ListView does not treat folder drops as item reorder.
            e.AcceptedOperation = DataPackageOperation.Link;
            var groupName = !string.IsNullOrEmpty(target.GroupId)
                ? ViewModel.FavoriteGroups.FirstOrDefault(g => g.Id == target.GroupId)?.Name
                : null;
            var tip = string.IsNullOrEmpty(groupName)
                ? _loc.Get("DragAddToFavorites")
                : $"{_loc.Get("DragAddToFavorites")}: {groupName}";
            UpdateDragTooltip(tip, e, relativeTo);
        }

        private void OnFavoritesDragLeave(object sender, DragEventArgs e)
        {
            HideFavoriteDropFeedback();
            HideDragTooltip();
        }

        /// <summary>
        /// 즐겨찾기 사이드바에 드롭: 삽입 위치/그룹에 즐겨찾기 추가(폴더·파일), 또는 폴더 행 가운데면 파일 작업.
        /// </summary>
        private async void OnFavoritesDrop(object sender, DragEventArgs e)
        {
            _dragAutoScrollActive = false;
            HideDragTooltip();
            bool hasSourcePaths = Helpers.OutboundFileDragHelper.TryGetSourcePaths(e.DataView, out var sourcePaths);
            if (!hasSourcePaths && !HasDroppableData(e))
            {
                HideFavoriteDropFeedback();
                return;
            }

            e.Handled = true;
            // Resolve the position before the first await.
            var target = ResolveFavoriteDropTarget(e, hasSourcePaths ? sourcePaths : null);
            HideFavoriteDropFeedback();

            if (target.Kind == FavoriteDropKind.IntoFolder && target.Folder != null)
            {
                await CompleteDropAsync(e, target.Folder.Path);
                return;
            }

            try
            {
                var paths = await ExtractDropPaths(e);
                if (paths.Count == 0) return;

                foreach (var raw in paths)
                {
                    var path = raw.Trim();
                    if (path.Length == 0 || (!System.IO.Directory.Exists(path) && !System.IO.File.Exists(path)))
                        continue;
                    ViewModel.AddToFavorites(path, target.GroupId, target.BeforePath);
                    Helpers.DebugLogger.Log($"[Sidebar] Dropped to favorites: {path} group={target.GroupId ?? "(ungrouped)"} before={target.BeforePath ?? "(end)"}");
                }
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[DragDrop] OnFavoritesDrop error: {ex.Message}");
            }
        }

        /// <summary>
        /// Map the pointer to a drop target in the unified favorites list.
        /// Folder rows: top/bottom 30% insert before/after, middle 40% drops into the folder.
        /// File rows: upper/lower half insert before/after. Header rows: add to that group.
        /// </summary>
        private FavoriteDropTarget ResolveFavoriteDropTarget(DragEventArgs e, IReadOnlyList<string>? sourcePaths)
        {
            var rows = ViewModel.FavoritesSidebarRows;
            var list = FavoritesSidebarList;
            if (list == null || rows.Count == 0 || FavoritesFlatPanel.Visibility != Visibility.Visible)
                return new FavoriteDropTarget(FavoriteDropKind.Insert, null, null, null, -1, double.NaN);

            var y = e.GetPosition(list).Y;
            int insertAt = rows.Count;
            double lineY = double.NaN;

            for (int i = 0; i < rows.Count; i++)
            {
                if (list.ContainerFromIndex(i) is not FrameworkElement container) continue;
                var top = container.TransformToVisual(list).TransformPoint(new Point(0, 0)).Y;
                var bottom = top + container.ActualHeight;

                if (y < top)
                {
                    insertAt = i;
                    lineY = top;
                    break;
                }
                if (y >= bottom)
                {
                    lineY = bottom;
                    continue;
                }

                // Pointer is over row i
                if (rows[i] is FavoriteGroupHeaderRow header)
                    return new FavoriteDropTarget(FavoriteDropKind.IntoGroup, header.GroupId, null, null, i, double.NaN);

                if (rows[i] is FavoriteItemRow itemRow)
                {
                    var fraction = container.ActualHeight > 0 ? (y - top) / container.ActualHeight : 0.5;
                    bool canDropInto = !itemRow.Item.IsFile && CanDropIntoFavoriteFolder(itemRow.Item.Path, sourcePaths);
                    if (canDropInto && fraction > 0.3 && fraction < 0.7)
                        return new FavoriteDropTarget(FavoriteDropKind.IntoFolder, null, null, itemRow.Item, i, double.NaN);

                    bool before = canDropInto ? fraction <= 0.3 : fraction < 0.5;
                    insertAt = before ? i : i + 1;
                    lineY = before ? top : bottom;
                }
                break;
            }

            // Group = nearest header above the insertion point; BeforePath = next item in that group.
            string? groupId = null;
            bool groupCollapsed = false;
            for (int i = insertAt - 1; i >= 0; i--)
            {
                if (rows[i] is FavoriteGroupHeaderRow header)
                {
                    groupId = header.GroupId;
                    groupCollapsed = !header.IsExpanded;
                    break;
                }
            }
            string? beforePath = !groupCollapsed && insertAt < rows.Count && rows[insertAt] is FavoriteItemRow next
                ? next.Item.Path
                : null;

            return new FavoriteDropTarget(FavoriteDropKind.Insert, groupId, beforePath, null, insertAt, lineY);
        }

        /// <summary>Folder favorite can receive the dragged items (not itself, not a parent into its child, no archive).</summary>
        private static bool CanDropIntoFavoriteFolder(string folderPath, IReadOnlyList<string>? sourcePaths)
        {
            if (Helpers.ArchivePathHelper.IsArchivePath(folderPath)) return false;
            if (sourcePaths == null) return true;
            return !sourcePaths.Any(p =>
                p.Equals(folderPath, StringComparison.OrdinalIgnoreCase) ||
                folderPath.StartsWith(p.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        }

        private void ShowFavoriteDropFeedback(FavoriteDropTarget target)
        {
            Panel? highlight = null;
            if (target.Kind != FavoriteDropKind.Insert && target.RowIndex >= 0 &&
                FavoritesSidebarList.ContainerFromIndex(target.RowIndex) is ListViewItem item)
                highlight = item.ContentTemplateRoot as Panel;

            if (!ReferenceEquals(highlight, _favoritesDropHighlight))
            {
                if (_favoritesDropHighlight != null)
                    _favoritesDropHighlight.Background = _transparentBrush;
                _favoritesDropHighlight = highlight;
                if (highlight != null)
                    highlight.Background = _dragHighlightBrush;
            }

            if (target.Kind == FavoriteDropKind.Insert && !double.IsNaN(target.LineY))
            {
                FavoritesDropIndicator.Width = Math.Max(0, FavoritesSidebarList.ActualWidth - 16);
                Canvas.SetLeft(FavoritesDropIndicator, 8);
                Canvas.SetTop(FavoritesDropIndicator, Math.Max(0, target.LineY - 1));
                FavoritesDropIndicator.Visibility = Visibility.Visible;
            }
            else
            {
                FavoritesDropIndicator.Visibility = Visibility.Collapsed;
            }
        }

        private void HideFavoriteDropFeedback()
        {
            if (_favoritesDropHighlight != null)
            {
                _favoritesDropHighlight.Background = _transparentBrush;
                _favoritesDropHighlight = null;
            }
            if (FavoritesDropIndicator != null)
                FavoritesDropIndicator.Visibility = Visibility.Collapsed;
        }

        #endregion

        #region Drag & Drop: Folder item targets (drop file onto a folder)

        /// <summary>
        /// 폴더 아이템 위에 드래그 오버 시 AcceptedOperation을 설정하고
        /// 스프링 로디드 타이머를 시작한다.
        /// 자기 자신에 드롭, 소스와 대상 동일 등의 무효 드롭을 방지한다.
        /// </summary>
        private void OnFolderItemDragOver(object sender, DragEventArgs e)
        {
            if (sender is not Grid grid) return;
            FolderViewModel? targetFolder;
            try { targetFolder = grid.DataContext as FolderViewModel; }
            catch (System.Runtime.InteropServices.COMException) { return; }
            if (targetFolder == null) return;
            TrackDragOver(e);

            if (Helpers.ArchivePathHelper.IsArchivePath(targetFolder.Path))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                e.Handled = true;
                return;
            }

            // Check if data contains paths (internal or external app)
            if (!HasDroppableData(e)) return;

            // Explorer-like auto-scroll of the column while hovering a folder near its edge
            // (the item Grid handles DragOver, so the ListView's own handler does not run).
            if (Helpers.ViewDragDropHelper.FindOwningListView(grid) is ListViewBase owner)
                UpdateDragAutoScroll(owner, e.GetPosition(owner));

            // Prevent dropping onto self (check source paths)
            if (Helpers.OutboundFileDragHelper.TryGetSourcePaths(e.DataView, out var srcPaths))
            {
                if (srcPaths.Any(p => p.Equals(targetFolder.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    e.AcceptedOperation = DataPackageOperation.None;
                    e.DragUIOverride.IsCaptionVisible = false;
                    e.DragUIOverride.IsGlyphVisible = false;
                    HideDragTooltip();
                    e.Handled = true;
                    return;
                }
                // Prevent dropping parent into child
                if (srcPaths.Any(p => targetFolder.Path.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase)))
                {
                    e.AcceptedOperation = DataPackageOperation.None;
                    e.DragUIOverride.IsCaptionVisible = false;
                    e.DragUIOverride.IsGlyphVisible = false;
                    HideDragTooltip();
                    e.Handled = true;
                    return;
                }
            }

            var mode = ResolveDragDropMode(e, targetFolder.Path);

            e.AcceptedOperation = ToAcceptedOperation(mode);
            e.DragUIOverride.IsCaptionVisible = false;
            e.DragUIOverride.IsGlyphVisible = false;
            UpdateDragTooltip(GetDragCaption(mode, targetFolder.Name), e, sender as UIElement ?? (UIElement)Content);

            // Visual feedback: highlight background (캐시된 브러시 사용)
            grid.Background = _dragHighlightBrush;

            // Spring-loaded folder: start timer if hovering over a new folder
            if (_springLoadTarget != targetFolder)
            {
                StopSpringLoadTimer();
                _springLoadTarget = targetFolder;
                _springLoadGrid = grid;
                StartSpringLoadTimer();
            }

            e.Handled = true;
        }

        /// <summary>
        /// 폴더 아이템에 드롭 시 파일 작업(복사/이동)을 실행한다.
        /// 스프링 로디드 타이머를 정지하고 드롭 대상 폴더로 파일 작업을 실행한다.
        /// </summary>
        private async void OnFolderItemDrop(object sender, DragEventArgs e)
        {
            if (sender is not Grid grid) return;
            FolderViewModel? targetFolder;
            try { targetFolder = grid.DataContext as FolderViewModel; }
            catch (System.Runtime.InteropServices.COMException) { return; }
            if (targetFolder == null) return;
            if (Helpers.ArchivePathHelper.IsArchivePath(targetFolder.Path))
                return;
            e.Handled = true; // Prevent bubbling BEFORE await (avoid duplicate execution)

            // Reset highlight and cancel spring-load
            grid.Background = _transparentBrush;
            StopSpringLoadTimer();

            await CompleteDropAsync(e, targetFolder.Path);
        }

        /// <summary>
        /// 폴더 아이템에서 드래그 나갈 시 스프링 로디드 타이머를 정지하고 시각적 피드백을 초기화한다.
        /// </summary>
        private void OnFolderItemDragLeave(object sender, DragEventArgs e)
        {
            if (sender is Grid grid)
            {
                grid.Background = _transparentBrush;
            }

            // Cancel spring-loaded timer when leaving the target folder
            FolderViewModel? leavingFolder = null;
            try { if (sender is Grid g) leavingFolder = g.DataContext as FolderViewModel; }
            catch (System.Runtime.InteropServices.COMException) { }
            if (leavingFolder != null && leavingFolder == _springLoadTarget)
            {
                StopSpringLoadTimer();
            }

            HideDragTooltip();
        }

        #endregion

        #region Spring-loaded folders: auto-open folder after drag hover delay

        /// <summary>
        /// 스프링 로디드 타이머를 시작하여 지정된 폴더 위에서 일정 시간 호버 시 자동 열림을 준비한다.
        /// </summary>
        private void StartSpringLoadTimer()
        {
            _springLoadTimer = new DispatcherTimer();
            _springLoadTimer.Interval = TimeSpan.FromMilliseconds(SPRING_LOAD_DELAY_MS);
            _springLoadTimer.Tick += OnSpringLoadTimerTick;
            _springLoadTimer.Start();
        }

        /// <summary>
        /// 스프링 로디드 타이머를 정지하고 관련 상태를 초기화한다.
        /// </summary>
        private void StopSpringLoadTimer()
        {
            if (_springLoadTimer != null)
            {
                _springLoadTimer.Stop();
                _springLoadTimer.Tick -= OnSpringLoadTimerTick;
                _springLoadTimer = null;
            }
            _springLoadTarget = null;
            _springLoadGrid = null;
        }

        /// <summary>
        /// 스프링 로디드 타이머 틱 이벤트.
        /// 드래그 호버 중인 폴더를 자동으로 열어 하위 폴더를 표시한다.
        /// </summary>
        private void OnSpringLoadTimerTick(object? sender, object e)
        {
            var folder = _springLoadTarget;
            StopSpringLoadTimer(); // One-shot: stop and clear state

            if (folder == null) return;

            // Navigate into the folder by selecting it in its parent column
            var explorer = ViewModel.ActiveExplorer;
            if (explorer != null)
            {
                foreach (var col in explorer.Columns)
                {
                    if (col.Children.Contains(folder))
                    {
                        col.SelectedChild = folder;
                        break;
                    }
                }
                Helpers.DebugLogger.Log($"[SpringLoad] Auto-opened folder: {folder.Name}");
            }
        }

        #endregion

        #region Drag & Drop: Column-level targets (drop into current folder)

        /// <summary>
        /// Miller Column 빈 영역에 드래그 오버 시 AcceptedOperation을 설정한다.
        /// 수정키(Shift/Ctrl)에 따라 이동/복사를 결정한다.
        /// </summary>
        private void OnColumnDragOver(object sender, DragEventArgs e)
        {
            if (sender is not ListView listView) return;
            FolderViewModel? folderVm;
            try { folderVm = listView.DataContext as FolderViewModel; }
            catch (System.Runtime.InteropServices.COMException) { return; }
            if (folderVm == null) return;
            TrackDragOver(e);

            if (Helpers.ArchivePathHelper.IsArchivePath(folderVm.Path))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                e.Handled = true;
                return;
            }

            if (!HasDroppableData(e)) return;

            UpdateDragAutoScroll(listView, e.GetPosition(listView));

            // Same-folder check: block Move only when source and target are in the SAME pane.
            // Cross-pane drags (Split View) should always be allowed even if the column shows
            // the same folder path, because the user explicitly intends to move between panes.
            bool isSameFolder = false;
            bool isCrossPane = false;
            if (Helpers.OutboundFileDragHelper.TryGetSourcePaths(e.DataView, out var srcPaths))
            {
                isSameFolder = srcPaths.All(p => System.IO.Path.GetDirectoryName(p)?.Equals(folderVm.Path, StringComparison.OrdinalIgnoreCase) == true);
            }
            if (Helpers.OutboundFileDragHelper.TryGetSourcePane(e.DataView, out var srcPane))
            {
                var targetPane = IsDescendant(RightPaneContainer, sender as DependencyObject) ? "Right" : "Left";
                isCrossPane = srcPane != targetPane;
            }

            var mode = ResolveDragDropMode(e, folderVm.Path);

            // Same-folder Move → block (no-op). Copy/Link in same folder are allowed.
            if (isSameFolder && mode == DragDropMode.Move && !isCrossPane)
            {
                e.AcceptedOperation = DataPackageOperation.None;
                e.DragUIOverride.IsCaptionVisible = false;
                e.DragUIOverride.IsGlyphVisible = false;
                HideDragTooltip();
                e.Handled = true;
                return;
            }

            e.AcceptedOperation = ToAcceptedOperation(mode);
            e.DragUIOverride.IsCaptionVisible = false;
            e.DragUIOverride.IsGlyphVisible = false;
            UpdateDragTooltip(GetDragCaption(mode, folderVm.Name), e, sender as UIElement ?? (UIElement)Content);
            e.Handled = true; // Prevent bubbling to PaneDragOver
        }

        /// <summary>
        /// Miller Column 빈 영역에 드롭 시 파일 작업(복사/이동)을 실행한다.
        /// 대상 경로는 해당 컬럼의 FolderViewModel 경로이다.
        /// </summary>
        private async void OnColumnDrop(object sender, DragEventArgs e)
        {
            if (sender is not ListView listView) return;
            FolderViewModel? folderVm;
            try { folderVm = listView.DataContext as FolderViewModel; }
            catch (System.Runtime.InteropServices.COMException) { return; }
            if (folderVm == null) return;
            if (Helpers.ArchivePathHelper.IsArchivePath(folderVm.Path))
                return;
            e.Handled = true; // Prevent bubbling to OnPaneDrop (duplicate execution)

            await CompleteDropAsync(e, folderVm.Path);
        }

        /// <summary>Miller Column ListView에서 드래그가 벗어날 때: 자동 스크롤 중지, 오버레이 숨김.</summary>
        private void OnColumnDragLeave(object sender, DragEventArgs e)
        {
            _dragAutoScrollActive = false;
            HideDragTooltip();
        }

        #endregion

        #region Drag & Drop: Shared helpers

        /// <summary>
        /// 드롭 이벤트에서 파일 경로 목록을 추출한다.
        /// 내부 Span 드래그(SourcePaths)와 외부 앱 StorageItems를 모두 지원한다.
        /// </summary>
        internal async Task<List<string>> ExtractDropPaths(DragEventArgs e)
        {
            if (Helpers.OutboundFileDragHelper.TryGetSourcePaths(e.DataView, out var srcPaths))
                return srcPaths;

            if (e.DataView.Contains(StandardDataFormats.Text))
            {
                var text = await e.DataView.GetTextAsync();
                if (!string.IsNullOrEmpty(text))
                    return text.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
            }

            // 외부 앱(Windows 탐색기 등)에서 드래그된 StorageItems 처리
            if (e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                var items = await e.DataView.GetStorageItemsAsync();
                return items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
            }

            return new List<string>();
        }

        /// <summary>
        /// 드래그 앤 드롭 작업 유형. Windows 탐색기와 동일한 수정키 규칙을 따른다.
        /// </summary>
        internal enum DragDropMode { Move, Copy, Link }

        /// <summary>
        /// Resolves drag-drop operation based on modifier keys and drive comparison.
        /// Windows Explorer convention:
        ///   Shift = force Move, Ctrl = force Copy, Alt or Ctrl+Shift = create shortcut (Link).
        ///   Default: same drive = Move, different drive = Copy — also for drags that come
        ///   from Explorer (their paths are resolved once per session by TrackDragOver).
        /// </summary>
        internal DragDropMode ResolveDragDropMode(DragEventArgs e, string destFolder)
        {
            // OLE 드래그 모달 루프 중 InputKeyboardSource는 stale 상태를 반환할 수 있으므로
            // GetAsyncKeyState (하드웨어 직접 읽기)를 사용한다.
            var shift = (Helpers.NativeMethods.GetAsyncKeyState(Helpers.NativeMethods.VK_SHIFT) & 0x8000) != 0;
            var ctrl = (Helpers.NativeMethods.GetAsyncKeyState(Helpers.NativeMethods.VK_CONTROL) & 0x8000) != 0;
            var alt = (Helpers.NativeMethods.GetAsyncKeyState(Helpers.NativeMethods.VK_MENU) & 0x8000) != 0;

            // Explicit modifier keys override default behavior
            if (alt || (ctrl && shift)) return DragDropMode.Link;   // Alt / Ctrl+Shift = create shortcut
            if (shift) return DragDropMode.Move;   // Shift = force Move
            if (ctrl) return DragDropMode.Copy;    // Ctrl = force Copy

            // Default: same drive root = Move, different drive = Copy
            // 외부(탐색기)에서 온 드래그는 여기서 제외한다. 판정 근거가 되는 경로가
            // StorageItems를 비동기로 읽어 뒤늦게 채워지고, 드래그 세션 구분도
            // "마지막 DragOver로부터 1500ms"라는 시계 추정뿐이라 같은 드롭이 타이밍에 따라
            // Copy가 되기도 Move가 되기도 한다. Move는 원본을 지우는 동작이라
            // 비결정적이어선 안 된다. 외부 드래그는 종전대로 항상 Copy.
            IReadOnlyList<string>? sources = null;
            if (Helpers.OutboundFileDragHelper.TryGetSourcePaths(e.DataView, out var srcPaths) && srcPaths.Count > 0)
                sources = srcPaths;

            if (sources != null)
            {
                var srcRoot = System.IO.Path.GetPathRoot(sources[0]);
                var destRoot = System.IO.Path.GetPathRoot(destFolder);
                if (!string.IsNullOrEmpty(srcRoot) && !string.IsNullOrEmpty(destRoot)
                    && srcRoot.Equals(destRoot, StringComparison.OrdinalIgnoreCase))
                    return DragDropMode.Move;
            }

            return DragDropMode.Copy; // fallback: Copy
        }

        /// <summary>True when the drag carries files (internal SourcePaths, StorageItems or text paths).</summary>
        private static bool HasDroppableData(DragEventArgs e)
        {
            try
            {
                return Helpers.OutboundFileDragHelper.TryGetSourcePaths(e.DataView, out _)
                    || e.DataView.Contains(StandardDataFormats.StorageItems)
                    || e.DataView.Contains(StandardDataFormats.Text);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Explorer rules for a folder drop target: it must not be one of the dragged items and
        /// must not lie inside a dragged folder.
        /// </summary>
        private static bool IsDropTargetValid(DragEventArgs e, string destFolder)
        {
            if (!Helpers.OutboundFileDragHelper.TryGetSourcePaths(e.DataView, out var srcPaths))
                return true;
            var dest = destFolder.TrimEnd('\\');
            return !srcPaths.Any(p =>
                p.TrimEnd('\\').Equals(dest, StringComparison.OrdinalIgnoreCase) ||
                destFolder.StartsWith(p.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>All dragged items already live in destFolder, so a Move would be a no-op.</summary>
        private static bool IsSameFolderDrop(DragEventArgs e, string destFolder)
        {
            if (!Helpers.OutboundFileDragHelper.TryGetSourcePaths(e.DataView, out var srcPaths) || srcPaths.Count == 0)
                return false;
            var dest = destFolder.TrimEnd('\\');
            return srcPaths.All(p => string.Equals(
                System.IO.Path.GetDirectoryName(p)?.TrimEnd('\\'), dest, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Called from every DragOver handler. Detects a new drag session (gap since the last
        /// DragOver) and keeps the poll timer alive for external drags — modifier changes and
        /// auto-scroll need it.
        /// </summary>
        internal void TrackDragOver(DragEventArgs e)
        {
            long now = Environment.TickCount64;
            bool newSession = now - _lastDragOverTicks > DragSessionGapMs;
            _lastDragOverTicks = now;

            if (newSession)
            {
                _driveDropAvailability.Clear();
                _dragAutoScrollActive = false;
            }

            if (_modifierPollTimer == null)
                StartModifierPollTimer();
        }

        /// <summary>
        /// Explorer-like auto-scroll: while a drag hovers near the top/bottom (or left/right for
        /// horizontally scrolling lists) edge of a list, scroll it one step. DragOver only fires
        /// on pointer movement, so the poll timer keeps nudging the cursor while the zone is active.
        /// </summary>
        internal void UpdateDragAutoScroll(ListViewBase listView, Point pos)
        {
            try
            {
                var sv = GetDragScrollViewer(listView);
                if (sv == null) { _dragAutoScrollActive = false; return; }

                double w = listView.ActualWidth, h = listView.ActualHeight;
                double dx = 0, dy = 0;
                if (sv.ScrollableHeight > 0 && pos.X >= 0 && pos.X <= w)
                {
                    if (pos.Y >= 0 && pos.Y < DragAutoScrollEdge)
                        dy = -DragAutoScrollMaxStep * (1 - pos.Y / DragAutoScrollEdge);
                    else if (pos.Y <= h && pos.Y > h - DragAutoScrollEdge)
                        dy = DragAutoScrollMaxStep * (1 - (h - pos.Y) / DragAutoScrollEdge);
                }
                if (sv.ScrollableWidth > 0 && pos.Y >= 0 && pos.Y <= h)
                {
                    if (pos.X >= 0 && pos.X < DragAutoScrollEdge)
                        dx = -DragAutoScrollMaxStep * (1 - pos.X / DragAutoScrollEdge);
                    else if (pos.X <= w && pos.X > w - DragAutoScrollEdge)
                        dx = DragAutoScrollMaxStep * (1 - (w - pos.X) / DragAutoScrollEdge);
                }

                if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5)
                {
                    _dragAutoScrollActive = false;
                    return;
                }

                double? nx = Math.Abs(dx) >= 0.5 ? Math.Clamp(sv.HorizontalOffset + dx, 0, sv.ScrollableWidth) : null;
                double? ny = Math.Abs(dy) >= 0.5 ? Math.Clamp(sv.VerticalOffset + dy, 0, sv.ScrollableHeight) : null;
                sv.ChangeView(nx, ny, null, true);
                _dragAutoScrollActive = true;
            }
            catch (Exception ex)
            {
                _dragAutoScrollActive = false;
                Helpers.DebugLogger.Log($"[DragDrop] auto-scroll failed: {ex.Message}");
            }
        }

        private ScrollViewer? GetDragScrollViewer(ListViewBase listView)
        {
            if (_dragScrollViewers.TryGetValue(listView, out var cached))
                return cached;
            var sv = VisualTreeHelpers.FindChild<ScrollViewer>(listView);
            if (sv != null)
                _dragScrollViewers.TryAdd(listView, sv);
            return sv;
        }

        /// <summary>
        /// Finishes a drop onto a folder: resolves the operation (modifier keys / same drive),
        /// extracts the dragged paths, shows the Explorer right-button menu when the drag was
        /// started with the right mouse button, and runs the file operation.
        /// Callers set e.Handled before awaiting this.
        /// </summary>
        internal async Task CompleteDropAsync(DragEventArgs e, string destFolder)
        {
            _dragAutoScrollActive = false;
            HideDragTooltip();
            if (string.IsNullOrEmpty(destFolder)) return;

            // Read everything that depends on the live DragEventArgs before the first await.
            var mode = ResolveDragDropMode(e, destFolder);
            bool rightDrag = Helpers.RightButtonDragHelper.IsRightButtonDrag(e.DataView);
            Point menuPos = default;
            if (rightDrag)
            {
                try { menuPos = e.GetPosition(Content as UIElement); } catch { }
            }

            try
            {
                var paths = await ExtractDropPaths(e);
                if (paths.Count == 0) return;

                if (rightDrag)
                {
                    var chosen = await ShowRightDragMenuAsync(mode, menuPos);
                    if (chosen == null)
                    {
                        Helpers.DebugLogger.Log("[DragDrop] right-button drop cancelled");
                        return;
                    }
                    mode = chosen.Value;
                }

                await HandleDropAsync(paths, destFolder, mode);
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[DragDrop] CompleteDropAsync error: {ex.Message}");
            }
        }

        /// <summary>
        /// Explorer's right-button drop menu: Copy here / Move here / Create shortcuts here / Cancel.
        /// The entry a left-button drop would have performed is shown bold.
        /// </summary>
        private async Task<DragDropMode?> ShowRightDragMenuAsync(DragDropMode defaultMode, Point position)
        {
            if (Content is not UIElement root) return null;

            // Let the OLE drop finish before opening a popup.
            await Task.Delay(50);

            var tcs = new TaskCompletionSource<DragDropMode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var flyout = new MenuFlyout();

            MenuFlyoutItem MakeItem(string key, DragDropMode mode)
            {
                var item = new MenuFlyoutItem { Text = _loc.Get(key) };
                if (mode == defaultMode)
                    item.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
                item.Click += (_, _) => tcs.TrySetResult(mode);
                return item;
            }

            flyout.Items.Add(MakeItem("DragMenu_CopyHere", DragDropMode.Copy));
            flyout.Items.Add(MakeItem("DragMenu_MoveHere", DragDropMode.Move));
            flyout.Items.Add(MakeItem("DragMenu_LinkHere", DragDropMode.Link));
            flyout.Items.Add(new MenuFlyoutSeparator());
            var cancel = new MenuFlyoutItem { Text = _loc.Get("Cancel") };
            cancel.Click += (_, _) => tcs.TrySetResult(null);
            flyout.Items.Add(cancel);

            // Closed can fire before the item's Click is dispatched; defer so a Click wins.
            flyout.Closed += (_, _) => DispatcherQueue.TryEnqueue(() => tcs.TrySetResult(null));

            try
            {
                flyout.ShowAt(root, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
                {
                    Position = position,
                    Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft,
                });
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[DragDrop] right-drag menu failed: {ex.Message}");
                return null;
            }

            return await tcs.Task;
        }

        /// <summary>드래그 캡션 문자열 (Move/Copy/Link).</summary>
        private string GetDragCaption(DragDropMode mode, string folderName)
        {
            return mode switch
            {
                DragDropMode.Move => $"{_loc.Get("Move")} → {folderName}",
                DragDropMode.Link => $"{_loc.Get("DragLink") ?? "바로가기 만들기"} → {folderName}",
                _ => $"{_loc.Get("Copy")} → {folderName}",
            };
        }

        /// <summary>DragDropMode → WinUI DataPackageOperation 매핑.</summary>
        private static DataPackageOperation ToAcceptedOperation(DragDropMode mode) => mode switch
        {
            DragDropMode.Move => DataPackageOperation.Move,
            DragDropMode.Link => DataPackageOperation.Link,
            _ => DataPackageOperation.Copy,
        };

        /// <summary>
        /// 커스텀 드래그 오버레이를 초기화하여 루트 Grid에 추가한다.
        /// 항목의 실제 아이콘을 반투명 겹침(stack)으로 표시하여
        /// macOS Finder / Windows Explorer와 유사한 시각 피드백을 제공한다.
        ///
        /// 단일:  [📁]  FolderName       복수:  [📁📄📷] ③  3개 항목
        ///        복사 → TEST                    이동 → TEST
        /// </summary>
        private void EnsureDragOverlay()
        {
            if (_dragOverlay != null) return;

            var iconService = Services.IconService.Current;
            var iconFont = new FontFamily(iconService?.FontFamilyPath ?? "/Assets/Fonts/remixicon.ttf#remixicon");
            int scaleLevel = Helpers.FontScaleService.Instance.Level;
            double fontSize = 12 + scaleLevel;
            double largeIconSize = 26 + scaleLevel;
            double badgeFontSize = Math.Max(9, 10 + scaleLevel);

            _dragOverlayTransform = new TranslateTransform();

            // ── 아이콘 스택: 최대 3개 아이콘을 반투명 겹침으로 표시 ──
            // 레이어 0(뒤) → 1(중간) → 2(앞) 순으로 opacity/offset 증가
            double[][] offsets = { new[] { -5.0, -3.0 }, new[] { 0.0, 0.0 }, new[] { 5.0, 3.0 } };
            double[] opacities = { 0.35, 0.6, 1.0 };

            var iconStackGrid = new Grid();
            for (int i = 0; i < 3; i++)
            {
                _dragOverlayIcons[i] = new TextBlock
                {
                    FontFamily = iconFont,
                    FontSize = largeIconSize,
                    Foreground = GetThemeBrush("SpanTextPrimaryBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Opacity = opacities[i],
                    RenderTransform = new TranslateTransform { X = offsets[i][0], Y = offsets[i][1] },
                    Visibility = Visibility.Collapsed,
                };
                iconStackGrid.Children.Add(_dragOverlayIcons[i]);
            }

            var iconPanel = new Border
            {
                Child = iconStackGrid,
                Background = GetThemeBrush("SpanBgHoverBrush"),
                CornerRadius = new CornerRadius(6),
                Width = 44 + scaleLevel * 2,
                Height = 40 + scaleLevel * 2,
                HorizontalAlignment = HorizontalAlignment.Left,
            };

            // 카운트 뱃지: 아이콘 패널 우하단 오버레이
            _dragOverlayBadgeText = new TextBlock
            {
                FontSize = badgeFontSize,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _dragOverlayBadge = new Border
            {
                Background = GetThemeBrush("SpanAccentBrush"),
                CornerRadius = new CornerRadius(8),
                MinWidth = 18,
                Height = 18,
                Padding = new Thickness(4, 0, 4, 0),
                Child = _dragOverlayBadgeText,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, -4, -4),
                Visibility = Visibility.Collapsed,
            };

            var iconWithBadge = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                Children = { iconPanel, _dragOverlayBadge },
            };

            // ── 텍스트 영역 ──
            _dragOverlayItemText = new TextBlock
            {
                FontSize = fontSize,
                Foreground = GetThemeBrush("SpanTextPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 180,
            };
            _dragOverlayOpText = new TextBlock
            {
                FontSize = Math.Max(10, fontSize - 1),
                Foreground = GetThemeBrush("SpanTextSecondaryBrush"),
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var textStack = new StackPanel
            {
                Spacing = 1,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { _dragOverlayItemText, _dragOverlayOpText },
            };

            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                Children = { iconWithBadge, textStack },
            };

            _dragOverlay = new Border
            {
                Child = content,
                Background = GetThemeBrush("SpanBgLayer2Brush"),
                BorderBrush = GetThemeBrush("SpanBorderControlBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 8, 14, 8),
                RenderTransform = _dragOverlayTransform,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Opacity = 0.96,
            };
            Canvas.SetZIndex(_dragOverlay, 10000);

            if (Content is Grid rootGrid)
            {
                Grid.SetRowSpan(_dragOverlay, 10);
                Grid.SetColumnSpan(_dragOverlay, 10);
                rootGrid.Children.Add(_dragOverlay);
            }
        }

        /// <summary>
        /// 드래그 오버레이를 갱신한다.
        /// 내부 드래그: 항목의 실제 아이콘을 반투명 스택으로 표시 + 파일명/개수 + 뱃지.
        /// 외부 드래그(Explorer→SPAN): 작업 텍스트만 표시.
        /// </summary>
        private void UpdateDragTooltip(string opText, DragEventArgs e, UIElement relativeTo)
        {
            EnsureDragOverlay();

            bool isInternal = _dragItemCount > 0 && IsDragInProgress;

            if (isInternal)
            {
                // 아이콘 스택 구성: 캡처된 아이콘(최대 3개)을 레이어별 할당.
                // 단일 → 레이어2만 (중앙, 풀 opacity)
                // 2개  → 레이어1 + 2
                // 3+개 → 레이어0 + 1 + 2
                int iconCount = _dragItemIcons.Count;
                int startLayer = 3 - iconCount; // 0, 1, or 2

                for (int i = 0; i < 3; i++)
                {
                    if (i >= startLayer && (i - startLayer) < iconCount)
                    {
                        _dragOverlayIcons[i].Text = _dragItemIcons[i - startLayer];
                        _dragOverlayIcons[i].Visibility = Visibility.Visible;
                    }
                    else
                    {
                        _dragOverlayIcons[i].Visibility = Visibility.Collapsed;
                    }
                }

                if (_dragItemCount == 1)
                {
                    _dragOverlayItemText!.Text = _dragItemName;
                    _dragOverlayBadge!.Visibility = Visibility.Collapsed;
                }
                else
                {
                    _dragOverlayItemText!.Text = string.Format(_loc.Get("FolderItemCount"), _dragItemCount);
                    _dragOverlayBadge!.Visibility = Visibility.Visible;
                    _dragOverlayBadgeText!.Text = _dragItemCount.ToString();
                }

                e.DragUIOverride.IsContentVisible = false;
            }
            else
            {
                // 외부 드래그: 아이콘 숨김
                for (int i = 0; i < 3; i++)
                    _dragOverlayIcons[i].Visibility = Visibility.Collapsed;
                _dragOverlayItemText!.Text = "";
                _dragOverlayBadge!.Visibility = Visibility.Collapsed;
            }

            _dragOverlayOpText!.Text = opText;

            var pos = e.GetPosition(Content as UIElement);
            _dragOverlayTransform!.X = pos.X + 16;
            _dragOverlayTransform!.Y = pos.Y + 20;
            _dragOverlay!.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// 드래그 오버레이를 숨긴다. DragLeave/Drop/AcceptedOperation=None 시 호출.
        /// </summary>
        private void HideDragTooltip()
        {
            if (_dragOverlay != null)
                _dragOverlay.Visibility = Visibility.Collapsed;
        }

        /// <summary>
        /// 드래그 중 modifier key(Ctrl/Shift/Alt) 변경을 감지하여 DragOver를 강제 재발생시키는 타이머.
        /// WinUI 3에서 DragOver는 마우스 이동 시에만 발생하고,
        /// OLE 드래그 모달 루프 중에는 DispatcherTimer.Tick이 발생하지 않으므로
        /// System.Threading.Timer(스레드 풀)를 사용하여 독립적으로 폴링한다.
        /// modifier key 변경 감지 시 mouse_event로 1px 미세 이동을 주입하여 DragOver를 트리거.
        /// </summary>
        private void StartModifierPollTimer()
        {
            _lastModifierSnapshot = GetModifierSnapshot();
            if (_modifierPollTimer != null) return;
            _modifierPollTimer = new System.Threading.Timer(
                OnModifierPollTick, null, 50, 50);
        }

        private void StopModifierPollTimer()
        {
            _modifierPollTimer?.Dispose();
            _modifierPollTimer = null;
        }

        private void OnModifierPollTick(object? state)
        {
            // v1.4.15: ThreadPool Timer callback throw → AppDomain unhandled. outer try/catch로 봉인.
            try
            {
                bool internalDrag = IsDragInProgress;
                if (!internalDrag && Environment.TickCount64 - _lastDragOverTicks > ExternalDragIdleMs)
                {
                    // External drag (Explorer → Span) ended or left the window: nothing left to poll.
                    _dragAutoScrollActive = false;
                    StopModifierPollTimer();
                    return;
                }

                var snapshot = GetModifierSnapshot();
                if (snapshot != _lastModifierSnapshot)
                {
                    _lastModifierSnapshot = snapshot;
                    _nudgeCountdown = 3; // 변경 감지 → 3회 연속 nudge로 DragOver 확실히 트리거
                }

                // Auto-scroll keeps running while the pointer rests in the edge zone: each nudge
                // re-fires DragOver, which scrolls one more step.
                if (_dragAutoScrollActive && _nudgeCountdown == 0)
                    _nudgeCountdown = 1;

                if (_nudgeCountdown > 0)
                {
                    _nudgeCountdown--;
                    // SetCursorPos를 동일 좌표로 호출 → 커서 이동 없이 WM_MOUSEMOVE 발생.
                    // Windows는 좌표 변경 여부와 무관하게 항상 WM_MOUSEMOVE를 생성하므로
                    // OLE 드래그 모달 루프에서도 DragOver가 재발생한다.
                    Helpers.NativeMethods.GetCursorPos(out var pt);
                    Helpers.NativeMethods.SetCursorPos(pt.X, pt.Y);
                }
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[ModifierPollTimer] {ex.Message}");
            }
        }

        /// <summary>
        /// Win32 GetAsyncKeyState로 현재 modifier key 상태를 비트마스크로 반환.
        /// 스레드 무관하게 동작하므로 OLE 드래그 모달 루프 중에도 사용 가능.
        /// </summary>
        private static int GetModifierSnapshot()
        {
            int flags = 0;
            if ((Helpers.NativeMethods.GetAsyncKeyState(Helpers.NativeMethods.VK_SHIFT) & 0x8000) != 0) flags |= 1;
            if ((Helpers.NativeMethods.GetAsyncKeyState(Helpers.NativeMethods.VK_CONTROL) & 0x8000) != 0) flags |= 2;
            if ((Helpers.NativeMethods.GetAsyncKeyState(Helpers.NativeMethods.VK_MENU) & 0x8000) != 0) flags |= 4;
            return flags;
        }

        /// <summary>
        /// 드롭 작업을 실제로 실행한다.
        /// 충돌 처리 대화상자 표시, 파일 작업 실행, 대상 컬럼 리로드를 처리한다.
        /// </summary>
        internal async System.Threading.Tasks.Task HandleDropAsync(List<string> sourcePaths, string destFolder, DragDropMode mode)
        {
            // Archive safety: block all drops into archives (read-only)
            if (Helpers.ArchivePathHelper.IsArchivePath(destFolder))
                return;

            // Issue #67: 서버 루트(\\server)는 공유 목록일 뿐 쓸 수 있는 위치가 아니다.
            // 막지 않으면 드롭이 조용히 실패한다.
            if (Helpers.UncPathHelper.IsVirtualRoot(destFolder))
            {
                Helpers.DebugLogger.Log($"[ServerRoot] drop blocked into {destFolder}");
                ViewModel.ShowToast(_loc.Get("Toast_NetworkRootReadOnly"));
                return;
            }

            // Issue #64: 압축 내부에서 꺼내오는 드래그. 항목을 임시 파일로 꺼낸 뒤
            // 실제 경로로 진행한다. 아카이브는 읽기 전용이라 원본을 지울 수 없으므로
            // 이동은 복사로 강등한다 — 여기서 Move를 허용하면 임시 파일만 지워진다.
            if (Services.Archive.ArchiveEntryStaging.ContainsArchiveEntry(sourcePaths))
            {
                sourcePaths = await Services.Archive.ArchiveEntryStaging.MaterializeAsync(sourcePaths);
                if (sourcePaths.Count == 0)
                {
                    Helpers.DebugLogger.Log("[DragDrop] archive entries could not be staged — drop ignored");
                    return;
                }
                mode = DragDropMode.Copy;
            }

            // Early check: if the destination is one of the selected/dragged items, warn and block.
            // e.g., selecting 24 folders and dropping into one of them is almost certainly a mistake.
            if (mode == DragDropMode.Move &&
                sourcePaths.Any(p => p.Equals(destFolder, StringComparison.OrdinalIgnoreCase) ||
                                     destFolder.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase)))
            {
                var destName = System.IO.Path.GetFileName(destFolder);
                var loc = App.Current.Services.GetRequiredService<Services.LocalizationService>();
                ViewModel.ShowError(string.Format(loc.Get("Error_DropIntoSelected"), destName));
                Helpers.DebugLogger.Log($"[DragDrop] BLOCKED: destination '{destFolder}' is one of the selected items");
                return;
            }

            // Validate: don't drop onto itself or into child
            sourcePaths = sourcePaths.Where(p =>
                !p.Equals(destFolder, StringComparison.OrdinalIgnoreCase) &&
                !destFolder.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase)
            ).ToList();

            // Safety net: filter out same-folder Move (items already in destFolder)
            if (mode == DragDropMode.Move)
            {
                sourcePaths = sourcePaths.Where(p =>
                    !string.Equals(System.IO.Path.GetDirectoryName(p), destFolder, StringComparison.OrdinalIgnoreCase)
                ).ToList();
            }

            if (sourcePaths.Count == 0) return;

            // Link mode: create .lnk shortcut files
            if (mode == DragDropMode.Link)
            {
                await CreateShortcutsAsync(sourcePaths, destFolder);
                return;
            }

            var router = App.Current.Services.GetRequiredService<FileSystemRouter>();

            // Pre-check for conflicts (local destinations only)
            var (proceed, resolution) = await CheckFileConflictsAsync(sourcePaths, destFolder, "DragDrop");
            if (!proceed) return;

            bool isMove = mode == DragDropMode.Move;
            IFileOperation op;
            if (isMove)
            {
                var moveOp = new MoveFileOperation(sourcePaths, destFolder, router);
                moveOp.SetConflictResolution(resolution, true);
                op = moveOp;
            }
            else
            {
                var copyOp = new CopyFileOperation(sourcePaths, destFolder, router);
                copyOp.SetConflictResolution(resolution, true);
                op = copyOp;
            }

            // Find which column corresponds to destFolder for targeted refresh.
            // Search ActiveExplorer first, then opposite explorer (split view cross-pane drop).
            // ExecuteFileOperationAsync already calls RefreshOppositeExplorerAsync for split view,
            // so we only need to find targetColumnIndex for the active explorer's refresh.
            int? targetColumnIndex = null;
            ExplorerViewModel? targetExplorer = null;

            if (ViewModel?.ActiveExplorer?.Columns != null)
            {
                for (int i = 0; i < ViewModel.ActiveExplorer.Columns.Count; i++)
                {
                    if (ViewModel.ActiveExplorer.Columns[i].Path.Equals(destFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        targetColumnIndex = i;
                        targetExplorer = ViewModel.ActiveExplorer;
                        break;
                    }
                }
            }

            // If not found in ActiveExplorer, check opposite explorer (cross-pane drop)
            if (targetColumnIndex == null && ViewModel.IsSplitViewEnabled)
            {
                var opposite = ViewModel.ActivePane == Models.ActivePane.Left
                    ? ViewModel.RightExplorer : ViewModel.LeftExplorer;
                if (opposite?.Columns != null)
                {
                    for (int i = 0; i < opposite.Columns.Count; i++)
                    {
                        if (opposite.Columns[i].Path.Equals(destFolder, StringComparison.OrdinalIgnoreCase))
                        {
                            targetColumnIndex = i;
                            targetExplorer = opposite;
                            break;
                        }
                    }
                }
            }

            // Execute file operation — RefreshOppositeExplorerAsync handles split view refresh
            await ViewModel.ExecuteFileOperationAsync(op, targetColumnIndex);

            // If target was in the opposite explorer, also refresh that specific column
            if (targetExplorer != null && targetExplorer != ViewModel.ActiveExplorer)
            {
                await ViewModel.RefreshCurrentFolderAsync(targetColumnIndex, targetExplorer);
            }

            // Move 완료 후 소스 폴더가 포함된 비활성 탭도 리프레시.
            // 활성 탭과 Split View 반대 패널은 이미 위에서 처리되었으므로,
            // 여기서는 다른 탭의 Explorer만 대상으로 한다.
            if (isMove)
            {
                var sourceFolders = sourcePaths
                    .Select(p => System.IO.Path.GetDirectoryName(p))
                    .Where(d => !string.IsNullOrEmpty(d))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)!;

                var activeExplorer = ViewModel.ActiveExplorer;
                foreach (var tab in ViewModel.Tabs)
                {
                    var explorer = tab.Explorer;
                    if (explorer == null || explorer == activeExplorer) continue;
                    // Split View 반대 패널도 이미 처리됨
                    if (ViewModel.IsSplitViewEnabled && explorer == (ViewModel.ActivePane == Models.ActivePane.Left
                        ? ViewModel.RightExplorer : ViewModel.LeftExplorer)) continue;

                    for (int i = 0; i < explorer.Columns.Count; i++)
                    {
                        if (sourceFolders.Contains(explorer.Columns[i].Path))
                        {
                            await ViewModel.RefreshCurrentFolderAsync(i, explorer);
                            break;
                        }
                    }
                }
            }

            Helpers.DebugLogger.Log($"[DragDrop] {(isMove ? "Moved" : "Copied")} {sourcePaths.Count} item(s) to {destFolder}");
        }

        /// <summary>
        /// Alt+드래그: 대상 폴더에 .lnk 바로가기 파일을 생성한다.
        /// Windows Shell IShellLink COM 인터페이스를 사용하여 표준 .lnk 파일 생성.
        /// </summary>
        private async System.Threading.Tasks.Task CreateShortcutsAsync(List<string> sourcePaths, string destFolder)
        {
            int created = 0;
            var errors = new List<string>();

            await System.Threading.Tasks.Task.Run(() =>
            {
                foreach (var srcPath in sourcePaths)
                {
                    try
                    {
                        var name = System.IO.Path.GetFileNameWithoutExtension(srcPath);
                        var lnkPath = System.IO.Path.Combine(destFolder, name + ".lnk");

                        // Avoid overwriting existing shortcuts
                        if (File.Exists(lnkPath))
                        {
                            int suffix = 1;
                            do
                            {
                                lnkPath = System.IO.Path.Combine(destFolder, $"{name} ({suffix}).lnk");
                                suffix++;
                            } while (File.Exists(lnkPath));
                        }

                        Helpers.ShortcutHelper.CreateShortcut(lnkPath, srcPath);
                        created++;
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"{System.IO.Path.GetFileName(srcPath)}: {ex.Message}");
                        Helpers.DebugLogger.Log($"[DragDrop] Shortcut creation failed: {ex.Message}");
                    }
                }
            });

            // Refresh target folder
            int? targetColumnIndex = null;
            if (ViewModel?.ActiveExplorer?.Columns != null)
            {
                for (int i = 0; i < ViewModel.ActiveExplorer.Columns.Count; i++)
                {
                    if (ViewModel.ActiveExplorer.Columns[i].Path.Equals(destFolder, StringComparison.OrdinalIgnoreCase))
                    { targetColumnIndex = i; break; }
                }
            }
            await ViewModel.RefreshCurrentFolderAsync(targetColumnIndex);
            await ViewModel.RefreshCurrentFolderAsync(0,
                ViewModel.ActivePane == Models.ActivePane.Left ? ViewModel.RightExplorer : ViewModel.LeftExplorer);

            if (errors.Count > 0)
                ViewModel.ShowError(string.Join("\n", errors));
            else
                ViewModel.ShowToast(string.Format(_loc.Get("Toast_Completed"),
                    $"{_loc.Get("DragLink") ?? "바로가기"} {created}"));

            Helpers.DebugLogger.Log($"[DragDrop] Created {created} shortcut(s) in {destFolder}");
        }

        #endregion

        #region Drag & Drop: Cross-pane (left <-> right)

        /// <summary>
        /// 좌측/우측 패널 영역에 드래그 오버 시 AcceptedOperation을 설정한다.
        /// 크로스패널 드롭 시 대상 패널의 현재 경로로 드롭 작업을 설정한다.
        /// </summary>
        private void OnPaneDragOver(object sender, DragEventArgs e)
        {
            // Yoink-style: 드래그 중 Shelf 패널 자동 표시
            ShowShelfForDrag();
            TrackDragOver(e);

            if (sender is not FrameworkElement fe) return;

            // Determine source and target panes
            // External drags (Windows Explorer etc.) won't have "SourcePane" property
            bool isInternalDrag = Helpers.OutboundFileDragHelper.TryGetSourcePane(e.DataView, out var sourcePane);

            bool isLeftTarget = fe.Name == "LeftPaneContainer";
            string targetPane = isLeftTarget ? "Left" : "Right";

            var targetExplorer = isLeftTarget ? ViewModel.Explorer : ViewModel.RightExplorer;
            var destFolder = targetExplorer?.CurrentFolder?.Path ?? "";

            if (Helpers.ArchivePathHelper.IsArchivePath(destFolder))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                e.Handled = true;
                return;
            }

            var mode = ResolveDragDropMode(e, destFolder);

            // Same-folder Move → block (items already in destFolder). Copy/Link allowed.
            // Only applies to internal drags — external drops always allowed.
            bool isSameFolder = false;
            if (isInternalDrag && sourcePane == targetPane
                && Helpers.OutboundFileDragHelper.TryGetSourcePaths(e.DataView, out var srcPaths2))
            {
                isSameFolder = srcPaths2.All(p =>
                    System.IO.Path.GetDirectoryName(p)?.Equals(destFolder, StringComparison.OrdinalIgnoreCase) == true);
            }
            if (isSameFolder && mode == DragDropMode.Move)
            {
                e.AcceptedOperation = DataPackageOperation.None;
                e.DragUIOverride.IsCaptionVisible = false;
                e.DragUIOverride.IsGlyphVisible = false;
                HideDragTooltip();
                e.Handled = true;
                return;
            }

            e.AcceptedOperation = ToAcceptedOperation(mode);
            e.DragUIOverride.IsCaptionVisible = false;
            e.DragUIOverride.IsGlyphVisible = false;
            UpdateDragTooltip(GetDragCaption(mode, targetExplorer?.CurrentFolder?.Name ?? ""), e, sender as UIElement ?? (UIElement)Content);

            // Show drop overlay
            var overlay = isLeftTarget ? LeftDropOverlay : RightDropOverlay;
            overlay.Opacity = 0.05;

            e.Handled = true;
        }

        /// <summary>
        /// 좌측/우측 패널 영역에 드롭 시 파일 작업(복사/이동)을 실행한다.
        /// </summary>
        private async void OnPaneDrop(object sender, DragEventArgs e)
        {
            if (sender is not FrameworkElement fe) return;
            HideDragTooltip();

            bool isLeftTarget = fe.Name == "LeftPaneContainer";
            var overlay = isLeftTarget ? LeftDropOverlay : RightDropOverlay;
            overlay.Opacity = 0;

            var targetExplorer = isLeftTarget ? ViewModel.Explorer : ViewModel.RightExplorer;
            var destFolder = targetExplorer?.CurrentFolder?.Path ?? "";
            if (string.IsNullOrEmpty(destFolder)) return;
            if (Helpers.ArchivePathHelper.IsArchivePath(destFolder))
                return;

            // Same-folder Move is a no-op — only for internal drags from the same pane
            // (external drags have no "SourcePane" property).
            bool isInternalDrag = Helpers.OutboundFileDragHelper.TryGetSourcePane(e.DataView, out var sourcePane);
            string targetPane = isLeftTarget ? "Left" : "Right";
            if (isInternalDrag && sourcePane == targetPane
                && ResolveDragDropMode(e, destFolder) == DragDropMode.Move
                && IsSameFolderDrop(e, destFolder))
                return;

            e.Handled = true;
            await CompleteDropAsync(e, destFolder);
        }

        /// <summary>
        /// Miller 컬럼 ScrollViewer 빈 영역 드래그 — Handled 처리하여 PaneDragOver 버블링 차단
        /// (컬럼 뒤 빈 공간에서 DropOverlay가 뜨는 문제 방지).
        /// Explorer: the empty area of a view belongs to the current folder — for Miller columns
        /// that is the last (leaf) column, so drops there go into that folder.
        /// </summary>
        private void OnMillerEmptyAreaDragOver(object sender, DragEventArgs e)
        {
            // 컬럼 ListView가 이미 Handled 한 경우는 여기 안 옴
            TrackDragOver(e);
            e.Handled = true;

            // Shelf 자동 표시는 유지해야 함 (OnPaneDragOver 버블링 차단되므로 여기서 직접 호출)
            ShowShelfForDrag();

            var leaf = GetMillerLeafFolder(sender as DependencyObject);
            if (leaf == null || !HasDroppableData(e))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                HideDragTooltip();
                return;
            }

            bool isRightPane = sender is DependencyObject d && IsDescendant(RightPaneContainer, d);
            HandleViewDragOver(e, leaf.Path, leaf.Name, isRightPane, sender as UIElement ?? (UIElement)Content);
            e.Handled = true;
        }

        private async void OnMillerEmptyAreaDrop(object sender, DragEventArgs e)
        {
            e.Handled = true;
            var leaf = GetMillerLeafFolder(sender as DependencyObject);
            if (leaf == null || Helpers.ArchivePathHelper.IsArchivePath(leaf.Path)) return;
            await CompleteDropAsync(e, leaf.Path);
        }

        /// <summary>Folder shown in the last (leaf) Miller column of the pane that contains the element.</summary>
        private FolderViewModel? GetMillerLeafFolder(DependencyObject? element)
        {
            if (element == null) return null;
            var explorer = IsDescendant(RightPaneContainer, element) ? ViewModel.RightExplorer : ViewModel.Explorer;
            return explorer?.CurrentFolder;
        }

        private void OnMillerEmptyAreaDragLeave(object sender, DragEventArgs e)
        {
            _dragAutoScrollActive = false;
            HideDragTooltip();
            // Shelf 숨김 처리도 여기서 해야 함 (OnPaneDragLeave 버블링 차단)
            TryHideShelfAfterPaneDragLeave();
        }

        /// <summary>
        /// 좌측/우측 패널 영역에서 드래그 나갈 시 시각적 피드백을 초기화한다.
        /// </summary>
        private void OnPaneDragLeave(object sender, DragEventArgs e)
        {
            if (sender is FrameworkElement fe)
            {
                bool isLeftTarget = fe.Name == "LeftPaneContainer";
                var overlay = isLeftTarget ? LeftDropOverlay : RightDropOverlay;
                overlay.Opacity = 0;
            }
            HideDragTooltip();
            // Shelf 위에 커서가 있으면 숨기지 않음 (다음 프레임에서 확인)
            TryHideShelfAfterPaneDragLeave();
        }

        #endregion

        #region Sidebar item hover effects

        /// <summary>
        /// Sidebar item hover effect - show subtle background.
        /// </summary>
        private void OnSidebarItemPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (sender is Grid grid)
            {
                // 테마 변경에도 따라가도록 매번 현재 테마의 브러시를 조회
                grid.Background = GetThemeBrush("SpanBgHoverBrush");
                Helpers.CursorHelper.SetHandCursor(grid);
            }
        }

        /// <summary>
        /// Sidebar item hover exit - remove background.
        /// </summary>
        private void OnSidebarItemPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (sender is Grid grid)
            {
                grid.Background = _transparentBrush;
            }
        }

        /// <summary>
        /// Issue #62: 사이드바 항목 클릭 피드백(눌림 표시).
        /// 드라이브/휴지통 항목은 Grid라 포커스·선택 비주얼이 없어 클릭해도 아무 반응이
        /// 없는 것처럼 보였다. 눌리는 순간 진하게, 떼면 hover 상태로 되돌린다.
        /// </summary>
        private void OnSidebarItemPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (sender is Grid grid)
            {
                grid.Background = GetThemeBrush("SpanBgSelectedBrush");
            }
        }

        /// <summary>포인터를 떼면 hover 상태로 복귀 (커서가 아직 항목 위에 있으므로).</summary>
        private void OnSidebarItemPointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (sender is Grid grid)
            {
                grid.Background = GetThemeBrush("SpanBgHoverBrush");
            }
        }

        private void OnRecycleBinDragOver(object sender, DragEventArgs e)
        {
            TrackDragOver(e);
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
            e.DragUIOverride.Caption = _loc.Get("DragDrop_MoveToRecycleBin");
            e.DragUIOverride.IsGlyphVisible = true;
        }

        #endregion

        #region Drag & Drop: Sidebar drives (Explorer navigation pane style)

        /// <summary>
        /// Drive entry in the sidebar as a drop target: copy/move/link into the drive root,
        /// exactly like dropping onto a drive in Explorer's navigation pane.
        /// </summary>
        private void OnDriveItemDragOver(object sender, DragEventArgs e)
        {
            if (sender is not Grid grid || grid.DataContext is not DriveItem drive) return;
            TrackDragOver(e);
            if (!HasDroppableData(e)) return;

            e.Handled = true;
            e.DragUIOverride.IsCaptionVisible = false;
            e.DragUIOverride.IsGlyphVisible = false;

            var mode = ResolveDragDropMode(e, drive.Path);
            bool blocked = !IsDriveDropAvailable(drive)
                || !IsDropTargetValid(e, drive.Path)
                || (mode == DragDropMode.Move && IsSameFolderDrop(e, drive.Path));
            if (blocked)
            {
                e.AcceptedOperation = DataPackageOperation.None;
                HideDragTooltip();
                return;
            }

            e.AcceptedOperation = ToAcceptedOperation(mode);
            UpdateDragTooltip(GetDragCaption(mode, drive.Name), e, grid);
            grid.Background = GetThemeBrush("SpanBgHoverBrush");
        }

        private async void OnDriveItemDrop(object sender, DragEventArgs e)
        {
            if (sender is not Grid grid || grid.DataContext is not DriveItem drive) return;
            e.Handled = true;
            grid.Background = _transparentBrush;
            if (!IsDriveDropAvailable(drive)) return;
            await CompleteDropAsync(e, drive.Path);
        }

        private void OnDriveItemDragLeave(object sender, DragEventArgs e)
        {
            if (sender is Grid grid)
                grid.Background = _transparentBrush;
            HideDragTooltip();
        }

        /// <summary>Drive root exists and is writable in principle. Cached per drag session.</summary>
        private bool IsDriveDropAvailable(DriveItem drive)
        {
            var path = drive.Path;
            if (string.IsNullOrEmpty(path)) return false;
            if (_driveDropAvailability.TryGetValue(path, out var cached)) return cached;

            bool available;
            try
            {
                available = !Helpers.UncPathHelper.IsVirtualRoot(path)
                    && !Helpers.ArchivePathHelper.IsArchivePath(path)
                    && Directory.Exists(path);
            }
            catch
            {
                available = false;
            }
            _driveDropAvailability[path] = available;
            return available;
        }

        #endregion

        #region Drag & Drop: Address bar breadcrumb segments (Explorer address bar style)

        private void OnAddressBarSegmentDragOver(object? sender, Span.Controls.BreadcrumbDragEventArgs args)
        {
            var e = args.DragArgs;
            var path = args.FullPath;
            TrackDragOver(e);
            if (string.IsNullOrEmpty(path) || !HasDroppableData(e)) return;

            e.Handled = true;
            e.DragUIOverride.IsCaptionVisible = false;
            e.DragUIOverride.IsGlyphVisible = false;

            var mode = ResolveDragDropMode(e, path);
            bool blocked = Helpers.ArchivePathHelper.IsArchivePath(path)
                || Helpers.UncPathHelper.IsVirtualRoot(path)
                || !IsDropTargetValid(e, path)
                || (mode == DragDropMode.Move && IsSameFolderDrop(e, path));
            if (blocked)
            {
                e.AcceptedOperation = DataPackageOperation.None;
                HideDragTooltip();
                return;
            }

            e.AcceptedOperation = ToAcceptedOperation(mode);
            UpdateDragTooltip(GetDragCaption(mode, args.Name), e, args.SourceButton);
            args.SourceButton.Background = GetThemeBrush("SpanBgHoverBrush");
        }

        private async void OnAddressBarSegmentDrop(object? sender, Span.Controls.BreadcrumbDragEventArgs args)
        {
            var e = args.DragArgs;
            args.SourceButton.Background = _transparentBrush;
            if (string.IsNullOrEmpty(args.FullPath)) return;
            e.Handled = true;
            await CompleteDropAsync(e, args.FullPath);
        }

        private void OnAddressBarSegmentDragLeave(object? sender, Span.Controls.BreadcrumbDragEventArgs args)
        {
            args.SourceButton.Background = _transparentBrush;
            HideDragTooltip();
        }

        private async void OnRecycleBinDrop(object sender, DragEventArgs e)
        {
            try
            {
                var paths = await ExtractDropPaths(e);
                if (paths.Count == 0) return;

                var router = App.Current.Services.GetRequiredService<Services.FileSystemRouter>();
                var operation = new Services.FileOperations.DeleteFileOperation(paths, permanent: false, router: router);
                await ViewModel.ExecuteFileOperationAsync(operation);

                _ = ViewModel.RefreshRecycleBinInfoAsync();
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[DragDrop] RecycleBin drop error: {ex.Message}");
            }
        }

        #endregion

        #region Column Resize Grip Handlers (Miller Columns drag-to-resize)

        /// <summary>
        /// 컬럼 리사이즈 그립에 마우스 진입 시 수평 리사이즈 커서를 표시한다.
        /// </summary>
        private void OnColumnResizeGripPointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (sender is Microsoft.UI.Xaml.Shapes.Rectangle rect)
            {
                rect.Fill = _gripHighlightBrush;
                // Set resize cursor via InputSystemCursor (reliable in WinUI 3)
                SetGripCursor(rect, true);
            }
        }

        /// <summary>
        /// 컬럼 리사이즈 그립에서 마우스 나갈 시 기본 커서로 복원한다.
        /// </summary>
        private void OnColumnResizeGripPointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (!_isResizingColumn && sender is Microsoft.UI.Xaml.Shapes.Rectangle rect)
            {
                rect.Fill = _transparentBrush;
                SetGripCursor(rect, false);
            }
        }

        private void OnColumnResizeGripPointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (sender is Microsoft.UI.Xaml.Shapes.Rectangle rect)
            {
                // Walk up to find the parent Grid that has the Width
                var parentGrid = VisualTreeHelper.GetParent(rect) as Grid;
                if (parentGrid == null) return;

                _isResizingColumn = true;
                _resizingColumnGrid = parentGrid;
                _resizeStartX = e.GetCurrentPoint(null).Position.X;
                _resizeStartWidth = parentGrid.Width;

                rect.CapturePointer(e.Pointer);
                e.Handled = true;
            }
        }

        private void OnColumnResizeGripPointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (_isResizingColumn && _resizingColumnGrid != null)
            {
                double currentX = e.GetCurrentPoint(null).Position.X;
                double delta = currentX - _resizeStartX;
                double newWidth = Math.Max(150, _resizeStartWidth + delta);
                newWidth = Math.Min(600, newWidth); // max width cap
                _resizingColumnGrid.Width = newWidth;

                // Ctrl+drag: apply the same width to ALL columns simultaneously
                var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                           .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                if (ctrl)
                {
                    var control = GetActiveMillerColumnsControl();
                    var columns = ViewModel.ActiveExplorer.Columns;
                    for (int i = 0; i < columns.Count; i++)
                    {
                        var container = control.ContainerFromIndex(i) as ContentPresenter;
                        if (container == null) continue;
                        var grid = VisualTreeHelpers.FindChild<Grid>(container);
                        if (grid != null && grid != _resizingColumnGrid)
                        {
                            grid.Width = newWidth;
                        }
                    }
                }

                // Force parent StackPanel and ScrollViewer to recalculate scroll extent
                if (VisualTreeHelper.GetParent(_resizingColumnGrid) is FrameworkElement parent)
                    parent.InvalidateMeasure();

                e.Handled = true;
            }
        }

        private void OnColumnResizeGripPointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_isResizingColumn)
            {
                var grid = _resizingColumnGrid;
                _isResizingColumn = false;
                _resizingColumnGrid = null;

                if (sender is Microsoft.UI.Xaml.Shapes.Rectangle rect)
                {
                    rect.ReleasePointerCapture(e.Pointer);
                    rect.Fill = _transparentBrush;
                    SetGripCursor(rect, false);
                }

                // Final layout pass: invalidate ItemsControl → StackPanel → ScrollViewer
                if (grid != null)
                {
                    var control = GetActiveMillerColumnsControl();
                    control.InvalidateMeasure();
                    control.UpdateLayout();
                    var scrollViewer = GetActiveMillerScrollViewer();
                    scrollViewer.InvalidateMeasure();
                    scrollViewer.UpdateLayout();
                }

                e.Handled = true;
            }
        }

        /// <summary>
        /// Double-click on column resize grip: auto-fit column width to its content.
        /// Measures the widest item name in the column and resizes to fit.
        /// </summary>
        private void OnColumnResizeGripDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            if (sender is not Microsoft.UI.Xaml.Shapes.Rectangle rect) return;

            var parentGrid = VisualTreeHelper.GetParent(rect) as Grid;
            if (parentGrid == null) return;

            // Find the column index by locating this grid in the ItemsControl
            var control = GetActiveMillerColumnsControl();
            var columns = ViewModel.ActiveExplorer.Columns;
            int columnIndex = -1;

            for (int i = 0; i < columns.Count; i++)
            {
                var container = control.ContainerFromIndex(i) as ContentPresenter;
                if (container == null) continue;
                var grid = VisualTreeHelpers.FindChild<Grid>(container);
                if (grid == parentGrid)
                {
                    columnIndex = i;
                    break;
                }
            }

            if (columnIndex < 0 || columnIndex >= columns.Count) return;

            double fittedWidth = MeasureColumnContentWidth(columns[columnIndex]);
            parentGrid.Width = fittedWidth;

            // Check if Ctrl is held: apply to all columns
            var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                       .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            if (ctrl)
            {
                ApplyWidthToAllColumns(fittedWidth);
            }

            // Invalidate layout
            control.InvalidateMeasure();
            control.UpdateLayout();
            var scrollViewer = GetActiveMillerScrollViewer();
            scrollViewer.InvalidateMeasure();
            scrollViewer.UpdateLayout();

            e.Handled = true;
        }

        /// <summary>
        /// Measure the ideal width for a column based on its content.
        /// Estimates text width from item display names plus icon/padding/chevron.
        /// Returns clamped width between 120 and 600 pixels.
        /// </summary>
        private double MeasureColumnContentWidth(FolderViewModel column)
        {
            const double iconWidth = 16;
            const double iconMargin = 12;
            const double itemPadding = 12 * 2;   // left + right padding on item grid
            const double chevronWidth = 14;       // chevron icon + opacity area
            const double countBadgeExtra = 30;    // child count text badge
            const double gripWidth = 4;           // resize grip
            const double scrollBarBuffer = 8;     // scrollbar safety margin
            const double minWidth = 120;
            const double maxWidth = 600;

            double maxItemWidth = 0;

            foreach (var child in column.Children)
            {
                string displayName = child.DisplayName;
                // Measure text using a TextBlock for accurate font metrics
                double textWidth = MeasureTextWidth(displayName, 14); // default font size 14

                double itemWidth = itemPadding + iconWidth + iconMargin + textWidth;

                // Folders have count badge + chevron
                if (child is FolderViewModel folderChild)
                {
                    itemWidth += countBadgeExtra + chevronWidth;
                }

                if (itemWidth > maxItemWidth)
                    maxItemWidth = itemWidth;
            }

            // Add grip width and buffer
            double totalWidth = maxItemWidth + gripWidth + scrollBarBuffer;

            return Math.Clamp(totalWidth, minWidth, maxWidth);
        }

        /// <summary>
        /// Measure the pixel width of a string using WinUI text rendering.
        /// 단일 TextBlock을 재사용하여 14K 아이템 폴더에서 대량 할당 방지.
        /// </summary>
        [ThreadStatic]
        private static TextBlock? _measureTextBlock;

        private static double MeasureTextWidth(string text, double fontSize)
        {
            if (string.IsNullOrEmpty(text)) return 0;

            var tb = _measureTextBlock ??= new TextBlock { TextWrapping = TextWrapping.NoWrap };
            tb.Text = text;
            tb.FontSize = fontSize;
            tb.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            return tb.DesiredSize.Width;
        }

        /// <summary>
        /// Apply a given width to all column grids in the active Miller Columns control.
        /// Used by Ctrl+drag and Ctrl+Shift+= shortcut.
        /// </summary>
        private void ApplyWidthToAllColumns(double width)
        {
            width = Math.Clamp(width, 150, 600);

            var control = GetActiveMillerColumnsControl();
            var columns = ViewModel.ActiveExplorer.Columns;

            for (int i = 0; i < columns.Count; i++)
            {
                var container = control.ContainerFromIndex(i) as ContentPresenter;
                if (container == null) continue;
                var grid = VisualTreeHelpers.FindChild<Grid>(container);
                if (grid != null)
                {
                    grid.Width = width;
                }
            }

            // Invalidate layout
            if (VisualTreeHelper.GetParent(control) is FrameworkElement parent)
                parent.InvalidateMeasure();
        }

        /// <summary>
        /// Auto-fit all column widths to their individual content.
        /// Each column gets its own optimal width based on the widest item it contains.
        /// </summary>
        private void AutoFitAllColumns()
        {
            var control = GetActiveMillerColumnsControl();
            var columns = ViewModel.ActiveExplorer.Columns;

            for (int i = 0; i < columns.Count; i++)
            {
                double fittedWidth = MeasureColumnContentWidth(columns[i]);
                var container = control.ContainerFromIndex(i) as ContentPresenter;
                if (container == null) continue;
                var grid = VisualTreeHelpers.FindChild<Grid>(container);
                if (grid != null)
                {
                    grid.Width = fittedWidth;
                }
            }

            // Invalidate layout
            control.InvalidateMeasure();
            control.UpdateLayout();
            var scrollViewer = GetActiveMillerScrollViewer();
            scrollViewer.InvalidateMeasure();
            scrollViewer.UpdateLayout();
        }

        /// <summary>
        /// Set cursor on resize grip element using WinUI 3 ProtectedCursor (via reflection).
        /// This is more reliable than Win32 SetCursor which gets overridden by WinUI message loop.
        /// </summary>
        private static void SetGripCursor(UIElement element, bool resize)
        {
            try
            {
                var cursor = resize
                    ? Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast)
                    : Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Arrow);
                // ProtectedCursor is protected; use reflection to bypass
                typeof(UIElement).GetProperty("ProtectedCursor",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                    ?.SetValue(element, cursor);
            }
            catch
            {
                // Fallback: ignore on older platforms
            }
        }

        #endregion

        #region View Drag & Drop Support (Details/List/Icon)

        /// <summary>
        /// Details/List/Icon 뷰에서 드래그 시작을 MainWindow에 알린다.
        /// IsDragInProgress 플래그, 수정키 폴링 타이머, 오버레이 정보를 설정한다.
        /// </summary>
        public void NotifyViewDragStarted(DragItemsStartingEventArgs e)
        {
            NotifyViewDragStarted(e.Items.OfType<ViewModels.FileSystemViewModel>().ToList());
        }

        /// <summary>Same as above for drags the views start themselves (right mouse button).</summary>
        public void NotifyViewDragStarted(IReadOnlyList<ViewModels.FileSystemViewModel> items)
        {
            if (items.Count == 0) return;

            BeginOutboundFileDrag();
            CaptureDragOverlayInfo(items, useIconService: true);
        }

        /// <summary>
        /// Details/List/Icon 뷰에서 드래그 완료를 MainWindow에 알린다.
        /// </summary>
        public void NotifyViewDragCompleted()
        {
            EndOutboundFileDrag();
        }

        /// <summary>
        /// Details/List/Icon 뷰의 현재 폴더 영역에 DragOver 시 호출.
        /// Miller Column의 OnColumnDragOver와 동일한 로직을 수행한다.
        /// </summary>
        public void HandleViewDragOver(DragEventArgs e, string destFolderPath, string destFolderName, bool isRightPane, UIElement sender)
        {
            if (string.IsNullOrEmpty(destFolderPath)) return;
            TrackDragOver(e);
            if (Helpers.ArchivePathHelper.IsArchivePath(destFolderPath))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                e.Handled = true;
                return;
            }

            if (!HasDroppableData(e)) return;

            if (sender is ListViewBase listView)
                UpdateDragAutoScroll(listView, e.GetPosition(listView));

            bool isSameFolder = false;
            bool isCrossPane = false;
            if (Helpers.OutboundFileDragHelper.TryGetSourcePaths(e.DataView, out var srcPaths))
                isSameFolder = srcPaths.All(p => System.IO.Path.GetDirectoryName(p)?.Equals(destFolderPath, StringComparison.OrdinalIgnoreCase) == true);
            if (Helpers.OutboundFileDragHelper.TryGetSourcePane(e.DataView, out var srcPane))
                isCrossPane = srcPane != (isRightPane ? "Right" : "Left");

            var mode = ResolveDragDropMode(e, destFolderPath);
            if (isSameFolder && mode == DragDropMode.Move && !isCrossPane)
            {
                e.AcceptedOperation = DataPackageOperation.None;
                e.DragUIOverride.IsCaptionVisible = false;
                e.DragUIOverride.IsGlyphVisible = false;
                HideDragTooltip();
                e.Handled = true;
                return;
            }

            e.AcceptedOperation = ToAcceptedOperation(mode);
            e.DragUIOverride.IsCaptionVisible = false;
            e.DragUIOverride.IsGlyphVisible = false;
            UpdateDragTooltip(GetDragCaption(mode, destFolderName), e, sender);
            e.Handled = true;
        }

        /// <summary>
        /// Details/List/Icon 뷰의 현재 폴더 영역에 Drop 시 호출.
        /// </summary>
        public Task HandleViewDropAsync(DragEventArgs e, string destFolderPath)
            => CompleteDropAsync(e, destFolderPath);

        /// <summary>
        /// Details/List/Icon 뷰에서 DragLeave 시 호출.
        /// </summary>
        public void HandleViewDragLeave()
        {
            _dragAutoScrollActive = false;
            HideDragTooltip();
        }

        /// <summary>
        /// Details/List/Icon 뷰의 폴더 항목에 DragOver 시 호출.
        /// 해당 폴더로의 드롭을 허용하며, 하이라이트와 툴팁을 표시한다.
        /// </summary>
        public void HandleViewFolderItemDragOver(DragEventArgs e, ViewModels.FolderViewModel folderVm, bool isRightPane, Grid grid)
        {
            TrackDragOver(e);
            if (Helpers.ArchivePathHelper.IsArchivePath(folderVm.Path))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                e.Handled = true;
                return;
            }

            if (!HasDroppableData(e)) return;

            if (Helpers.ViewDragDropHelper.FindOwningListView(grid) is ListViewBase owner)
                UpdateDragAutoScroll(owner, e.GetPosition(owner));

            // Self-drop check: 대상 폴더 자체를 대상으로 드롭 차단
            if (Helpers.OutboundFileDragHelper.TryGetSourcePaths(e.DataView, out var srcPaths))
            {
                if (srcPaths.Any(p => p.Equals(folderVm.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    e.AcceptedOperation = DataPackageOperation.None;
                    e.Handled = true;
                    return;
                }
                // Parent-into-child check: 부모를 자식 폴더로 이동 차단
                if (srcPaths.Any(p => folderVm.Path.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase)))
                {
                    e.AcceptedOperation = DataPackageOperation.None;
                    e.Handled = true;
                    return;
                }
            }

            var mode = ResolveDragDropMode(e, folderVm.Path);
            e.AcceptedOperation = ToAcceptedOperation(mode);
            e.DragUIOverride.IsCaptionVisible = false;
            e.DragUIOverride.IsGlyphVisible = false;
            UpdateDragTooltip(GetDragCaption(mode, folderVm.Name), e, grid);

            // Visual highlight
            grid.Background = _dragHighlightBrush;

            e.Handled = true;
        }

        /// <summary>
        /// Details/List/Icon 뷰의 폴더 항목에 Drop 시 호출.
        /// </summary>
        public Task HandleViewFolderItemDropAsync(DragEventArgs e, ViewModels.FolderViewModel folderVm, Grid grid)
        {
            grid.Background = _transparentBrush;
            return CompleteDropAsync(e, folderVm.Path);
        }

        /// <summary>
        /// Details/List/Icon 뷰의 폴더 항목에서 DragLeave 시 호출.
        /// </summary>
        public void HandleViewFolderItemDragLeave(Grid grid)
        {
            grid.Background = _transparentBrush;
            HideDragTooltip();
        }

        #endregion
    }
}
