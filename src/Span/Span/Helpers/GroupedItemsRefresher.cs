using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Span.ViewModels;

namespace Span.Helpers
{
    /// <summary>
    /// 그룹화된 목록을 현재 폴더와 맞춰 주는 도우미 (Details/List/Icon 공용).
    /// 그룹화하면 ItemsSource가 CurrentItems 바인딩 대신 그 시점의 스냅샷이 되므로,
    /// 폴더 이동·새로고침 때 다시 묶지 않으면 이전 폴더의 파일이 화면에 남는다.
    /// 폴더 내용이 바뀌는 모든 경로는 ExplorerViewModel.CurrentItems 통지로 모인다.
    /// </summary>
    internal sealed class GroupedItemsRefresher
    {
        private readonly ListViewBase _list;
        private readonly Func<bool> _isGrouped;
        private readonly Action _rebuild;
        private readonly Action<bool> _setSyncing;
        private ExplorerViewModel? _explorer;
        private bool _pending;
        private string? _shownPath;

        public GroupedItemsRefresher(ListViewBase list, Func<bool> isGrouped, Action rebuild, Action<bool> setSyncing)
        {
            _list = list;
            _isGrouped = isGrouped;
            _rebuild = rebuild;
            _setSyncing = setSyncing;
        }

        public void Attach(ExplorerViewModel? explorer)
        {
            if (!ReferenceEquals(_explorer, explorer))
            {
                if (_explorer != null) _explorer.PropertyChanged -= OnExplorerPropertyChanged;
                _explorer = explorer;
                if (_explorer != null) _explorer.PropertyChanged += OnExplorerPropertyChanged;
            }
            Request();
        }

        public void Detach()
        {
            if (_explorer != null) _explorer.PropertyChanged -= OnExplorerPropertyChanged;
            _explorer = null;
            _pending = false;
            _shownPath = null;
        }

        private void OnExplorerPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ExplorerViewModel.CurrentItems)) Request();
        }

        /// <summary>폴더 이동 한 번에 통지가 여러 번 오므로 한 번으로 모아 다시 묶는다.</summary>
        private void Request()
        {
            if (_pending || _explorer == null || !_isGrouped()) return;
            _pending = true;
            DispatcherHelper.SafeEnqueue(_list.DispatcherQueue, () =>
            {
                // Show()가 먼저 불렸으면(정렬 등) 이미 최신이므로 건너뛴다.
                if (!_pending) return;
                _pending = false;
                if (_explorer != null && _isGrouped()) _rebuild();
            });
        }

        /// <summary>
        /// 묶은 목록을 표시한다. 같은 폴더를 다시 묶는 경우 선택과 스크롤 위치를 유지한다.
        /// </summary>
        public void Show(IReadOnlyList<ItemGroup> groups)
        {
            _pending = false;
            var folder = _explorer?.CurrentFolder;
            bool sameFolder = folder != null
                && string.Equals(_shownPath, folder.Path, StringComparison.OrdinalIgnoreCase);
            _shownPath = folder?.Path;

            var selectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            double x = 0, y = 0;
            if (sameFolder)
            {
                foreach (var item in _list.SelectedItems.OfType<FileSystemViewModel>()) selectedPaths.Add(item.Path);
                if (FindScrollViewer(_list) is ScrollViewer before) { x = before.HorizontalOffset; y = before.VerticalOffset; }
            }

            _setSyncing(true);
            try
            {
                ReplaceSource(() => _list.ItemsSource =
                    new CollectionViewSource { Source = groups, IsSourceGrouped = true }.View);

                // 다시 묶기 전에 앱이 선택을 옮겼으면(새 폴더 만들기 등) 이전 선택은 되살리지 않는다.
                // 되살리면 새 폴더와 예전 파일이 함께 선택돼 엉뚱한 파일까지 지울 수 있다.
                if (selectedPaths.Count > 0 && folder?.SelectedChild is { } moved && !selectedPaths.Contains(moved.Path))
                {
                    selectedPaths.Clear();
                    selectedPaths.Add(moved.Path);
                }

                if (selectedPaths.Count > 0 && _list.SelectionMode != ListViewSelectionMode.Single)
                {
                    var alreadySelected = _list.SelectedItem;
                    foreach (var item in groups.SelectMany(g => g))
                    {
                        if (selectedPaths.Contains(item.Path) && !ReferenceEquals(item, alreadySelected))
                            _list.SelectedItems.Add(item);
                    }
                }
            }
            finally
            {
                _setSyncing(false);
            }

            // 새로고침으로 항목 인스턴스가 바뀌었을 수 있으므로 파일 작업 대상도 화면과 맞춘다.
            // (자동 탐색 중인 Miller에서는 선택이 곧 이동이므로 건드리지 않는다)
            if (selectedPaths.Count > 0 && folder != null && _explorer is { EnableAutoNavigation: false })
                folder.SyncSelectedItems(_list.SelectedItems);

            if (x > 0 || y > 0)
            {
                DispatcherHelper.SafeEnqueue(_list.DispatcherQueue, () =>
                {
                    if (_explorer == null) return;
                    _list.UpdateLayout();
                    FindScrollViewer(_list)?.ChangeView(x, y, null, disableAnimation: true);
                });
            }
        }

        /// <summary>그룹 해제 — CurrentItems 바인딩으로 되돌린다 (Details/Icon).</summary>
        public void ShowUngrouped()
        {
            _pending = false;
            _shownPath = null;
            _setSyncing(true);
            try
            {
                ReplaceSource(() => _list.SetBinding(ItemsControl.ItemsSourceProperty,
                    new Binding { Path = new PropertyPath("CurrentItems"), Mode = BindingMode.OneWay }));
            }
            finally
            {
                _setSyncing(false);
            }
        }

        /// <summary>
        /// SelectedItem이 SelectedChild에 TwoWay로 묶여 있으면, 목록 교체로 선택이 풀릴 때
        /// SelectedChild=null이 폴더에 기록된다(숨은 보기라면 Miller 컬럼이 지워진다). 교체 동안 끊어 둔다.
        /// </summary>
        private void ReplaceSource(Action replace)
        {
            var selectedBinding = _list.GetBindingExpression(Selector.SelectedItemProperty)?.ParentBinding;
            if (selectedBinding != null) _list.ClearValue(Selector.SelectedItemProperty);
            try
            {
                replace();
            }
            finally
            {
                if (selectedBinding != null) _list.SetBinding(Selector.SelectedItemProperty, selectedBinding);
            }
        }

        private static ScrollViewer? FindScrollViewer(DependencyObject root)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is ScrollViewer sv) return sv;
                if (FindScrollViewer(child) is ScrollViewer nested) return nested;
            }
            return null;
        }
    }
}
