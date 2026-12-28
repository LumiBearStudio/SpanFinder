using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Span.Helpers;
using Span.Services;
using Span.ViewModels;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Windows.Storage;

namespace Span.Views
{
    /// <summary>
    /// Details 뷰 모드 UserControl.
    /// 파일/폴더를 컬럼 헤더(이름, 날짜, 유형, 크기, Git 상태) 기반의 리스트로 표시한다.
    /// GridSplitter 컬럼 리사이즈, 정렬, 그룹화, 필터링, 인라인 이름 변경,
    /// 러버 밴드 선택, 밀도 설정, 컬럼 표시/숨기기 기능을 포함한다.
    /// </summary>
    public sealed partial class DetailsModeView : UserControl
    {
        public ContextMenuService? ContextMenuService { get; set; }
        public IContextMenuHost? ContextMenuHost { get; set; }
        public IntPtr OwnerHwnd { get; set; }
        public bool IsRightPane { get; set; }

        /// <summary>
        /// 외부(MainWindow)에서 rename TextBox 포커스를 위해 컨테이너에 접근할 수 있도록 노출.
        /// </summary>
        internal Microsoft.UI.Xaml.Controls.ListViewBase ItemsHost => DetailsListView;

        /// <summary>
        /// true면 Loaded에서 auto-resolve 건너뜀 (코드에서 ViewModel을 직접 설정한 인스턴스).
        /// XAML 정의 인스턴스(첫 번째 탭)는 false (기본값) → 기존 동작 유지.
        /// </summary>
        public bool IsManualViewModel { get; set; }

        private ExplorerViewModel? _viewModel;

        /// <summary>hit-test 기반 D&amp;D에서 마지막으로 하이라이트된 Grid 추적</summary>
        private Grid? _lastHighlightedGrid;

        /// <summary>
        /// true로 설정하면 ViewModel 할당 시 SortItems를 건너뛴다 (탭 전환 최적화).
        /// 이미 정렬된 데이터를 불필요하게 Clear+Add하는 O(N) 작업 방지.
        /// </summary>
        public bool SuppressSortOnAssign { get; set; }

        public ExplorerViewModel? ViewModel
        {
            get => _viewModel;
            set
            {
                _viewModel = value;
                RootGrid.DataContext = _viewModel;
                _groupRefresher.Attach(_viewModel);

                if (_viewModel != null && _isLoaded && !SuppressSortOnAssign)
                {
                    ApplyCurrentView();
                }
                SuppressSortOnAssign = false;
            }
        }

        private string _currentSortBy = "Name";
        private bool _isAscending = true;
        private bool _isLoaded = false;
        private ApplicationDataContainer? _localSettings;
        private SettingsService? _settings;

        // 컬럼 너비 동기화 디바운스 — GridSplitter 드래그 시 인접 컬럼 콜백이
        // 순차 발생하여 중간 상태가 렌더링되는 것을 방지
        private bool _columnWidthUpdatePending = false;

        // Current column widths (read from header ColumnDefinitions)
        private double _locationColumnWidth = 0;
        private double _dateColumnWidth = 200;
        private double _typeColumnWidth = 150;
        private double _sizeColumnWidth = 100;
        private double _gitColumnWidth = 50;

        // GridSplitter 열 너비는 GetHeaderColumnOffset()에서 직접 읽으므로 캐시 불필요

        // Callback tokens for ColumnDefinition.WidthProperty change tracking
        private long _locationCallbackToken;
        private long _dateCallbackToken;
        private long _typeCallbackToken;
        private long _sizeCallbackToken;
        private long _gitCallbackToken;
        private long _splitter1aCallbackToken;
        private long _splitter1bCallbackToken;
        private long _splitter2CallbackToken;
        private long _splitter3CallbackToken;
        private long _splitter4CallbackToken;

        // Guard against double cleanup (Cleanup() from OnClosed + OnUnloaded from visual tree teardown)
        private bool _isCleanedUp = false;

        // Rubber-band selection
        private Helpers.RubberBandSelectionHelper? _rubberBandHelper;
        private Helpers.RightButtonDragHelper? _rightDragHelper;
        private bool _isSyncingSelection;

        // ── Feature #29: Group By ──
        private string _currentGroupBy = "None";
        // 사용자가 고른 그룹화. 다운로드 폴더의 자동 날짜 그룹은 저장하지 않으려고 따로 둔다.
        private string _userGroupBy = "None";
        private readonly Helpers.GroupedItemsRefresher _groupRefresher;

        // ── Feature #30: Column Visibility ──
        private bool _dateColumnVisible = true;
        private bool _typeColumnVisible = true;
        private bool _sizeColumnVisible = true;
        private bool _gitColumnVisible = true;
        private GridLength _savedDateWidth = new GridLength(200);
        private GridLength _savedTypeWidth = new GridLength(150);
        private GridLength _savedSizeWidth = new GridLength(100);
        private GridLength _savedGitWidth = new GridLength(50);

        // ── Feature #31: Column Filters ──
        private string _nameFilter = string.Empty;
        private string _dateFilter = string.Empty; // "Today", "ThisWeek", "ThisMonth", "ThisYear", "Older", or ""
        private string _typeFilter = string.Empty;
        private string _sizeFilter = string.Empty; // "Empty", "Tiny", "Small", "Medium", "Large", "Huge", or ""

        private LocalizationService? _loc;

        public DetailsModeView()
        {
            try
            {
                _localSettings = ApplicationData.Current.LocalSettings;
            }
            catch
            {
                // LocalSettings corrupted/unavailable — sort/column settings won't persist but app won't crash
            }

            this.InitializeComponent();
            _groupRefresher = new Helpers.GroupedItemsRefresher(
                DetailsListView,
                () => _currentGroupBy != "None" && !string.IsNullOrEmpty(_currentGroupBy),
                ApplyFiltersAndGrouping,
                val => _isSyncingSelection = val);

            this.Loaded += (s, e) =>
            {
                _isLoaded = true;
                _isCleanedUp = false; // Allow cleanup on next Unloaded

                if (!IsManualViewModel)
                {
                    // Get ViewModel from MainWindow's DataContext (XAML 정의 인스턴스용)
                    if (this.XamlRoot?.Content is FrameworkElement root &&
                        root.DataContext is MainViewModel mainVm)
                    {
                        ViewModel = IsRightPane ? mainVm.RightExplorer : mainVm.Explorer;
                    }
                }
                else if (_viewModel != null)
                {
                    // Per-tab panel: ViewModel was set before Loaded (_isLoaded was false),
                    // so ApplyCurrentView() was skipped in the setter. Trigger it now.
                    ApplyCurrentView();
                }

                // Apply ShowCheckboxes setting
                try
                {
                    _settings = App.Current.Services.GetService(typeof(SettingsService)) as SettingsService;
                    if (_settings != null)
                    {
                        ApplyCheckboxMode(_settings.ShowCheckboxes);
                        _settings.SettingChanged += OnSettingChanged;
                    }
                }
                catch (Exception ex) { Helpers.DebugLogger.Log($"[DetailsModeView] Settings init error: {ex.Message}"); }

                try
                {
                    _loc = App.Current.Services.GetService(typeof(LocalizationService)) as LocalizationService;
                    LocalizeUI();
                    if (_loc != null) _loc.LanguageChanged += LocalizeUI;
                }
                catch (Exception ex) { Helpers.DebugLogger.Log($"[DetailsModeView] Localization init error: {ex.Message}"); }

                // Ctrl+Wheel view mode cycling is handled globally by MainWindow.OnGlobalPointerWheelChanged

                // Restore sort settings
                RestoreSortSettings();

                // Restore column visibility
                RestoreColumnVisibility();

                // Git 컬럼: 초기 숨김 (TriggerGitStateLoad에서 Git 레포 감지 시 자동 표시)
                ToggleColumnVisibility("Git", false);

                // Subscribe to ColumnDefinition.Width changes via RegisterPropertyChangedCallback.
                // CRITICAL: HeaderGrid.SizeChanged does NOT fire when GridSplitter rearranges
                // internal columns — the Grid's total size stays the same. We must watch
                // each ColumnDefinition individually.
                _locationCallbackToken = LocationColumnDef.RegisterPropertyChangedCallback(
                    ColumnDefinition.WidthProperty, OnColumnWidthChanged);
                _dateCallbackToken = DateColumnDef.RegisterPropertyChangedCallback(
                    ColumnDefinition.WidthProperty, OnColumnWidthChanged);
                _typeCallbackToken = TypeColumnDef.RegisterPropertyChangedCallback(
                    ColumnDefinition.WidthProperty, OnColumnWidthChanged);
                _sizeCallbackToken = SizeColumnDef.RegisterPropertyChangedCallback(
                    ColumnDefinition.WidthProperty, OnColumnWidthChanged);
                _gitCallbackToken = GitColumnDef.RegisterPropertyChangedCallback(
                    ColumnDefinition.WidthProperty, OnColumnWidthChanged);

                // GridSplitter 열도 콜백 등록 — splitter 실제 너비를 데이터 행에 동기화
                _splitter1aCallbackToken = Splitter1aColDef.RegisterPropertyChangedCallback(
                    ColumnDefinition.WidthProperty, OnColumnWidthChanged);
                _splitter1bCallbackToken = Splitter1bColDef.RegisterPropertyChangedCallback(
                    ColumnDefinition.WidthProperty, OnColumnWidthChanged);
                _splitter2CallbackToken = Splitter2ColDef.RegisterPropertyChangedCallback(
                    ColumnDefinition.WidthProperty, OnColumnWidthChanged);
                _splitter3CallbackToken = Splitter3ColDef.RegisterPropertyChangedCallback(
                    ColumnDefinition.WidthProperty, OnColumnWidthChanged);
                _splitter4CallbackToken = Splitter4ColDef.RegisterPropertyChangedCallback(
                    ColumnDefinition.WidthProperty, OnColumnWidthChanged);

                // 초기 동기화: HeaderGrid의 첫 SizeChanged에서 실행.
                // Loaded/Low dispatch 시점에는 XamlRoot.RasterizationScale이 아직
                // 미설정일 수 있어 SnapToPixel 결과가 달라짐.
                // SizeChanged는 layout + DPI 모두 확정된 후 발생.
                void OnHeaderFirstSize(object s, SizeChangedEventArgs ev)
                {
                    HeaderGrid.SizeChanged -= OnHeaderFirstSize;
                    if (_isCleanedUp) return;
                    OnColumnWidthChanged(this, ColumnDefinition.WidthProperty);
                }
                HeaderGrid.SizeChanged += OnHeaderFirstSize;
            };

            this.Unloaded += OnUnloaded;
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_loc != null) _loc.LanguageChanged -= LocalizeUI;

                // Save sort settings (always, even if already cleaned up)
                SaveSortSettings();

                // Skip if Cleanup() was already called from MainWindow.OnClosed
                if (_isCleanedUp) return;

                PerformCleanup();
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[DetailsModeView.OnUnloaded] Error: {ex.Message}");
            }
        }

        #region Localization

        private void LocalizeUI()
        {
            if (_loc == null) return;
            NameHeaderButton.Content = _loc.Get("Name");
            DateHeaderButton.Content = _loc.Get("DateModified");
            TypeHeaderButton.Content = _loc.Get("Type");
            SizeHeaderButton.Content = _loc.Get("Size");
            GitHeaderButton.Content = _loc.Get("ColumnGit");
            // 필터 버튼 제거됨 — 검색 기능으로 대체
        }

        #endregion

        #region Column Width Synchronization

        /// <summary>
        /// Fired when any of the 3 resizable ColumnDefinitions change Width
        /// (via GridSplitter drag or window resize).
        ///
        /// WinUI 3 bugs that forced this approach:
        /// 1. ColumnDefinition.Width binding in DataTemplate doesn't respond
        ///    to INotifyPropertyChanged (Microsoft Issue #10300).
        /// 2. Grid.SizeChanged does NOT fire when GridSplitter rearranges
        ///    internal columns (total Grid size stays the same).
        ///
        /// Solution: RegisterPropertyChangedCallback on each ColumnDefinition,
        /// then set Border.Width directly on each cell element.
        /// </summary>
        private void OnColumnWidthChanged(DependencyObject sender, DependencyProperty dp)
        {
            // ActualWidth가 0이면 layout 미완료 → 기존값 유지
            if (DateColumnDef.ActualWidth > 0) _dateColumnWidth = DateColumnDef.ActualWidth;
            if (TypeColumnDef.ActualWidth > 0) _typeColumnWidth = TypeColumnDef.ActualWidth;
            if (SizeColumnDef.ActualWidth > 0) _sizeColumnWidth = SizeColumnDef.ActualWidth;
            if (GitColumnDef.ActualWidth > 0) _gitColumnWidth = GitColumnDef.ActualWidth;
            _locationColumnWidth = LocationColumnDef.ActualWidth;

            // 각 셀의 총 너비(splitter 포함) 재계산
            RecalcCellTotalWidths();

            // 디바운스: GridSplitter 드래그 시 인접 컬럼 콜백이 순차 발생하므로
            // 모든 컬럼 변경이 완료된 후 한 번만 데이터 행을 업데이트
            if (!_columnWidthUpdatePending)
            {
                _columnWidthUpdatePending = true;
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
                {
                    _columnWidthUpdatePending = false;
                    if (_isCleanedUp) return;
                    UpdateAllVisibleContainerWidths();
                });
            }
        }

        /// <summary>
        /// Called when ListView containers are created or recycled.
        /// Sets cell widths to match current header column widths.
        /// This handles virtualization: newly realized containers get correct widths.
        /// </summary>
        private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            // 긴급 임시 가드: STATUS_STOWED_EXCEPTION 차단 (별도 작업으로 근본 원인 추적)
            try
            {
                if (args.InRecycleQueue)
                {
                    // 재활용 큐: 화면 밖 아이템의 썸네일 해제 (메모리 절약)
                    if (args.Item is ViewModels.FileViewModel recycledFile)
                    {
                        try { recycledFile.UnloadThumbnail(); }
                        catch (Exception ex) { Helpers.DebugLogger.Log($"[Details.CCC] UnloadThumbnail failed: {ex.Message}"); }
                    }
                    return;
                }

                if (args.ItemContainer?.ContentTemplateRoot is Grid grid)
                {
                    ApplyCellWidths(grid);
                    grid.Height = _densityRowHeight;
                }

                if (args.Item is ViewModels.FolderViewModel folderVm)
                {
                    folderVm.RequestFolderSizeCalculation();
                }

                if (args.Item is ViewModels.FileViewModel fileVm && fileVm.IsThumbnailSupported && !fileVm.HasThumbnail)
                {
                    _ = fileVm.LoadThumbnailAsync();
                }

                if (args.Item is ViewModels.FileSystemViewModel fsVm)
                {
                    var currentFolder = _viewModel?.CurrentFolder;
                    try
                    {
                        if (_gitColumnVisible)
                            currentFolder?.InjectGitStateIfNeeded(fsVm);
                        currentFolder?.InjectCloudStateIfNeeded(fsVm);
                        currentFolder?.InjectTagIfNeeded(fsVm);
                    }
                    catch (Exception ex) { Helpers.DebugLogger.Log($"[Details.CCC] Inject failed: {ex.Message}"); }
                }
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[Details.CCC] Outer guard caught: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// 헤더 컬럼의 누적 시작 위치(오프셋)를 계산.
        /// 개별 splitter 너비를 합산하지 않고, 헤더의 ColumnDefinition 배열에서
        /// 각 데이터 컬럼의 시작 X를 직접 계산하여 정확한 정렬 보장.
        /// </summary>
        private double GetHeaderColumnOffset(int headerColIndex)
        {
            try
            {
                double offset = 0;
                var colDefs = HeaderGrid.ColumnDefinitions;
                for (int i = 0; i < headerColIndex && i < colDefs.Count; i++)
                {
                    offset += colDefs[i].ActualWidth;
                }
                return offset;
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[Details] GetHeaderColumnOffset error: {ex.Message}");
                return 0;
            }
        }

        /// <summary>
        /// 헤더 컬럼 시작 X에서 Name 끝 X를 빼 셀의 총 너비(splitter 포함)를 계산.
        /// 이 값은 OnColumnWidthChanged에서 캐시됨 (measure pass 중 호출 불가이므로).
        /// </summary>
        private double _dateCellTotalWidth = 200;
        private double _typeCellTotalWidth = 150;
        private double _sizeCellTotalWidth = 100;
        private double _gitCellTotalWidth = 50;
        private double _locationCellTotalWidth = 0;

        private void RecalcCellTotalWidths()
        {
            try
            {
                var colDefs = HeaderGrid.ColumnDefinitions;
                if (colDefs.Count < 12) return;

                // Name 끝 X = col0 + col1
                double nameEndX = colDefs[0].ActualWidth + colDefs[1].ActualWidth;
                if (nameEndX <= 0) return;

                // 각 데이터 셀의 총 너비 = (헤더 컬럼 시작 X ~ 다음 데이터 컬럼 시작 X)
                // Location (col 3): col2(splitter1a) + col3(location)
                double locEnd = nameEndX;
                for (int i = 2; i <= 3; i++) locEnd += colDefs[i].ActualWidth;
                _locationCellTotalWidth = _locationColumnWidth > 0 ? (locEnd - nameEndX) : 0;

                // Date (col 5): col2+3+4까지 = splitter1a + location + splitter1b + Date자체 아닌,
                // 시작X=col5 시작, 너비=col4(splitter1b포함) ~ col5 끝
                // 간단히: 전체 헤더 offset 차이로 계산
                double dateStartX = 0; for (int i = 0; i < 5; i++) dateStartX += colDefs[i].ActualWidth;
                double dateEndX = dateStartX + colDefs[5].ActualWidth;
                _dateCellTotalWidth = _dateColumnVisible ? (dateEndX - nameEndX - _locationCellTotalWidth) : 0;

                double typeStartX = 0; for (int i = 0; i < 7; i++) typeStartX += colDefs[i].ActualWidth;
                double typeEndX = typeStartX + colDefs[7].ActualWidth;
                _typeCellTotalWidth = _typeColumnVisible ? (typeEndX - dateEndX) : 0;

                double sizeStartX = 0; for (int i = 0; i < 9; i++) sizeStartX += colDefs[i].ActualWidth;
                double sizeEndX = sizeStartX + colDefs[9].ActualWidth;
                _sizeCellTotalWidth = _sizeColumnVisible ? (sizeEndX - typeEndX) : 0;

                double gitStartX = 0; for (int i = 0; i < 11; i++) gitStartX += colDefs[i].ActualWidth;
                double gitEndX = gitStartX + colDefs[11].ActualWidth;
                _gitCellTotalWidth = _gitColumnVisible ? (gitEndX - sizeEndX) : 0;
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[Details] RecalcCellTotalWidths error: {ex.Message}");
            }
        }

        /// <summary>
        /// Apply current column widths to a single item Grid's cell Borders.
        /// Border.Width만 설정 (Margin 없음) → ContainerContentChanging(measure pass) 중에도 안전.
        /// 각 셀의 Width는 splitter 간격을 포함한 총 너비.
        /// 셀 내부 TextBlock Padding으로 텍스트 시작 위치를 조정.
        /// </summary>
        private void ApplyCellWidths(Grid grid)
        {
            foreach (var child in grid.Children)
            {
                if (child is Border border)
                {
                    int col = Grid.GetColumn(border);
                    switch (col)
                    {
                        case 2: // Location
                            bool locVisible = _locationColumnWidth > 0;
                            border.Width = locVisible ? _locationCellTotalWidth : 0;
                            border.Visibility = locVisible ? Visibility.Visible : Visibility.Collapsed;
                            break;
                        case 3: // Date
                            border.Width = _dateColumnVisible ? _dateCellTotalWidth : 0;
                            border.Visibility = _dateColumnVisible ? Visibility.Visible : Visibility.Collapsed;
                            break;
                        case 4: // Type
                            border.Width = _typeColumnVisible ? _typeCellTotalWidth : 0;
                            border.Visibility = _typeColumnVisible ? Visibility.Visible : Visibility.Collapsed;
                            break;
                        case 5: // Size
                            border.Width = _sizeColumnVisible ? _sizeCellTotalWidth : 0;
                            border.Visibility = _sizeColumnVisible ? Visibility.Visible : Visibility.Collapsed;
                            break;
                        case 6: // Git Status
                            border.Width = _gitColumnVisible ? _gitCellTotalWidth : 0;
                            border.Visibility = _gitColumnVisible ? Visibility.Visible : Visibility.Collapsed;
                            break;
                    }
                }
            }
        }

        /// <summary>
        /// Update all currently visible containers' cell widths.
        /// Only iterates realized containers (typically 20-50 items), not all items.
        /// </summary>
        private void UpdateAllVisibleContainerWidths()
        {
            var panel = DetailsListView?.ItemsPanelRoot;
            if (panel == null) return;

            // ItemsPanelRoot의 자식만 순회 (실제 표시된 30-50개) — Items.Count(14K) 전수 순회 방지
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(panel); i++)
            {
                if (VisualTreeHelper.GetChild(panel, i) is ListViewItem container &&
                    container.ContentTemplateRoot is Grid grid)
                {
                    ApplyCellWidths(grid);
                }
            }
        }

        #endregion

        #region Density

        private double _densityRowHeight = 24.0; // comfortable default

        public void ApplyDensity(string density)
        {
            // 숫자 문자열(0~6) 또는 레거시 이름 지원
            int level = density switch
            {
                "compact" => 0,
                "comfortable" => 2,
                "spacious" => 4,
                _ => int.TryParse(density, out var n) ? Math.Clamp(n, 0, 6) : 2
            };
            _densityRowHeight = 20.0 + level;

            // Update header row height to match
            if (HeaderGrid != null)
                HeaderGrid.Height = _densityRowHeight;

            // Update MinHeight on ListViewItem style
            if (DetailsListView != null)
            {
                DetailsListView.ItemContainerStyle = CreateDetailsItemStyle(_densityRowHeight);
            }

            // Update existing realized containers (ItemsPanelRoot 자식만 — 14K 전수 순회 방지)
            var panel = DetailsListView?.ItemsPanelRoot;
            if (panel == null) return;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(panel); i++)
            {
                if (VisualTreeHelper.GetChild(panel, i) is ListViewItem container &&
                    container.ContentTemplateRoot is Grid grid)
                {
                    grid.Height = _densityRowHeight;
                }
            }
        }

        private Style CreateDetailsItemStyle(double minHeight)
        {
            var baseStyle = (Style)App.Current.Resources["DetailsItemStyle"];
            var style = new Style(typeof(ListViewItem)) { BasedOn = baseStyle };
            style.Setters.Add(new Setter(ListViewItem.MinHeightProperty, minHeight));
            return style;
        }

        // ApplyIconFontScale/ApplyFontScaleToGrid 는 FontScaleService + XAML {Binding} 으로 대체됨 (Phase B/C).

        #endregion

        #region Selection Sync

        private void OnDetailsSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isSyncingSelection) return;
            if (ViewModel?.CurrentFolder == null) return;
            if (sender is ListView listView)
            {
                ViewModel.CurrentFolder.SyncSelectedItems(listView.SelectedItems);
                (ContextMenuHost as MainWindow)?.ViewModel?.UpdateStatusBar();
            }
        }

        private void ApplyCheckboxMode(bool showCheckboxes)
        {
            if (DetailsListView == null) return;
            DetailsListView.SelectionMode = showCheckboxes
                ? ListViewSelectionMode.Multiple
                : ListViewSelectionMode.Extended;
        }

        private void OnSettingChanged(string key, object? value)
        {
            if (key == "ShowCheckboxes" && value is bool show)
            {
                Span.Helpers.DispatcherHelper.SafeEnqueue(DispatcherQueue, () => ApplyCheckboxMode(show));
            }
            else if (key == "ShowGitIntegration" && value is bool gitEnabled)
            {
                Span.Helpers.DispatcherHelper.SafeEnqueue(DispatcherQueue, () =>
                {
                    ToggleColumnVisibility("Git", gitEnabled);
                    if (gitEnabled)
                        TriggerGitStateLoad();
                });
            }
        }

        #endregion

        #region Item Interaction

        private void OnDragItemsStarting(object sender, Microsoft.UI.Xaml.Controls.DragItemsStartingEventArgs e)
        {
            if (_rubberBandHelper?.IsActive == true)
            { e.Cancel = true; return; }

            if (!Helpers.ViewDragDropHelper.SetupDragData(e, IsRightPane, sender as Microsoft.UI.Xaml.Controls.ListViewBase))
            { e.Cancel = true; return; }

            (ContextMenuHost as MainWindow)?.NotifyViewDragStarted(e);
        }

        private void OnDragItemsCompleted(object sender, DragItemsCompletedEventArgs e)
        {
            (ContextMenuHost as MainWindow)?.NotifyViewDragCompleted();
        }

        /// <summary>Right-button drag (Explorer): fill the package like a left-button drag.</summary>
        private bool OnRightDragStarting(IReadOnlyList<ViewModels.FileSystemViewModel> items, Windows.ApplicationModel.DataTransfer.DataPackage data)
        {
            if (_rubberBandHelper?.IsActive == true) return false;
            Helpers.ViewDragDropHelper.PopulateDragData(data, items, IsRightPane);
            (ContextMenuHost as MainWindow)?.NotifyViewDragStarted(items);
            return true;
        }

        private void OnRightDragCompleted()
        {
            (ContextMenuHost as MainWindow)?.NotifyViewDragCompleted();
        }

        private void OnListViewDragOver(object sender, DragEventArgs e)
        {
            var mainWindow = ContextMenuHost as MainWindow;
            if (mainWindow == null || sender is not Microsoft.UI.Xaml.Controls.ListViewBase listView) return;

            var pos = e.GetPosition(listView);
            var targetFolder = Helpers.ViewDragDropHelper.FindFolderAtPoint(
                listView, pos, ViewModel?.CurrentFolder);

            // 이전 하이라이트 해제
            if (_lastHighlightedGrid != null)
            {
                _lastHighlightedGrid.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                    Windows.UI.Color.FromArgb(0, 0, 0, 0));
                _lastHighlightedGrid = null;
            }

            if (targetFolder != null)
            {
                var grid = Helpers.ViewDragDropHelper.FindItemGrid(listView, targetFolder);
                mainWindow.HandleViewFolderItemDragOver(e, targetFolder, IsRightPane,
                    grid ?? new Grid());
                if (grid != null) _lastHighlightedGrid = grid;
            }
            else
            {
                var folder = ViewModel?.CurrentFolder;
                if (folder?.Path != null)
                    mainWindow.HandleViewDragOver(e, folder.Path, folder.Name, IsRightPane,
                        sender as UIElement ?? (UIElement)DetailsListView);
            }
        }

        private async void OnListViewDrop(object sender, DragEventArgs e)
        {
            e.Handled = true; // CRITICAL: await 전에 설정하여 OnPaneDrop 중복 실행 방지
            var mainWindow = ContextMenuHost as MainWindow;
            if (mainWindow == null) return;
            mainWindow.HandleViewDragLeave();

            // 하이라이트 해제
            if (_lastHighlightedGrid != null)
            {
                _lastHighlightedGrid.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                    Windows.UI.Color.FromArgb(0, 0, 0, 0));
                _lastHighlightedGrid = null;
            }

            // 폴더 대상 식별
            string? destPath = null;
            if (sender is Microsoft.UI.Xaml.Controls.ListViewBase listView)
            {
                var pos = e.GetPosition(listView);
                var targetFolder = Helpers.ViewDragDropHelper.FindFolderAtPoint(
                    listView, pos, ViewModel?.CurrentFolder);
                if (targetFolder != null)
                    destPath = targetFolder.Path;
            }

            destPath ??= ViewModel?.CurrentFolder?.Path;
            if (string.IsNullOrEmpty(destPath)) return;

            await mainWindow.CompleteDropAsync(e, destPath);
        }

        private void OnListViewDragLeave(object sender, DragEventArgs e)
        {
            if (_lastHighlightedGrid != null)
            {
                _lastHighlightedGrid.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                    Windows.UI.Color.FromArgb(0, 0, 0, 0));
                _lastHighlightedGrid = null;
            }
            (ContextMenuHost as MainWindow)?.HandleViewDragLeave();
        }

        private async void OnItemRightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
        {
            try
            {
                if (_settings != null && !_settings.ShowContextMenu) return;
                if (sender is Grid grid && ContextMenuService != null && ContextMenuHost != null)
                {
                    e.Handled = true; // Prevent bubbling to empty area handler during await

                    // Shift+우클릭 → 셸 확장 즉시 표시 (Windows 탐색기 동작과 동일)
                    bool shiftHeld = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(
                        Windows.System.VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

                    Microsoft.UI.Xaml.Controls.MenuFlyout? flyout = null;

                    if (grid.DataContext is FolderViewModel folder)
                        flyout = await ContextMenuService.BuildFolderMenuAsync(folder, ContextMenuHost, forceShellExtensions: shiftHeld);
                    else if (grid.DataContext is FileViewModel file)
                        flyout = await ContextMenuService.BuildFileMenuAsync(file, ContextMenuHost, forceShellExtensions: shiftHeld);

                    if (flyout != null)
                    {
                        flyout.ShowAt(grid, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
                        {
                            Position = e.GetPosition(grid)
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[DetailsModeView] OnItemRightTapped error: {ex.Message}");
            }
        }

        private void OnItemDoubleClick(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e)
        {
            Helpers.ViewItemHelper.OpenFileOrFolder(ViewModel, "DetailsModeView");
        }

        #endregion

        #region Keyboard Navigation

        private void OnDetailsKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            var selected = ViewModel?.CurrentFolder?.SelectedChild;
            if (selected != null && selected.IsRenaming) return;
            if (Helpers.ViewItemHelper.HasModifierKey()) return;

            // Shift+WASD 네비게이션
            if (_settings?.EnableWasdNavigation == true &&
                Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) &&
                e.Key is Windows.System.VirtualKey.W or Windows.System.VirtualKey.A or
                         Windows.System.VirtualKey.S or Windows.System.VirtualKey.D)
            {
                if ((ContextMenuHost as MainWindow)?.HandleViewWasd(e.Key, ViewModel) == true)
                    e.Handled = true;
                return;
            }

            // 이름 변경 직후의 Enter가 파일 실행으로 이어지는 것을 방지
            if (_justFinishedRename)
            {
                _justFinishedRename = false;
                e.Handled = true;
                return;
            }

            switch (e.Key)
            {
                case Windows.System.VirtualKey.Enter:
                    Helpers.ViewItemHelper.OpenFileOrFolder(ViewModel, "DetailsModeView");
                    e.Handled = true;
                    break;
                case Windows.System.VirtualKey.Back:
                    ViewModel?.NavigateUp();
                    e.Handled = true;
                    break;
                case Windows.System.VirtualKey.Space:
                    if (_settings?.EnableQuickLook == true)
                    {
                        (ContextMenuHost as MainWindow)?.HandleViewQuickLook(ViewModel?.CurrentFolder?.SelectedChild);
                        e.Handled = true;
                    }
                    else
                    {
                        var spCh = MainWindow.KeyToChar(e.Key);
                        if (spCh != '\0')
                        {
                            (ContextMenuHost as MainWindow)?.HandleViewTypeAhead(spCh, ViewModel);
                            e.Handled = true;
                        }
                    }
                    break;
                case Windows.System.VirtualKey.Home:
                case Windows.System.VirtualKey.End:
                    // ListView가 Home/End를 네이티브로 처리하므로 추가 처리 불필요
                    break;
                default:
                    var ch = MainWindow.KeyToChar(e.Key);
                    if (ch != '\0')
                    {
                        (ContextMenuHost as MainWindow)?.HandleViewTypeAhead(ch, ViewModel);
                        e.Handled = true;
                    }
                    break;
            }
        }

        #endregion

        #region Selection Operations

        internal void SelectAll()
        {
            DetailsListView?.SelectAll();
        }

        internal void SelectNone()
        {
            if (DetailsListView == null) return;
            _isSyncingSelection = true;
            try
            {
                DetailsListView.SelectedItems.Clear();
                if (ViewModel?.CurrentFolder != null)
                {
                    ViewModel.CurrentFolder.SelectedChild = null;
                    ViewModel.CurrentFolder.SelectedItems.Clear();
                }
            }
            finally { _isSyncingSelection = false; }
        }

        internal void InvertSelection()
        {
            if (DetailsListView == null || ViewModel?.CurrentFolder == null) return;
            var allItems = ViewModel.CurrentFolder.Children.ToList();
            var selectedIndices = new HashSet<int>();
            foreach (var item in DetailsListView.SelectedItems)
            {
                int idx = allItems.IndexOf(item as FileSystemViewModel);
                if (idx >= 0) selectedIndices.Add(idx);
            }
            _isSyncingSelection = true;
            try
            {
                DetailsListView.SelectedItems.Clear();
                for (int i = 0; i < allItems.Count; i++)
                {
                    if (!selectedIndices.Contains(i))
                        DetailsListView.SelectedItems.Add(allItems[i]);
                }
            }
            finally { _isSyncingSelection = false; }
        }

        #endregion

        #region F2 Inline Rename

        private int _renameSelectionCycle;
        private string? _renameTargetPath;
        private bool _justFinishedRename;

        /// <summary>
        /// Details 뷰에서 F2 인라인 rename 시작.
        /// MainWindow.HandleRename()이 Miller 전용이므로 Details 전용 구현.
        /// </summary>
        internal void HandleRename()
        {
            var selected = ViewModel?.CurrentFolder?.SelectedChild;
            if (selected == null) return;

            var itemPath = selected.Path;

            // F2 cycling: 이미 rename 중이면 선택 영역 순환
            if (selected.IsRenaming && itemPath == _renameTargetPath)
            {
                _renameSelectionCycle = (_renameSelectionCycle + 1) % 3;
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    FocusDetailsRenameTextBox(selected);
                });
                return;
            }

            // 첫 F2: rename 시작
            _renameSelectionCycle = 0;
            _renameTargetPath = itemPath;
            selected.BeginRename();

            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                FocusDetailsRenameTextBox(selected);
            });
        }

        private void FocusDetailsRenameTextBox(FileSystemViewModel item)
        {
            var container = DetailsListView.ContainerFromItem(item) as UIElement;
            if (container == null)
            {
                DetailsListView.ScrollIntoView(item);
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    var retryContainer = DetailsListView.ContainerFromItem(item) as UIElement;
                    if (retryContainer != null)
                    {
                        var tb = VisualTreeHelpers.FindChild<TextBox>(retryContainer as DependencyObject);
                        if (tb != null) ApplyRenameSelection(tb, item is FolderViewModel);
                    }
                });
                return;
            }

            var textBox = VisualTreeHelpers.FindChild<TextBox>(container as DependencyObject);
            if (textBox != null)
            {
                ApplyRenameSelection(textBox, item is FolderViewModel);
            }
        }

        private void ApplyRenameSelection(TextBox textBox, bool isFolder)
        {
            textBox.Focus(FocusState.Keyboard);

            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
            {
                if (!isFolder && !string.IsNullOrEmpty(textBox.Text))
                {
                    int dotIndex = textBox.Text.LastIndexOf('.');
                    if (dotIndex > 0)
                    {
                        switch (_renameSelectionCycle)
                        {
                            case 0: textBox.Select(0, dotIndex); break;
                            case 1: textBox.SelectAll(); break;
                            case 2: textBox.Select(dotIndex + 1, textBox.Text.Length - dotIndex - 1); break;
                        }
                    }
                    else textBox.SelectAll();
                }
                else textBox.SelectAll();
            });
        }

        private void OnRenameTextBoxKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (sender is not TextBox textBox) return;
            var vm = textBox.DataContext as FileSystemViewModel;
            if (vm == null) return;

            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                vm.CommitRename();
                _justFinishedRename = true;
                _renameTargetPath = null;
                e.Handled = true;
                FocusSelectedListViewItem();
            }
            else if (e.Key == Windows.System.VirtualKey.Escape)
            {
                vm.CancelRename();
                _justFinishedRename = true;
                _renameTargetPath = null;
                e.Handled = true;
                FocusSelectedListViewItem();
            }
            else if (e.Key == Windows.System.VirtualKey.F2)
            {
                HandleRename();
                e.Handled = true;
            }
        }

        private void OnRenameTextBoxLostFocus(object sender, RoutedEventArgs e)
        {
            if (sender is not TextBox textBox) return;
            var vm = textBox.DataContext as FileSystemViewModel;
            if (vm == null || !vm.IsRenaming) return;

            vm.CommitRename();
            _renameTargetPath = null;
        }

        private void FocusSelectedListViewItem()
        {
            var selected = ViewModel?.CurrentFolder?.SelectedChild;
            if (selected == null) return;

            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (DetailsListView.ContainerFromItem(selected) is ListViewItem container)
                {
                    container.Focus(FocusState.Programmatic);
                }
            });
        }

        #endregion

        #region Sorting

        private void OnHeaderClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string sortBy)
            {
                // Issue #83: 폴더별 정렬 기억이 켜져 있으면 이 폴더에만 저장하고,
                // Details 기본 정렬(다른 폴더에 쓰이는 값)은 바꾸지 않는다.
                // 기본 정렬을 보관해야 하므로 _currentSortBy를 바꾸기 전에 판단한다.
                var rememberFolder = PrepareFolderSortChoice();

                if (_currentSortBy == sortBy)
                {
                    _isAscending = !_isAscending;
                }
                else
                {
                    _currentSortBy = sortBy;
                    _isAscending = true;
                }

                if (rememberFolder != null)
                {
                    try { Services.FolderSortPreferences.Store.Set(rememberFolder.Path, sortBy, _isAscending); }
                    catch (Exception ex) { Helpers.DebugLogger.Log($"[DetailsModeView] Folder sort save failed: {ex.Message}"); }
                }

                SortItems(sortBy, _isAscending);
                UpdateSortIndicators();
                Helpers.DebugLogger.Log($"[DetailsModeView] Sorted by {sortBy} ({(_isAscending ? "Asc" : "Desc")})");
            }
        }

        private void UpdateSortIndicators()
        {
            if (_loc == null) return;
            var headers = new[] { NameHeaderButton, DateHeaderButton, TypeHeaderButton, SizeHeaderButton, GitHeaderButton };
            string[] tags = { "Name", "DateModified", "Type", "Size", "Git" };
            string[] locKeys = { "Name", "DateModified", "Type", "Size", "ColumnGit" };

            if (LocationHeaderButton != null)
            {
                var locLabel = _loc.Get("Location") ?? "Location";
                LocationHeaderButton.Content = _currentSortBy == "Location" ? $"{locLabel} {(_isAscending ? "▲" : "▼")}" : locLabel;
            }

            for (int i = 0; i < headers.Length; i++)
            {
                if (headers[i] == null) continue;
                var label = _loc.Get(locKeys[i]) ?? tags[i];
                headers[i].Content = _currentSortBy == tags[i]
                    ? $"{label} {(_isAscending ? "▲" : "▼")}"
                    : label;
            }
        }

        private void SortItems(string sortBy, bool ascending)
        {
            if (ViewModel?.CurrentFolder == null || ViewModel.CurrentFolder.Children.Count == 0)
                return;

            var column = ViewModel.CurrentFolder;
            var savedSelection = column.SelectedChild;
            column.IsSorting = true;

            try
            {
                System.Collections.Generic.IEnumerable<FileSystemViewModel> sorted;
                bool mixFoldersFiles = column.IsDownloadsFolder;

                switch (sortBy)
                {
                    case "Name":
                        sorted = mixFoldersFiles
                            ? (ascending ? column.Children.OrderBy(x => x.Name, Helpers.NaturalStringComparer.Instance)
                                         : column.Children.OrderByDescending(x => x.Name, Helpers.NaturalStringComparer.Instance))
                            : (ascending ? column.Children.OrderBy(x => x is FileViewModel ? 1 : 0).ThenBy(x => x.Name, Helpers.NaturalStringComparer.Instance)
                                         : column.Children.OrderBy(x => x is FileViewModel ? 1 : 0).ThenByDescending(x => x.Name, Helpers.NaturalStringComparer.Instance));
                        break;
                    case "DateModified":
                        sorted = mixFoldersFiles
                            ? (ascending ? column.Children.OrderBy(x => x.DateModifiedValue)
                                         : column.Children.OrderByDescending(x => x.DateModifiedValue))
                            : (ascending ? column.Children.OrderBy(x => x is FileViewModel ? 1 : 0).ThenBy(x => x.DateModifiedValue)
                                         : column.Children.OrderBy(x => x is FileViewModel ? 1 : 0).ThenByDescending(x => x.DateModifiedValue));
                        break;
                    case "Type":
                        sorted = mixFoldersFiles
                            ? (ascending ? column.Children.OrderBy(x => x.FileType)
                                         : column.Children.OrderByDescending(x => x.FileType))
                            : (ascending ? column.Children.OrderBy(x => x is FileViewModel ? 1 : 0).ThenBy(x => x.FileType)
                                         : column.Children.OrderBy(x => x is FileViewModel ? 1 : 0).ThenByDescending(x => x.FileType));
                        break;
                    case "Size":
                        sorted = mixFoldersFiles
                            ? (ascending ? column.Children.OrderBy(x => x.SizeValue)
                                         : column.Children.OrderByDescending(x => x.SizeValue))
                            : (ascending ? column.Children.OrderBy(x => x is FileViewModel ? 1 : 0).ThenBy(x => x.SizeValue)
                                         : column.Children.OrderBy(x => x is FileViewModel ? 1 : 0).ThenByDescending(x => x.SizeValue));
                        break;
                    case "Git":
                        sorted = ascending
                            ? column.Children.OrderBy(x => x is FileViewModel ? 1 : 0).ThenBy(x => x.GitStatusText)
                            : column.Children.OrderBy(x => x is FileViewModel ? 1 : 0).ThenByDescending(x => x.GitStatusText);
                        break;
                    default:
                        return;
                }

                var sortedList = sorted.ToList();

                // 원자적 교체: Clear+Add 대신 새 컬렉션 할당으로 28K CollectionChanged 이벤트 → 1회 Reset
                column.ReplaceChildren(sortedList);

                if (savedSelection != null)
                {
                    column.SelectedChild = savedSelection;
                }

                // Re-apply filters and grouping
                ApplyFiltersAndGrouping();

                Helpers.DebugLogger.Log($"[DetailsModeView] Sorted {sortedList.Count} items");
            }
            finally
            {
                column.IsSorting = false;
            }
        }

        #endregion

        #region Sort Settings Persistence

        private void SaveSortSettings()
        {
            try
            {
                // 폴더별 정렬(다운로드 자동 정렬 포함)이 적용 중이면 그 값이 아니라 기본 정렬을 저장한다.
                var composite = new ApplicationDataCompositeValue
                {
                    ["SortColumn"] = _isFolderSortOverride ? (_savedDefaultSortBy ?? "Name") : _currentSortBy,
                    ["SortAscending"] = _isFolderSortOverride ? _savedDefaultAscending : _isAscending,
                    // 이전 키 "GroupBy"에는 다운로드 자동 그룹이 섞여 저장됐으므로 이어받지 않는다.
                    ["UserGroupBy"] = _userGroupBy,
                    ["DateColumnVisible"] = _dateColumnVisible,
                    ["TypeColumnVisible"] = _typeColumnVisible,
                    ["SizeColumnVisible"] = _sizeColumnVisible,
                    ["GitColumnVisible"] = _gitColumnVisible
                };
                if (_localSettings != null)
                    _localSettings.Values["DetailsViewSort"] = composite;
                Helpers.DebugLogger.Log("[DetailsModeView] Sort settings saved");
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[DetailsModeView] Error saving sort settings: {ex.Message}");
            }
        }

        private void RestoreSortSettings()
        {
            try
            {
                if (_localSettings?.Values["DetailsViewSort"] is ApplicationDataCompositeValue composite)
                {
                    // 저장된 값은 Details 기본 정렬이다. 이미 폴더별 정렬이 적용 중이면(ApplyCurrentView가
                    // 먼저 실행된 경우) 화면 정렬은 그대로 두고 기본값 자리만 채운다.
                    if (composite.TryGetValue("SortColumn", out var sortObj) && sortObj is string sortColumn)
                    {
                        if (_isFolderSortOverride) _savedDefaultSortBy = sortColumn;
                        else _currentSortBy = sortColumn;
                    }
                    if (composite.TryGetValue("SortAscending", out var ascObj) && ascObj is bool ascending)
                    {
                        if (_isFolderSortOverride) _savedDefaultAscending = ascending;
                        else _isAscending = ascending;
                    }
                    if (composite.TryGetValue("UserGroupBy", out var groupObj) && groupObj is string groupBy)
                    {
                        _currentGroupBy = groupBy;
                        _userGroupBy = groupBy;
                    }

                    SortItems(_currentSortBy, _isAscending);
                    UpdateSortIndicators();
                    Helpers.DebugLogger.Log("[DetailsModeView] Sort settings restored");
                }
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[DetailsModeView] Error restoring sort settings: {ex.Message}");
            }
        }

        #endregion

        // Ctrl+Mouse Wheel view mode cycling is handled globally by MainWindow.OnGlobalPointerWheelChanged

        #region Focus Management

        /// <summary>
        /// Focus the Details ListView (called from MainWindow on view switch)
        /// </summary>
        public void FocusDataGrid()
        {
            DetailsListView?.Focus(FocusState.Programmatic);
        }

        public void FocusListView() => FocusDataGrid();

        /// <summary>
        /// Empty space click → focus ListView → triggers GotFocus bubbling → ActivePane set
        /// </summary>
        private void OnRootTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
        {
            DetailsListView?.Focus(FocusState.Programmatic);
        }

        private async void OnEmptyAreaRightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
        {
            if (e.Handled) return; // Item handler already handled
            if (_settings != null && !_settings.ShowContextMenu) return;
            if (ContextMenuService == null || ContextMenuHost == null) return;

            var folderPath = ViewModel?.CurrentFolder?.Path;
            if (string.IsNullOrEmpty(folderPath)) return;

            bool shiftHeld = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(
                Windows.System.VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

            var flyout = await ContextMenuService.BuildEmptyAreaMenuAsync(folderPath, ContextMenuHost, forceShellExtensions: shiftHeld);
            flyout.ShowAt(RootGrid, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
            {
                Position = e.GetPosition(RootGrid)
            });
        }

        #endregion

        #region Feature #29: Group By

        private void OnHeaderRightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
        {
            e.Handled = true; // Prevent empty area context menu

            var flyout = new MenuFlyout();

            // ── Column Visibility (Feature #30) ──
            var dateToggle = new ToggleMenuFlyoutItem
            {
                Text = "Date Modified",
                IsChecked = _dateColumnVisible
            };
            dateToggle.Click += (s, _) => ToggleColumnVisibility("DateModified", !_dateColumnVisible);

            var typeToggle = new ToggleMenuFlyoutItem
            {
                Text = "Type",
                IsChecked = _typeColumnVisible
            };
            typeToggle.Click += (s, _) => ToggleColumnVisibility("Type", !_typeColumnVisible);

            var sizeToggle = new ToggleMenuFlyoutItem
            {
                Text = "Size",
                IsChecked = _sizeColumnVisible
            };
            sizeToggle.Click += (s, _) => ToggleColumnVisibility("Size", !_sizeColumnVisible);

            var gitToggle = new ToggleMenuFlyoutItem
            {
                Text = "Git Status",
                IsChecked = _gitColumnVisible
            };
            gitToggle.Click += (s, _) => ToggleColumnVisibility("Git", !_gitColumnVisible);

            flyout.Items.Add(new MenuFlyoutSubItem
            {
                Text = "Show Columns",
                Items =
                {
                    new ToggleMenuFlyoutItem { Text = "Name", IsChecked = true, IsEnabled = false },
                    dateToggle,
                    typeToggle,
                    sizeToggle,
                    gitToggle
                }
            });

            flyout.Items.Add(new MenuFlyoutSeparator());

            // ── Group By (Feature #29) ──
            var groupByNone = new ToggleMenuFlyoutItem { Text = "None", IsChecked = _currentGroupBy == "None" };
            groupByNone.Click += (s, _) => SetGroupBy("None");

            var groupByName = new ToggleMenuFlyoutItem { Text = "Name", IsChecked = _currentGroupBy == "Name" };
            groupByName.Click += (s, _) => SetGroupBy("Name");

            var groupByType = new ToggleMenuFlyoutItem { Text = "Type", IsChecked = _currentGroupBy == "Type" };
            groupByType.Click += (s, _) => SetGroupBy("Type");

            var groupByDate = new ToggleMenuFlyoutItem { Text = "Date Modified", IsChecked = _currentGroupBy == "DateModified" };
            groupByDate.Click += (s, _) => SetGroupBy("DateModified");

            var groupBySize = new ToggleMenuFlyoutItem { Text = "Size", IsChecked = _currentGroupBy == "Size" };
            groupBySize.Click += (s, _) => SetGroupBy("Size");

            flyout.Items.Add(new MenuFlyoutSubItem
            {
                Text = "Group By",
                Items = { groupByNone, groupByName, groupByType, groupByDate, groupBySize }
            });

            flyout.ShowAt(HeaderGrid, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
            {
                Position = e.GetPosition(HeaderGrid)
            });
        }

        /// <summary>
        /// Public entry point for external group by trigger.
        /// </summary>
        /// <param name="isUserChoice">false면 다운로드 폴더의 자동 그룹처럼 설정에 저장하지 않는다.</param>
        public void SetGroupByPublic(string groupBy, bool isUserChoice = true) => SetGroupBy(groupBy, isUserChoice);

        /// <summary>다운로드 폴더를 벗어날 때 사용자가 고른 그룹화로 되돌린다.</summary>
        public void RestoreUserGroupBy() => SetGroupBy(_userGroupBy, isUserChoice: false);

        private void SetGroupBy(string groupBy, bool isUserChoice = true)
        {
            bool changed = _currentGroupBy != groupBy;
            _currentGroupBy = groupBy;
            if (isUserChoice) _userGroupBy = groupBy;
            if (changed) ApplyFiltersAndGrouping();
            SaveSortSettings();
            Helpers.DebugLogger.Log($"[DetailsModeView] Group By set to: {groupBy}");
        }

        private string GetGroupKey(FileSystemViewModel item, string groupBy)
            => Helpers.GroupByHelper.GetGroupKey(item, groupBy);

        #endregion

        #region Feature #30: Column Visibility

        /// <summary>
        /// 검색 결과 모드에서 Location 컬럼을 표시/숨김.
        /// MainWindow에서 재귀 검색 시작/취소 시 호출.
        /// </summary>
        public void ShowLocationColumn(bool show)
        {
            LocationColumnDef.Width = show ? new GridLength(180) : new GridLength(0);
            LocationColumnDef.MinWidth = show ? 100 : 0;
            LocationHeaderContainer.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            Splitter1a.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            // Splitter1b는 Name|Date 구분선 역할도 하므로 Location 숨김과 무관하게 유지
            _locationColumnWidth = show ? 180 : 0;
            UpdateAllVisibleContainerWidths();
        }

        private void ToggleColumnVisibility(string column, bool visible)
        {
            switch (column)
            {
                case "DateModified":
                    if (!visible) _savedDateWidth = DateColumnDef.Width;
                    _dateColumnVisible = visible;
                    DateColumnDef.Width = visible ? _savedDateWidth : new GridLength(0);
                    DateColumnDef.MinWidth = visible ? 80 : 0;
                    DateHeaderContainer.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                    Splitter1b.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                    break;

                case "Type":
                    if (!visible) _savedTypeWidth = TypeColumnDef.Width;
                    _typeColumnVisible = visible;
                    TypeColumnDef.Width = visible ? _savedTypeWidth : new GridLength(0);
                    TypeColumnDef.MinWidth = visible ? 50 : 0;
                    TypeHeaderContainer.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                    Splitter2.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                    break;

                case "Size":
                    if (!visible) _savedSizeWidth = SizeColumnDef.Width;
                    _sizeColumnVisible = visible;
                    SizeColumnDef.Width = visible ? _savedSizeWidth : new GridLength(0);
                    SizeColumnDef.MinWidth = visible ? 50 : 0;
                    SizeHeaderContainer.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                    Splitter3.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                    break;

                case "Git":
                    if (!visible) _savedGitWidth = GitColumnDef.Width;
                    _gitColumnVisible = visible;
                    GitColumnDef.Width = visible ? _savedGitWidth : new GridLength(0);
                    GitColumnDef.MinWidth = visible ? 40 : 0;
                    GitHeaderContainer.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                    Splitter4.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                    break;
            }

            // Update item cell widths to reflect visibility change
            UpdateAllVisibleContainerWidths();
            SaveSortSettings();

            Helpers.DebugLogger.Log($"[DetailsModeView] Column '{column}' visibility: {visible}");
        }

        private void RestoreColumnVisibility()
        {
            try
            {
                if (_localSettings?.Values["DetailsViewSort"] is ApplicationDataCompositeValue composite)
                {
                    if (composite.TryGetValue("DateColumnVisible", out var dateObj) && dateObj is bool dateVis)
                    {
                        if (!dateVis) ToggleColumnVisibility("DateModified", false);
                    }
                    if (composite.TryGetValue("TypeColumnVisible", out var typeObj) && typeObj is bool typeVis)
                    {
                        if (!typeVis) ToggleColumnVisibility("Type", false);
                    }
                    if (composite.TryGetValue("SizeColumnVisible", out var sizeObj) && sizeObj is bool sizeVis)
                    {
                        if (!sizeVis) ToggleColumnVisibility("Size", false);
                    }
                    if (composite.TryGetValue("GitColumnVisible", out var gitObj) && gitObj is bool gitVis)
                    {
                        if (!gitVis) ToggleColumnVisibility("Git", false);
                    }
                }
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[DetailsModeView] Error restoring column visibility: {ex.Message}");
            }
        }

        #endregion

        #region Feature #31: Column Filters

        private void OnFilterButtonClick(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not string column) return;

            var flyout = new Flyout();
            var panel = new StackPanel { Spacing = 6, MinWidth = 180, Padding = new Thickness(4) };

            switch (column)
            {
                case "Name":
                    BuildNameFilterUI(panel);
                    break;
                case "DateModified":
                    BuildDateFilterUI(panel);
                    break;
                case "Type":
                    BuildTypeFilterUI(panel);
                    break;
                case "Size":
                    BuildSizeFilterUI(panel);
                    break;
            }

            flyout.Content = panel;
            flyout.ShowAt(button);
        }

        private void BuildNameFilterUI(StackPanel panel)
        {
            var header = new TextBlock
            {
                Text = "Filter by Name",
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            };
            panel.Children.Add(header);

            var textBox = new TextBox
            {
                PlaceholderText = "Type to filter...",
                Text = _nameFilter,
                MinWidth = 160
            };
            textBox.TextChanged += (s, _) =>
            {
                _nameFilter = textBox.Text;
                ApplyFiltersAndGrouping();
                UpdateFilterIndicator("Name", !string.IsNullOrEmpty(_nameFilter));
            };
            panel.Children.Add(textBox);

            var clearButton = new Button
            {
                Content = "Clear",
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 4, 0, 0)
            };
            clearButton.Click += (s, _) =>
            {
                textBox.Text = string.Empty;
                _nameFilter = string.Empty;
                ApplyFiltersAndGrouping();
                UpdateFilterIndicator("Name", false);
            };
            panel.Children.Add(clearButton);
        }

        private void BuildDateFilterUI(StackPanel panel)
        {
            var header = new TextBlock
            {
                Text = "Filter by Date",
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            };
            panel.Children.Add(header);

            var dateRanges = new[] { "", "Today", "ThisWeek", "ThisMonth", "ThisYear", "Older" };
            var dateLabels = new[] { "All", "Today", "This Week", "This Month", "This Year", "Older" };

            for (int i = 0; i < dateRanges.Length; i++)
            {
                var range = dateRanges[i];
                var radio = new RadioButton
                {
                    Content = dateLabels[i],
                    IsChecked = _dateFilter == range,
                    GroupName = "DateFilter",
                    FontSize = 12,
                    MinHeight = 24,
                    Padding = new Thickness(4, 0, 0, 0)
                };
                radio.Checked += (s, _) =>
                {
                    _dateFilter = range;
                    ApplyFiltersAndGrouping();
                    UpdateFilterIndicator("DateModified", !string.IsNullOrEmpty(range));
                };
                panel.Children.Add(radio);
            }
        }

        private void BuildTypeFilterUI(StackPanel panel)
        {
            var header = new TextBlock
            {
                Text = "Filter by Type",
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            };
            panel.Children.Add(header);

            // Get unique types from current items
            var items = GetCurrentItemsList();
            var types = items
                .Select(x => x is FolderViewModel ? "Folder" : (string.IsNullOrEmpty(x.FileType) ? "Unknown" : x.FileType))
                .Distinct()
                .OrderBy(x => x)
                .ToList();

            // "All" option
            var allRadio = new RadioButton
            {
                Content = "All",
                IsChecked = string.IsNullOrEmpty(_typeFilter),
                GroupName = "TypeFilter",
                FontSize = 12,
                MinHeight = 24,
                Padding = new Thickness(4, 0, 0, 0)
            };
            allRadio.Checked += (s, _) =>
            {
                _typeFilter = string.Empty;
                ApplyFiltersAndGrouping();
                UpdateFilterIndicator("Type", false);
            };
            panel.Children.Add(allRadio);

            // Wrap in a ScrollViewer if many types
            var scrollPanel = new StackPanel { Spacing = 2 };

            foreach (var type in types)
            {
                var radio = new RadioButton
                {
                    Content = type,
                    IsChecked = _typeFilter == type,
                    GroupName = "TypeFilter",
                    FontSize = 12,
                    MinHeight = 24,
                    Padding = new Thickness(4, 0, 0, 0)
                };
                var captured = type;
                radio.Checked += (s, _) =>
                {
                    _typeFilter = captured;
                    ApplyFiltersAndGrouping();
                    UpdateFilterIndicator("Type", true);
                };
                scrollPanel.Children.Add(radio);
            }

            var scrollViewer = new ScrollViewer
            {
                Content = scrollPanel,
                MaxHeight = 200,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            panel.Children.Add(scrollViewer);
        }

        private void BuildSizeFilterUI(StackPanel panel)
        {
            var header = new TextBlock
            {
                Text = "Filter by Size",
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            };
            panel.Children.Add(header);

            var sizeRanges = new[] { "", "Empty", "Tiny", "Small", "Medium", "Large", "Huge" };
            var sizeLabels = new[] { "All", "Empty (0 B)", "Tiny (< 16 KB)", "Small (< 1 MB)", "Medium (< 128 MB)", "Large (< 1 GB)", "Huge (> 1 GB)" };

            for (int i = 0; i < sizeRanges.Length; i++)
            {
                var range = sizeRanges[i];
                var radio = new RadioButton
                {
                    Content = sizeLabels[i],
                    IsChecked = _sizeFilter == range,
                    GroupName = "SizeFilter",
                    FontSize = 12,
                    MinHeight = 24,
                    Padding = new Thickness(4, 0, 0, 0)
                };
                radio.Checked += (s, _) =>
                {
                    _sizeFilter = range;
                    ApplyFiltersAndGrouping();
                    UpdateFilterIndicator("Size", !string.IsNullOrEmpty(range));
                };
                panel.Children.Add(radio);
            }
        }

        private void UpdateFilterIndicator(string column, bool active)
        {
            // 필터 버튼 UI 제거됨 — 필터 상태는 내부적으로만 관리
        }

        private bool PassesFilter(FileSystemViewModel item)
        {
            // Name filter
            if (!string.IsNullOrEmpty(_nameFilter))
            {
                if (item.Name == null || !item.Name.Contains(_nameFilter, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            // Date filter
            if (!string.IsNullOrEmpty(_dateFilter))
            {
                var date = item.DateModifiedValue;
                var now = DateTime.Now;
                bool passes = _dateFilter switch
                {
                    "Today" => date.Date == now.Date,
                    "ThisWeek" => date >= now.Date.AddDays(-(int)now.DayOfWeek),
                    "ThisMonth" => date.Year == now.Year && date.Month == now.Month,
                    "ThisYear" => date.Year == now.Year,
                    "Older" => date.Year < now.Year,
                    _ => true
                };
                if (!passes) return false;
            }

            // Type filter
            if (!string.IsNullOrEmpty(_typeFilter))
            {
                var itemType = item is FolderViewModel ? "Folder" :
                    (string.IsNullOrEmpty(item.FileType) ? "Unknown" : item.FileType);
                if (!string.Equals(itemType, _typeFilter, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            // Size filter
            if (!string.IsNullOrEmpty(_sizeFilter))
            {
                var size = item.SizeValue;
                bool passes = _sizeFilter switch
                {
                    "Empty" => item is FolderViewModel || size == 0,
                    "Tiny" => item is FolderViewModel || (size > 0 && size < 16 * 1024),
                    "Small" => item is FolderViewModel || (size >= 16 * 1024 && size < 1024 * 1024),
                    "Medium" => item is FolderViewModel || (size >= 1024 * 1024 && size < 128 * 1024 * 1024),
                    "Large" => item is FolderViewModel || (size >= 128 * 1024 * 1024 && size < 1024L * 1024 * 1024),
                    "Huge" => item is FolderViewModel || size >= 1024L * 1024 * 1024,
                    _ => true
                };
                if (!passes) return false;
            }

            return true;
        }

        private bool HasAnyFilter => !string.IsNullOrEmpty(_nameFilter) ||
                                     !string.IsNullOrEmpty(_dateFilter) ||
                                     !string.IsNullOrEmpty(_typeFilter) ||
                                     !string.IsNullOrEmpty(_sizeFilter);

        #endregion

        #region Combined Filter + Grouping Application

        /// <summary>
        /// Applies the current filter settings and grouping to the ListView.
        /// Call this after any filter or grouping change.
        /// </summary>
        private void ApplyFiltersAndGrouping()
        {
            if (ViewModel?.CurrentFolder == null) return;

            var allItems = GetCurrentItemsList();

            // Apply filters
            var filtered = HasAnyFilter
                ? allItems.Where(PassesFilter).ToList()
                : allItems;

            // Apply grouping
            if (_currentGroupBy != "None" && !string.IsNullOrEmpty(_currentGroupBy))
            {
                var groups = filtered
                    .GroupBy(item => GetGroupKey(item, _currentGroupBy))
                    .OrderBy(g => g.Key)
                    .Select(g => new Helpers.ItemGroup(Helpers.GroupByHelper.StripSortPrefix(g.Key) + " (" + g.Count() + ")", g))
                    .ToList();

                _groupRefresher.Show(groups);
            }
            else if (HasAnyFilter)
            {
                // Filters active but no grouping — set filtered list directly
                DetailsListView.ItemsSource = filtered;
            }
            else
            {
                // No filters, no grouping — bind back to ViewModel
                _groupRefresher.ShowUngrouped();
            }
        }

        /// <summary>
        /// Gets a snapshot of current items for filtering/grouping.
        /// </summary>
        private List<FileSystemViewModel> GetCurrentItemsList()
        {
            if (ViewModel?.CurrentFolder?.Children == null)
                return new List<FileSystemViewModel>();
            return ViewModel.CurrentFolder.Children.ToList();
        }

        /// <summary>
        /// 폴더별 정렬 적용 상태 (Issue #83). 기억된 정렬이 있는 폴더나 다운로드 폴더(자동 날짜순)에
        /// 있는 동안 true이고, 그동안 Details 기본 정렬은 _savedDefault*에 보관했다가 벗어나면 되돌린다.
        /// </summary>
        private bool _isFolderSortOverride;
        private string? _savedDefaultSortBy;
        private bool _savedDefaultAscending = true;

        private void EnterFolderSortOverride()
        {
            if (_isFolderSortOverride) return;
            _savedDefaultSortBy = _currentSortBy;
            _savedDefaultAscending = _isAscending;
            _isFolderSortOverride = true;
        }

        /// <summary>
        /// "모든 폴더에 적용"(Issue #83): 지금 보이는 정렬을 Details 기본 정렬로 삼고 폴더별 적용 상태를 푼다.
        /// 반환값은 그 정렬 — 호출자가 전체 기본값에도 반영한다.
        /// </summary>
        internal (string SortBy, bool Ascending) AdoptCurrentSortAsDefault()
        {
            _isFolderSortOverride = false;
            _savedDefaultSortBy = null;
            SaveSortSettings();
            return (_currentSortBy, _isAscending);
        }

        /// <summary>
        /// 헤더 클릭 정렬을 현재 폴더에 기억할 수 있으면 폴더별 적용 상태로 들어가(지금의 Details 기본 정렬을
        /// 보관) 그 폴더를 돌려준다. 기능이 꺼져 있거나 기억할 수 없는 목록(검색 결과, 압축 내부, 원격)이면
        /// null — 그때는 종전처럼 기본 정렬이 바뀐다.
        /// </summary>
        private FolderViewModel? PrepareFolderSortChoice()
        {
            try
            {
                if (!Services.FolderSortPreferences.Enabled) return null;
                if (ViewModel?.CurrentFolder is not FolderViewModel folder || !folder.CanRememberSort) return null;
                EnterFolderSortOverride();
                return folder;
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[DetailsModeView] Folder sort check failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Called when ViewModel changes or sort completes. Re-applies all view settings.
        /// 정렬: 이 폴더에 기억된 정렬 → 다운로드 폴더면 수정한 날짜 내림차순 → Details 기본 정렬.
        /// </summary>
        private void ApplyCurrentView()
        {
            string? folderSortBy = null;
            bool folderAscending = true;
            if (ViewModel?.CurrentFolder is FolderViewModel folder)
            {
                if (folder.CanRememberSort
                    && Services.FolderSortPreferences.Enabled
                    && Services.FolderSortPreferences.Store.TryGet(folder.Path, out var remembered, out var rememberedAsc))
                {
                    folderSortBy = remembered;
                    folderAscending = rememberedAsc;
                }
                else if (folder.IsDownloadsFolder)
                {
                    folderSortBy = "DateModified";
                    folderAscending = false;
                }
            }

            if (folderSortBy != null)
            {
                EnterFolderSortOverride();
                _currentSortBy = folderSortBy;
                _isAscending = folderAscending;
                UpdateSortIndicators();
            }
            else if (_isFolderSortOverride)
            {
                _currentSortBy = _savedDefaultSortBy ?? "Name";
                _isAscending = _savedDefaultAscending;
                _isFolderSortOverride = false;
                UpdateSortIndicators();
            }

            SortItems(_currentSortBy, _isAscending);
            TriggerGitStateLoad();
        }

        private System.Threading.CancellationTokenSource? _gitCts;

        /// <summary>
        /// Details 뷰 진입/탭 전환 시 현재 폴더의 Git 상태를 비동기 로드.
        /// 백그라운드에서 git status 실행 → UI 스레드에서 상태 주입.
        /// </summary>
        private async void TriggerGitStateLoad()
        {
            if (_viewModel?.CurrentFolder == null) return;
            if (_settings != null && !_settings.ShowGitIntegration) return;

            var folder = _viewModel.CurrentFolder;

            // Git 레포 폴더 → 자동으로 Git 컬럼 표시, 아닌 폴더 → 자동 숨김
            if (folder.IsGitFolder)
            {
                if (!_gitColumnVisible)
                    ToggleColumnVisibility("Git", true);
            }
            else
            {
                if (_gitColumnVisible)
                    ToggleColumnVisibility("Git", false);
                return;
            }

            try { _gitCts?.Cancel(); } catch (ObjectDisposedException) { }
            _gitCts = new System.Threading.CancellationTokenSource();
            var ct = _gitCts.Token;

            try
            {
                // 백그라운드에서 git status 실행 (캐시 채움)
                var gitSvc = App.Current.Services.GetService(typeof(GitStatusService)) as GitStatusService;
                if (gitSvc == null || !gitSvc.IsAvailable) return;

                await Task.Run(async () =>
                {
                    await gitSvc.GetFolderStatesAsync(folder.Path, ct);
                }, ct);

                if (ct.IsCancellationRequested) return;

                // UI 스레드에서 Children에 주입 (이미 UI 스레드)
                foreach (var child in folder.Children)
                {
                    if (ct.IsCancellationRequested) break;
                    folder.InjectGitStateIfNeeded(child);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[DetailsModeView] Git state load error: {ex.Message}");
            }
        }

        #endregion

        #region Rubber Band Selection

        private void OnListViewWrapperLoaded(object sender, RoutedEventArgs e)
        {
            if (sender is not Grid grid || _rubberBandHelper != null) return;

            _rubberBandHelper = new Helpers.RubberBandSelectionHelper(
                grid,
                DetailsListView,
                () => _isSyncingSelection,
                val => _isSyncingSelection = val,
                items => ViewModel?.CurrentFolder?.SyncSelectedItems(items),
                () => (ContextMenuHost as MainWindow)?.ViewModel?.UpdateStatusBar());

            _rightDragHelper ??= new Helpers.RightButtonDragHelper(
                DetailsListView, selectDraggedItem: true, OnRightDragStarting, OnRightDragCompleted);
        }

        private void OnListViewWrapperUnloaded(object sender, RoutedEventArgs e)
        {
            _rubberBandHelper?.Detach();
            _rubberBandHelper = null;
            _rightDragHelper?.Detach();
            _rightDragHelper = null;
        }

        #endregion

        #region Cleanup

        /// <summary>
        /// CRITICAL: Called from MainWindow.OnClosed BEFORE visual tree teardown.
        /// Prevents WinUI crash by disconnecting bindings early.
        /// </summary>
        public void Cleanup()
        {
            if (_isCleanedUp) return;
            SaveSortSettings();
            PerformCleanup();
        }

        private void PerformCleanup()
        {
            if (_isCleanedUp) return;
            _isCleanedUp = true;

            try
            {
                Helpers.DebugLogger.Log("[DetailsModeView] Starting cleanup...");

                try { _gitCts?.Cancel(); _gitCts?.Dispose(); } catch (ObjectDisposedException) { }
                _gitCts = null;

                _rubberBandHelper?.Detach();
                _rubberBandHelper = null;
                _rightDragHelper?.Detach();
                _rightDragHelper = null;

                // Unregister column width callbacks (only if Loaded fired and registered them)
                if (_isLoaded)
                {
                    LocationColumnDef.UnregisterPropertyChangedCallback(ColumnDefinition.WidthProperty, _locationCallbackToken);
                    DateColumnDef.UnregisterPropertyChangedCallback(ColumnDefinition.WidthProperty, _dateCallbackToken);
                    TypeColumnDef.UnregisterPropertyChangedCallback(ColumnDefinition.WidthProperty, _typeCallbackToken);
                    SizeColumnDef.UnregisterPropertyChangedCallback(ColumnDefinition.WidthProperty, _sizeCallbackToken);
                    GitColumnDef.UnregisterPropertyChangedCallback(ColumnDefinition.WidthProperty, _gitCallbackToken);
                    Splitter1aColDef.UnregisterPropertyChangedCallback(ColumnDefinition.WidthProperty, _splitter1aCallbackToken);
                    Splitter1bColDef.UnregisterPropertyChangedCallback(ColumnDefinition.WidthProperty, _splitter1bCallbackToken);
                    Splitter2ColDef.UnregisterPropertyChangedCallback(ColumnDefinition.WidthProperty, _splitter2CallbackToken);
                    Splitter3ColDef.UnregisterPropertyChangedCallback(ColumnDefinition.WidthProperty, _splitter3CallbackToken);
                    Splitter4ColDef.UnregisterPropertyChangedCallback(ColumnDefinition.WidthProperty, _splitter4CallbackToken);
                }

                if (_settings != null)
                {
                    _settings.SettingChanged -= OnSettingChanged;
                    _settings = null;
                }

                if (DetailsListView != null)
                {
                    DetailsListView.DoubleTapped -= OnItemDoubleClick;
                    DetailsListView.KeyDown -= OnDetailsKeyDown;
                    DetailsListView.ContainerContentChanging -= OnContainerContentChanging;
                    DetailsListView.ItemsSource = null;
                    DetailsListView.SelectedItem = null;
                }

                _groupRefresher.Detach();
                _viewModel = null;
                RootGrid.DataContext = null;

                Helpers.DebugLogger.Log("[DetailsModeView] Cleanup complete");
            }
            catch (Exception ex)
            {
                Helpers.DebugLogger.Log($"[DetailsModeView] Cleanup error: {ex.Message}");
            }
        }

        #endregion
    }
}
