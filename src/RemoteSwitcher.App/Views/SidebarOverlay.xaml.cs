using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using RemoteSwitcher.Core.Models;
using RemoteSwitcher.Core.Services;
using UserControl = System.Windows.Controls.UserControl;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Button = System.Windows.Controls.Button;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using DataObject = System.Windows.DataObject;
using DragDropEffects = System.Windows.DragDropEffects;
using DragEventArgs = System.Windows.DragEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;
using TreeView = System.Windows.Controls.TreeView;
using MenuItem = System.Windows.Controls.MenuItem;

namespace RemoteSwitcher.App.Views;

public partial class SidebarOverlay : UserControl
{
    private readonly List<HostGroup> _rawGroups = new();
    private readonly List<HostProfile> _rawHosts = new();
    private readonly Dictionary<Guid, SessionStatus> _sessionStates = new();
    private readonly Dictionary<Guid, bool> _groupExpandStates = new();
    private ObservableCollection<object> _rootTreeItems = new();
    // Server-check results by host, so they survive list rebuilds (search, reload, drag-and-drop)
    private readonly Dictionary<Guid, HostPingStatus> _pingStatuses = new();
    private DispatcherTimer? _searchDebounceTimer;
    private static readonly TimeSpan SearchDebounce = TimeSpan.FromMilliseconds(150);
    private Guid? _activeHostId;
    private string _currentSearchTerm = string.Empty;
    private CancellationTokenSource? _pingCts;
    private bool _isCheckingServerStatus;

    public event Action<HostProfile>? HostSelected;
    public event Action<HostProfile>? HostEditRequested;
    public event Action<HostProfile>? HostDuplicateRequested;
    public event Action<HostProfile>? HostDeleteRequested;
    public event Action<HostProfile>? HostConnectRequested;
    public event Action<HostProfile>? HostDisconnectRequested;
    public event Action<HostProfile>? HostOpenOtherModeRequested;
    public event Action? AgentInstallFolderRequested;
    public event Action<Guid?>? AddHostRequested;
    public event Action<Guid?>? AddGroupRequested;
    public event Action<HostGroup>? EditGroupRequested;
    public event Action<HostGroup>? DeleteGroupRequested;
    public event Action? CollapseRequested;
    public event Action? ToggleFullScreenRequested;
    public event Action? SettingsRequested;
    public event Action<double>? ResizeDelta;
    public event Action? ResizeCompleted;
    public event Action<IReadOnlyList<LayoutEntry>, IReadOnlyList<LayoutEntry>>? LayoutChanged;

    private const string DragFormat = "RemoteSwitcher.SidebarItem";
    private Point? _dragStartPoint;
    private object? _dragSourceItem;
    private bool _suppressNextClick;

    /// <summary>
    /// Grab keyboard focus when the mouse enters. Must be false for the instance hosted in a Popup:
    /// focusing the popup HWND activates it, deactivating the main window and closing the peek popup.
    /// </summary>
    public bool FocusOnHover { get; set; } = true;

    /// <summary>Below this width the sidebar hides IP addresses, secondary buttons and button labels.</summary>
    private const double CompactWidthThreshold = 230;

    public static readonly DependencyProperty IsCompactProperty =
        DependencyProperty.Register(nameof(IsCompact), typeof(bool), typeof(SidebarOverlay), new PropertyMetadata(false));

    public bool IsCompact
    {
        get => (bool)GetValue(IsCompactProperty);
        private set => SetValue(IsCompactProperty, value);
    }

    public SidebarOverlay()
    {
        InitializeComponent();
        HostTreeView.ItemsSource = _rootTreeItems;
        UpdateEmptyState();
        MouseEnter += (_, _) => { if (FocusOnHover) Focus(); };
        SizeChanged += (_, e) => IsCompact = e.NewSize.Width < CompactWidthThreshold;
    }

    private void ResizeGrip_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        ResizeDelta?.Invoke(e.HorizontalChange);
    }

    private void ResizeGrip_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        ResizeCompleted?.Invoke();
    }

    public void SetFullScreenState(bool isFullScreen)
    {
        if (TxtFullScreenIcon == null) return;
        TxtFullScreenIcon.Text = isFullScreen ? "🗗" : "⛶";
        BtnToggleFullScreen.ToolTip = isFullScreen
            ? "창 모드로 복귀"
            : "전체화면 모드로 전환";
    }

    private void BtnToggleFullScreen_Click(object sender, RoutedEventArgs e)
    {
        ToggleFullScreenRequested?.Invoke();
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        SettingsRequested?.Invoke();
    }

    private void BtnCollapse_Click(object sender, RoutedEventArgs e)
    {
        CollapseRequested?.Invoke();
    }

    public void SetSidebarState(bool isPinnedExpanded)
    {
        if (TxtCollapseIcon == null) return;
        if (isPinnedExpanded)
        {
            TxtCollapseIcon.Text = "◀";
            BtnCollapse.ToolTip = "사이드바 접기";
        }
        else
        {
            TxtCollapseIcon.Text = "▶";
            BtnCollapse.ToolTip = "사이드바 고정 펼치기";
        }
    }

    public void SetData(
        IEnumerable<HostGroup> groups,
        IEnumerable<HostProfile> hosts,
        Guid? activeHostId = null,
        IReadOnlyDictionary<Guid, SessionStatus>? states = null)
    {
        _rawGroups.Clear();
        _rawGroups.AddRange(groups);

        _rawHosts.Clear();
        _rawHosts.AddRange(hosts);

        _activeHostId = activeHostId;

        _sessionStates.Clear();
        if (states != null)
        {
            foreach (var kvp in states)
            {
                _sessionStates[kvp.Key] = kvp.Value;
            }
        }

        RebuildTree();
    }

    public void UpdateSessionState(Guid hostId, SessionStatus status)
    {
        _sessionStates[hostId] = status;
        if (status.State == SessionState.Connected)
        {
            _pingStatuses.Remove(hostId);
        }
        UpdateHostItemInTree(_rootTreeItems, hostId, item => item.Status = status);
    }

    public void SetActiveHost(Guid? activeHostId)
    {
        _activeHostId = activeHostId;
        UpdateHostItemInTree(_rootTreeItems, null, item =>
        {
            item.IsActive = (activeHostId.HasValue && item.Id == activeHostId.Value);
        });
    }

    private void UpdateHostItemInTree(IEnumerable<object> items, Guid? targetId, Action<HostItemViewModel> action)
    {
        foreach (var obj in items)
        {
            if (obj is HostItemViewModel hostVm)
            {
                if (!targetId.HasValue || hostVm.Id == targetId.Value)
                {
                    action(hostVm);
                }
            }
            else if (obj is HostGroupViewModel groupVm)
            {
                UpdateHostItemInTree(groupVm.Children, targetId, action);
            }
        }
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        _currentSearchTerm = TxtSearch.Text.Trim();
        BtnClearSearch.Visibility = string.IsNullOrEmpty(_currentSearchTerm) ? Visibility.Collapsed : Visibility.Visible;

        // Rebuild once typing pauses, not on every keystroke
        if (_searchDebounceTimer == null)
        {
            _searchDebounceTimer = new DispatcherTimer(DispatcherPriority.Input, Dispatcher) { Interval = SearchDebounce };
            _searchDebounceTimer.Tick += (_, _) => RebuildTree();
        }
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void BtnClearSearch_Click(object sender, RoutedEventArgs e)
    {
        TxtSearch.Text = string.Empty;
        TxtSearch.Focus();
    }

    private void RebuildTree()
    {
        _searchDebounceTimer?.Stop();

        string term = _currentSearchTerm;
        bool isSearching = term.Length > 0;

        bool Matches(HostItemViewModel h) =>
            HostSearch.Matches(h.Profile, h.HostAddress, HostGroupNames.Of(h.Profile, _rawGroups), term);

        // 1. View models for all hosts; server-check results survive rebuilds
        var knownGroupIds = new HashSet<Guid>(_rawGroups.Select(g => g.Id));
        var hostsByGroup = _rawHosts
            .OrderBy(h => h.Order)
            .ThenBy(h => h.Name)
            .Select(h =>
            {
                var status = _sessionStates.TryGetValue(h.Id, out var s) ? s : new SessionStatus(SessionState.Disconnected, SessionActivity.None);
                var ping = _pingStatuses.TryGetValue(h.Id, out var p) ? p : HostPingStatus.None;
                return new HostItemViewModel(h, status, _activeHostId == h.Id, ping);
            })
            // Hosts pointing at a missing group are shown at the root
            .ToLookup(h => h.Profile.GroupId is Guid id && knownGroupIds.Contains(id) ? id : (Guid?)null);

        var groupsByParent = _rawGroups
            .OrderBy(g => g.Order)
            .ThenBy(g => g.Name)
            .ToLookup(g => g.ParentId);

        // 2. Recursive group node builder
        HostGroupViewModel? BuildGroupNode(HostGroup group)
        {
            var children = new List<object>();
            foreach (var childGroup in groupsByParent[group.Id])
            {
                var built = BuildGroupNode(childGroup);
                if (built != null)
                {
                    children.Add(built);
                }
            }

            IEnumerable<HostItemViewModel> directHosts = hostsByGroup[group.Id];
            if (isSearching)
            {
                bool groupNameMatched = group.Name.Contains(term, StringComparison.OrdinalIgnoreCase);
                if (!groupNameMatched)
                {
                    directHosts = directHosts.Where(Matches);
                }
                children.AddRange(directHosts);

                if (!groupNameMatched && children.Count == 0)
                {
                    return null; // Don't include empty non-matching group when searching
                }
            }
            else
            {
                children.AddRange(directHosts);
            }

            bool isExpanded = isSearching || !_groupExpandStates.TryGetValue(group.Id, out bool savedState) || savedState;
            return new HostGroupViewModel(group, isExpanded, children);
        }

        // 3. Root groups, then hosts without a group
        var rootItems = new List<object>();
        foreach (var rootGroup in groupsByParent[null])
        {
            var node = BuildGroupNode(rootGroup);
            if (node != null)
            {
                rootItems.Add(node);
            }
        }
        rootItems.AddRange(isSearching ? hostsByGroup[null].Where(Matches) : hostsByGroup[null]);

        // One collection swap instead of a change notification per item
        _rootTreeItems = new ObservableCollection<object>(rootItems);
        HostTreeView.ItemsSource = _rootTreeItems;

        UpdateEmptyState();
    }

    private void GroupHeader_Toggle_Click(object sender, MouseButtonEventArgs e)
    {
        if (ConsumeSuppressedClick()) return;
        if (sender is FrameworkElement fe && fe.DataContext is HostGroupViewModel groupVm)
        {
            groupVm.IsExpanded = !groupVm.IsExpanded;
            _groupExpandStates[groupVm.Id] = groupVm.IsExpanded;
            e.Handled = true;
        }
    }

    // --- Drag & Drop (reorder hosts/groups, move between groups) ---

    // IntoFirst: into a group as its first child (dropped just below an expanded group's header)
    private enum DropPosition { Before, After, Into, IntoFirst, Root }

    private bool ConsumeSuppressedClick()
    {
        if (!_suppressNextClick) return false;
        _suppressNextClick = false;
        return true;
    }

    private void Tree_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _suppressNextClick = false;
        _dragStartPoint = null;
        _dragSourceItem = null;

        // Reordering a filtered list would be ambiguous, so dragging is off while searching
        if (!string.IsNullOrEmpty(_currentSearchTerm)) return;
        if (e.OriginalSource is not DependencyObject source || FindAncestor<ButtonBase>(source) != null) return;

        var row = FindItemRow(source);
        if (row == null) return;

        _dragStartPoint = e.GetPosition(HostTreeView);
        _dragSourceItem = row.Tag;
    }

    private void Tree_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStartPoint == null || _dragSourceItem == null) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _dragStartPoint = null;
            _dragSourceItem = null;
            return;
        }

        var delta = e.GetPosition(HostTreeView) - _dragStartPoint.Value;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var item = _dragSourceItem;
        _dragStartPoint = null;
        _dragSourceItem = null;

        try
        {
            DragDrop.DoDragDrop(HostTreeView, new DataObject(DragFormat, item), DragDropEffects.Move);
        }
        finally
        {
            HideDropIndicator();
            // The mouse-up that ends the drag must not count as a click (connect prompt / group toggle).
            // Reset on the next mouse-down, so it can never swallow a later click.
            _suppressNextClick = true;
        }
    }

    private void Tree_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        AutoScrollDuringDrag(e);

        var (dragged, target, position) = ResolveDrop(e);
        if (dragged == null || !IsDropAllowed(dragged, target, position))
        {
            e.Effects = DragDropEffects.None;
            HideDropIndicator();
            return;
        }

        e.Effects = DragDropEffects.Move;
        ShowDropIndicator(target, position);
    }

    private void Tree_DragLeave(object sender, DragEventArgs e)
    {
        HideDropIndicator();
    }

    private void Tree_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        HideDropIndicator();

        var (dragged, target, position) = ResolveDrop(e);
        if (dragged == null || !IsDropAllowed(dragged, target, position)) return;

        if (dragged is HostItemViewModel host)
        {
            MoveHost(host.Profile, target, position);
        }
        else if (dragged is HostGroupViewModel group)
        {
            MoveGroup(group.Group, target, position);
        }
    }

    /// <summary>Works out what is dragged, the row under the cursor and where relative to it the item would land.</summary>
    private (object? Dragged, FrameworkElement? TargetRow, DropPosition Position) ResolveDrop(DragEventArgs e)
    {
        var dragged = e.Data.GetDataPresent(DragFormat) ? e.Data.GetData(DragFormat) : null;
        if (dragged == null || e.OriginalSource is not DependencyObject source) return (dragged, null, DropPosition.Root);

        var row = FindItemRow(source);
        if (row == null)
        {
            // Not over a row itself: the gap between rows, or a group's indented child area.
            // Only the empty space below the whole list means "move to the top level".
            var container = FindAncestor<TreeViewItem>(source);
            if (container == null) return (dragged, null, DropPosition.Root);

            row = FindRowIn(container);
            if (row == null) return (dragged, null, DropPosition.Root);

            // Inside a group's child area: put the item into that group
            if (row.Tag is HostGroupViewModel) return (dragged, row, DropPosition.Into);
        }

        double y = e.GetPosition(row).Y;
        double h = Math.Max(1, row.ActualHeight);

        DropPosition position;
        if (row.Tag is HostGroupViewModel targetGroup)
        {
            // Hosts always drop into a group; groups can go above, inside or below another group
            if (dragged is HostItemViewModel || (y >= h * 0.25 && y <= h * 0.75))
            {
                position = DropPosition.Into;
            }
            else if (y < h * 0.25)
            {
                position = DropPosition.Before;
            }
            else
            {
                // Below an expanded group's header the next row is its first child, so that is where it lands
                position = targetGroup.IsExpanded && targetGroup.Children.Count > 0 ? DropPosition.IntoFirst : DropPosition.After;
            }
        }
        else
        {
            position = y < h / 2 ? DropPosition.Before : DropPosition.After;
        }

        return (dragged, row, position);
    }

    private bool IsDropAllowed(object dragged, FrameworkElement? targetRow, DropPosition position)
    {
        if (dragged is HostItemViewModel)
        {
            return true;
        }

        if (dragged is HostGroupViewModel group)
        {
            if (position == DropPosition.Root) return true;
            // Groups are always listed before hosts, so a group cannot be placed next to a host
            if (targetRow?.Tag is not HostGroupViewModel targetGroup) return false;
            if (targetGroup.Id == group.Id) return false;

            // Never into its own subtree
            Guid? newParentId = position is DropPosition.Into or DropPosition.IntoFirst ? targetGroup.Id : targetGroup.ParentId;
            return !IsSelfOrDescendant(newParentId, group.Id);
        }

        return false;
    }

    /// <summary>True when <paramref name="groupId"/> is <paramref name="ancestorId"/> or lies somewhere below it.</summary>
    private bool IsSelfOrDescendant(Guid? groupId, Guid ancestorId)
    {
        var visited = new HashSet<Guid>();
        for (var id = groupId; id.HasValue && visited.Add(id.Value); id = _rawGroups.FirstOrDefault(g => g.Id == id.Value)?.ParentId)
        {
            if (id.Value == ancestorId) return true;
        }
        return false;
    }

    private void MoveHost(HostProfile host, FrameworkElement? targetRow, DropPosition position)
    {
        // Hosts pointing at a missing group are shown at the root, so treat them as root items
        var knownGroupIds = new HashSet<Guid>(_rawGroups.Select(g => g.Id));
        Guid? ContainerOf(HostProfile h) => h.GroupId.HasValue && knownGroupIds.Contains(h.GroupId.Value) ? h.GroupId : null;

        Guid? newGroupId = null;
        HostProfile? anchor = null;
        if (targetRow?.Tag is HostGroupViewModel targetGroup)
        {
            newGroupId = targetGroup.Id;
        }
        else if (targetRow?.Tag is HostItemViewModel targetHost && position != DropPosition.Root)
        {
            if (targetHost.Id == host.Id) return;
            newGroupId = ContainerOf(targetHost.Profile);
            anchor = targetHost.Profile;
        }

        var siblings = _rawHosts
            .Where(h => h.Id != host.Id && ContainerOf(h) == newGroupId)
            .OrderBy(h => h.Order)
            .ThenBy(h => h.Name)
            .ToList();

        int index = siblings.Count;
        if (anchor != null)
        {
            index = siblings.FindIndex(h => h.Id == anchor.Id);
            if (position == DropPosition.After) index++;
        }
        siblings.Insert(index, host);

        if (newGroupId.HasValue) _groupExpandStates[newGroupId.Value] = true;

        var hostEntries = siblings.Select((h, i) => new LayoutEntry(h.Id, newGroupId, i)).ToList();
        LayoutChanged?.Invoke(Array.Empty<LayoutEntry>(), hostEntries);
    }

    private void MoveGroup(HostGroup group, FrameworkElement? targetRow, DropPosition position)
    {
        Guid? newParentId = null;
        HostGroup? anchor = null;
        bool insertFirst = false;
        if (targetRow?.Tag is HostGroupViewModel target && position != DropPosition.Root)
        {
            if (position is DropPosition.Into or DropPosition.IntoFirst)
            {
                newParentId = target.Id;
                insertFirst = position == DropPosition.IntoFirst;
            }
            else
            {
                newParentId = target.ParentId;
                anchor = target.Group;
            }
        }

        var siblings = _rawGroups
            .Where(g => g.Id != group.Id && g.ParentId == newParentId)
            .OrderBy(g => g.Order)
            .ThenBy(g => g.Name)
            .ToList();

        int index = insertFirst ? 0 : siblings.Count;
        if (anchor != null)
        {
            index = siblings.FindIndex(g => g.Id == anchor.Id);
            if (position == DropPosition.After) index++;
        }
        siblings.Insert(index, group);

        if (newParentId.HasValue) _groupExpandStates[newParentId.Value] = true;

        var groupEntries = siblings.Select((g, i) => new LayoutEntry(g.Id, newParentId, i)).ToList();
        LayoutChanged?.Invoke(groupEntries, Array.Empty<LayoutEntry>());
    }

    private void ShowDropIndicator(FrameworkElement? targetRow, DropPosition position)
    {
        if (position == DropPosition.Root)
        {
            // A line under the last top-level item: the item goes to the end of the top level
            if (HostTreeView.Items.Count == 0 ||
                HostTreeView.ItemContainerGenerator.ContainerFromIndex(HostTreeView.Items.Count - 1) is not FrameworkElement last)
            {
                HideDropIndicator();
                return;
            }

            var bottomLeft = last.TranslatePoint(new Point(0, last.ActualHeight), DropIndicatorCanvas);
            ShowDropLine(bottomLeft.X, bottomLeft.Y, last.ActualWidth);
            return;
        }

        if (targetRow == null)
        {
            HideDropIndicator();
            return;
        }

        var topLeft = targetRow.TranslatePoint(new Point(0, 0), DropIndicatorCanvas);
        switch (position)
        {
            case DropPosition.Into:
                DropIndicator.Width = targetRow.ActualWidth;
                DropIndicator.Height = targetRow.ActualHeight;
                DropIndicator.BorderThickness = new Thickness(1.5);
                DropIndicator.Background = DropIntoBackground;
                Canvas.SetLeft(DropIndicator, topLeft.X);
                Canvas.SetTop(DropIndicator, topLeft.Y);
                DropIndicator.Visibility = Visibility.Visible;
                break;

            case DropPosition.IntoFirst:
                // Indented like the group's children, at the top of them
                const double childIndent = 14;
                ShowDropLine(topLeft.X + childIndent, topLeft.Y + targetRow.ActualHeight, Math.Max(0, targetRow.ActualWidth - childIndent));
                break;

            case DropPosition.Before:
                ShowDropLine(topLeft.X, topLeft.Y, targetRow.ActualWidth);
                break;

            default:
                ShowDropLine(topLeft.X, topLeft.Y + targetRow.ActualHeight, targetRow.ActualWidth);
                break;
        }
    }

    private void ShowDropLine(double x, double y, double width)
    {
        DropIndicator.Width = width;
        DropIndicator.Height = 2;
        DropIndicator.BorderThickness = new Thickness(0);
        DropIndicator.Background = DropIndicator.BorderBrush;
        Canvas.SetLeft(DropIndicator, x);
        Canvas.SetTop(DropIndicator, y - 1);
        DropIndicator.Visibility = Visibility.Visible;
    }

    private static readonly Brush DropIntoBackground = CreateFrozenBrush(Color.FromArgb(0x33, 0x00, 0x7A, 0xCC));

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>The row Border of the item a tree container holds (found in its header, before its children).</summary>
    private static Border? FindRowIn(TreeViewItem container)
    {
        var item = container.DataContext;
        var pending = new Stack<DependencyObject>();
        pending.Push(container);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (current is Border border && ReferenceEquals(border.Tag, item))
            {
                return border;
            }

            // Push in reverse so children are visited in order (the header comes before the child items)
            int count = VisualTreeHelper.GetChildrenCount(current);
            for (int i = count - 1; i >= 0; i--)
            {
                pending.Push(VisualTreeHelper.GetChild(current, i));
            }
        }
        return null;
    }

    private void HideDropIndicator()
    {
        DropIndicator.Visibility = Visibility.Collapsed;
    }

    private void AutoScrollDuringDrag(DragEventArgs e)
    {
        const double edge = 24;
        double y = e.GetPosition(TreeScrollViewer).Y;
        if (y < edge)
        {
            TreeScrollViewer.ScrollToVerticalOffset(TreeScrollViewer.VerticalOffset - 8);
        }
        else if (y > TreeScrollViewer.ActualHeight - edge)
        {
            TreeScrollViewer.ScrollToVerticalOffset(TreeScrollViewer.VerticalOffset + 8);
        }
    }

    /// <summary>The row Border of a host or group template (its Tag is the item's view model).</summary>
    private static Border? FindItemRow(DependencyObject source)
    {
        for (var current = source; current != null; current = GetParent(current))
        {
            if (current is Border { Tag: HostItemViewModel or HostGroupViewModel } border)
            {
                return border;
            }
            if (current is TreeView) break;
        }
        return null;
    }

    private static T? FindAncestor<T>(DependencyObject source) where T : DependencyObject
    {
        for (var current = source; current != null; current = GetParent(current))
        {
            if (current is T match) return match;
            if (current is TreeView) break;
        }
        return null;
    }

    private static DependencyObject? GetParent(DependencyObject d) =>
        d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);


    private void UpdateEmptyState()
    {
        if (_rawHosts.Count == 0 && _rawGroups.Count == 0)
        {
            TxtEmptyState.Text = "등록된 호스트가 없습니다";
            EmptyStatePanel.Visibility = Visibility.Visible;
        }
        else if (_rootTreeItems.Count == 0)
        {
            TxtEmptyState.Text = "검색 결과가 없습니다";
            EmptyStatePanel.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyStatePanel.Visibility = Visibility.Collapsed;
        }
    }


    // --- Toolbar & Context Actions ---

    private void BtnAddHost_Click(object sender, RoutedEventArgs e)
    {
        AddHostRequested?.Invoke(null);
    }

    private void MenuAddHost_Click(object sender, RoutedEventArgs e)
    {
        AddHostRequested?.Invoke(null);
    }

    private void BtnAddGroup_Click(object sender, RoutedEventArgs e)
    {
        AddGroupRequested?.Invoke(null);
    }

    private void MenuAddGroup_Click(object sender, RoutedEventArgs e)
    {
        AddGroupRequested?.Invoke(null);
    }

    private void MenuGroupAddHost_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is HostGroupViewModel groupVm)
        {
            AddHostRequested?.Invoke(groupVm.Id);
        }
    }

    private void BtnGroupAddHost_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button btn && btn.Tag is HostGroupViewModel groupVm)
        {
            AddHostRequested?.Invoke(groupVm.Id);
        }
    }

    private void MenuGroupAddSubGroup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is HostGroupViewModel groupVm)
        {
            AddGroupRequested?.Invoke(groupVm.Id);
        }
    }

    private void MenuGroupEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is HostGroupViewModel groupVm)
        {
            EditGroupRequested?.Invoke(groupVm.Group);
        }
    }

    private void MenuGroupDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is HostGroupViewModel groupVm)
        {
            DeleteGroupRequested?.Invoke(groupVm.Group);
        }
    }

    private void HostItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (ConsumeSuppressedClick()) return;
        if (sender is FrameworkElement element && element.Tag is HostItemViewModel vm)
        {
            HostSelected?.Invoke(vm.Profile);
        }
    }

    private void BtnConnect_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button btn && btn.Tag is HostItemViewModel vm)
        {
            HostConnectRequested?.Invoke(vm.Profile);
        }
    }

    private void MenuOpenOtherMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is HostItemViewModel vm)
        {
            HostOpenOtherModeRequested?.Invoke(vm.Profile);
        }
    }

    private void MenuAgentInstallFolder_Click(object sender, RoutedEventArgs e) => AgentInstallFolderRequested?.Invoke();

    private void MenuConnect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is HostItemViewModel vm)
        {
            HostConnectRequested?.Invoke(vm.Profile);
        }
    }

    private void BtnDisconnect_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button btn && btn.Tag is HostItemViewModel vm)
        {
            HostDisconnectRequested?.Invoke(vm.Profile);
        }
    }

    private void MenuDisconnect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is HostItemViewModel vm)
        {
            HostDisconnectRequested?.Invoke(vm.Profile);
        }
    }

    private void BtnEdit_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button btn && btn.Tag is HostItemViewModel vm)
        {
            HostEditRequested?.Invoke(vm.Profile);
        }
    }

    private void MenuEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is HostItemViewModel vm)
        {
            HostEditRequested?.Invoke(vm.Profile);
        }
    }

    private void MenuDuplicate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is HostItemViewModel vm)
        {
            HostDuplicateRequested?.Invoke(vm.Profile);
        }
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button btn && btn.Tag is HostItemViewModel vm)
        {
            HostDeleteRequested?.Invoke(vm.Profile);
        }
    }

    private void MenuDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is HostItemViewModel vm)
        {
            HostDeleteRequested?.Invoke(vm.Profile);
        }
    }

    private async void BtnCheckServerStatus_Click(object sender, RoutedEventArgs e)
    {
        if (_isCheckingServerStatus)
        {
            _pingCts?.Cancel();
            return;
        }

        await CheckAllHostsStatusAsync();
    }

    public async Task CheckAllHostsStatusAsync()
    {
        if (_isCheckingServerStatus) return;

        // Every host not in use, from the full list (not only what the current search shows)
        var targets = _rawHosts
            .Where(h => !_sessionStates.TryGetValue(h.Id, out var status) ||
                        !SessionStatus.HidesServerCheck(status.Indicator))
            .Select(h => (h.Id, h.Host, Port: h.Mode == ConnectionMode.Live ? h.AgentPort : h.Port > 0 ? h.Port : 3389))
            .ToList();

        if (targets.Count == 0) return;

        _isCheckingServerStatus = true;
        _pingCts = new CancellationTokenSource();
        var token = _pingCts.Token;

        TxtCheckServerIcon.Text = "⏳";
        TxtCheckServerStatus.Text = $"확인 중... (0/{targets.Count})";
        BtnCheckServerStatus.ToolTip = "클릭하여 점검을 중지합니다.";

        foreach (var target in targets)
        {
            SetPingStatus(target.Id, HostPingStatus.Checking);
        }

        int completed = 0;
        using var semaphore = new SemaphoreSlim(4);

        try
        {
            // Started from the UI thread, so every continuation below resumes there
            var tasks = targets.Select(async target =>
            {
                await semaphore.WaitAsync(token);
                try
                {
                    bool isOnline = await CheckHostReachableAsync(target.Host, target.Port, token);
                    if (token.IsCancellationRequested) return;

                    SetPingStatus(target.Id, isOnline ? HostPingStatus.Online : HostPingStatus.Offline);
                    completed++;
                    TxtCheckServerStatus.Text = $"확인 중... ({completed}/{targets.Count})";
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) { }
        finally
        {
            _isCheckingServerStatus = false;
            _pingCts?.Dispose();
            _pingCts = null;

            TxtCheckServerIcon.Text = "⚡";
            TxtCheckServerStatus.Text = "서버 상태 체크";
            BtnCheckServerStatus.ToolTip = "연결되지 않은 호스트의 온라인/오프라인 상태를 Ping 및 포트 점검합니다.";

            foreach (var target in targets)
            {
                if (_pingStatuses.TryGetValue(target.Id, out var status) && status == HostPingStatus.Checking)
                {
                    SetPingStatus(target.Id, HostPingStatus.None);
                }
            }
        }
    }

    /// <summary>Records a server-check result (kept across list rebuilds) and shows it on the current row.</summary>
    private void SetPingStatus(Guid hostId, HostPingStatus status)
    {
        if (status == HostPingStatus.None)
        {
            _pingStatuses.Remove(hostId);
        }
        else
        {
            _pingStatuses[hostId] = status;
        }

        UpdateHostItemInTree(_rootTreeItems, hostId, item => item.PingStatus = status);
    }

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(1500);

    private static async Task<bool> CheckHostReachableAsync(string host, int port, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;

        // 1. RDP port; the time limit includes the name lookup
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ProbeTimeout);
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(host, port, timeout.Token).AsTask().WaitAsync(timeout.Token);
            return true;
        }
        catch { }

        if (ct.IsCancellationRequested) return false;

        // 2. ICMP ping (WaitAsync bounds a slow name lookup, which the ping itself does not time out)
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(host, ProbeTimeout, cancellationToken: ct)
                .WaitAsync(ProbeTimeout + ProbeTimeout, ct);
            return reply.Status == IPStatus.Success;
        }
        catch
        {
            return false;
        }
    }
}

public class HostGroupViewModel : INotifyPropertyChanged
{
    private bool _isExpanded;

    public HostGroup Group { get; }
    public Guid Id => Group.Id;
    public string GroupName => Group.Name;
    public Guid? ParentId => Group.ParentId;

    public ObservableCollection<object> Children { get; }

    /// <summary>Counted once: the tree is rebuilt, not edited in place, when hosts change.</summary>
    public int TotalHostCount { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public HostGroupViewModel(HostGroup group, bool isExpanded, IEnumerable<object> children)
    {
        Group = group;
        _isExpanded = isExpanded;
        Children = new ObservableCollection<object>(children);
        TotalHostCount = Children.Sum(child => child switch
        {
            HostItemViewModel => 1,
            HostGroupViewModel subGroup => subGroup.TotalHostCount,
            _ => 0
        });
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded != value)
            {
                _isExpanded = value;
                OnPropertyChanged(nameof(IsExpanded));
                OnPropertyChanged(nameof(ArrowIcon));
            }
        }
    }

    public string ArrowIcon => _isExpanded ? "▼" : "▶";
    public string HostCountText => $"({TotalHostCount})";

    private void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

public enum HostPingStatus
{
    None = 0,
    Checking = 1,
    Online = 2,
    Offline = 3
}

public class HostItemViewModel : INotifyPropertyChanged
{
    // Shared, frozen brushes: bindings read these often, so nothing is allocated per read
    private static readonly Brush ConnectedBrush = Frozen(Color.FromRgb(0x4C, 0xAF, 0x50));   // 초록색
    private static readonly Brush ConnectingBrush = Frozen(Color.FromRgb(0xFF, 0x98, 0x00));  // 주황색
    private static readonly Brush ErrorBrush = Frozen(Color.FromRgb(0xF4, 0x43, 0x36));       // 빨간색
    private static readonly Brush CheckingBrush = Frozen(Color.FromRgb(0xFF, 0xC1, 0x07));    // 반짝이는 황색(골드)
    private static readonly Brush OnlineBrush = Frozen(Color.FromRgb(0x00, 0x7A, 0xCC));      // 파란색 (연결 가능/온라인)
    private static readonly Brush OfflineBrush = Frozen(Color.FromRgb(0x75, 0x75, 0x75));     // 회색 (종료됨/오프라인)
    private static readonly Brush ActiveBackgroundBrush = Frozen(Color.FromRgb(0x0E, 0x3A, 0x5D));
    private static readonly Brush ActiveBorderBrush = Frozen(Color.FromRgb(0x00, 0x7A, 0xCC));
    private static readonly Brush DefaultTagBrush = Frozen(Color.FromRgb(0x21, 0x96, 0xF3));
    private static readonly Dictionary<string, Brush> TagBrushCache = new(StringComparer.OrdinalIgnoreCase);

    private HostProfile _profile;
    private Brush _colorBrush;
    private SessionStatus _status;
    private bool _isActive;
    private HostPingStatus _pingStatus;

    public event PropertyChangedEventHandler? PropertyChanged;

    public HostItemViewModel(HostProfile profile, SessionStatus status, bool isActive = false, HostPingStatus pingStatus = HostPingStatus.None)
    {
        _profile = profile;
        _colorBrush = GetTagBrush(profile.ColorTag);
        _status = status;
        _isActive = isActive;
        // A host in use shows its session state, not an old server-check result
        _pingStatus = SessionStatus.HidesServerCheck(status.Indicator) ? HostPingStatus.None : pingStatus;
    }

    private SessionIndicator Indicator => _status.Indicator;

    public HostProfile Profile
    {
        get => _profile;
        set
        {
            _profile = value;
            _colorBrush = GetTagBrush(value.ColorTag);
            OnPropertyChanged(nameof(Profile));
            OnPropertyChanged(nameof(Id));
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(HostAddress));
            OnPropertyChanged(nameof(HasNotes));
            OnPropertyChanged(nameof(NameToolTip));
            OnPropertyChanged(nameof(LiveTagVisibility));
            OnPropertyChanged(nameof(OtherModeMenuText));
            OnPropertyChanged(nameof(ColorBrush));
            OnPropertyChanged(nameof(StatusBrush));
            OnPropertyChanged(nameof(StatusTooltip));
        }
    }

    public Guid Id => _profile.Id;
    public string Name => _profile.Name;
    public string HostAddress => _profile.Mode == ConnectionMode.Live
        ? $"{_profile.Host}:{_profile.AgentPort} (라이브)"
        : _profile.Port == 3389 ? _profile.Host : $"{_profile.Host}:{_profile.Port}";

    public bool HasNotes => !string.IsNullOrWhiteSpace(_profile.Notes);

    /// <summary>The address, followed by the memo when there is one.</summary>
    public string NameToolTip => HasNotes ? $"{HostAddress}\n\n{_profile.Notes}" : HostAddress;

    public Visibility LiveTagVisibility => _profile.Mode == ConnectionMode.Live ? Visibility.Visible : Visibility.Collapsed;

    public string OtherModeMenuText => _profile.Mode == ConnectionMode.Live ? "🖥 RDP로 열기" : "📡 라이브로 열기 (원격 도구)";

    public Brush ColorBrush => _colorBrush;

    public SessionStatus Status
    {
        get => _status;
        set
        {
            if (_status != value)
            {
                _status = value;
                OnPropertyChanged(nameof(Status));
                OnPropertyChanged(nameof(StatusBrush));
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StatusTooltip));
                OnPropertyChanged(nameof(CanConnect));
                OnPropertyChanged(nameof(CanDisconnect));
                OnPropertyChanged(nameof(UpdatingBadgeVisibility));
                OnPropertyChanged(nameof(IsStatusBlinking));

                if (_status.State == SessionState.Connected)
                {
                    // Through the property, so the "checking" blink and its dependents update too
                    PingStatus = HostPingStatus.None;
                }
            }
        }
    }

    public HostPingStatus PingStatus
    {
        get => _pingStatus;
        set
        {
            if (_pingStatus != value)
            {
                _pingStatus = value;
                OnPropertyChanged(nameof(PingStatus));
                OnPropertyChanged(nameof(IsCheckingStatus));
                OnPropertyChanged(nameof(IsStatusBlinking));
                OnPropertyChanged(nameof(StatusBrush));
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StatusTooltip));
            }
        }
    }

    public bool IsCheckingStatus => _pingStatus == HostPingStatus.Checking;

    /// <summary>The status dot blinks while the server check runs or the remote agent updates.</summary>
    public bool IsStatusBlinking => IsCheckingStatus || Indicator == SessionIndicator.UpdatingAgent;

    public Visibility UpdatingBadgeVisibility =>
        Indicator == SessionIndicator.UpdatingAgent ? Visibility.Visible : Visibility.Collapsed;

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive != value)
            {
                _isActive = value;
                OnPropertyChanged(nameof(IsActive));
                OnPropertyChanged(nameof(ItemBackground));
                OnPropertyChanged(nameof(ItemBorderBrush));
            }
        }
    }

    public Brush StatusBrush
    {
        get
        {
            // 1. 이미 연결 중이거나 연결된 상태(원격 도구 업데이트 포함)는 세션 상태 색상 우선
            switch (Indicator)
            {
                case SessionIndicator.Connected: return ConnectedBrush;
                case SessionIndicator.Connecting or SessionIndicator.Reconnecting or SessionIndicator.UpdatingAgent: return ConnectingBrush;
                case SessionIndicator.Error: return ErrorBrush;
            }

            // 2. 비연결 호스트에 대한 서버 상태 점검 결과 반영
            return _pingStatus switch
            {
                HostPingStatus.Checking => CheckingBrush,
                HostPingStatus.Online => OnlineBrush,
                HostPingStatus.Offline => OfflineBrush,
                _ => _colorBrush // 미확인: 기본 프로필 색상 태그
            };
        }
    }

    public string StatusText => Indicator switch
    {
        SessionIndicator.Connected => "연결됨",
        SessionIndicator.Connecting => "연결 중...",
        SessionIndicator.Reconnecting => "재연결 중...",
        SessionIndicator.UpdatingAgent => "업데이트 중...",
        SessionIndicator.Error => "오류",
        _ => _pingStatus switch
        {
            HostPingStatus.Checking => "확인 중...",
            HostPingStatus.Online => "온라인",
            HostPingStatus.Offline => "오프라인",
            _ => "연결 안 됨"
        }
    };

    public string StatusTooltip => Indicator switch
    {
        SessionIndicator.Connected => $"{Name}: 연결됨",
        SessionIndicator.Connecting => $"{Name}: 연결 중...",
        SessionIndicator.Reconnecting => $"{Name}: 재연결 중...",
        SessionIndicator.UpdatingAgent => $"{Name}: 원격 도구 업데이트 중... (끝나면 자동으로 연결)",
        SessionIndicator.Error => $"{Name}: 연결 오류",
        _ => _pingStatus switch
        {
            HostPingStatus.Checking => $"{Name}: 서버 상태 확인 중... (Ping/Port)",
            HostPingStatus.Online => $"{Name}: 온라인 (연결 가능)",
            HostPingStatus.Offline => $"{Name}: 오프라인 (PC 종료 또는 응답 없음)",
            _ => $"{Name} ({HostAddress})"
        }
    };

    // An update connects on its own when it ends: offer only to stop it
    public Visibility CanConnect => Indicator is SessionIndicator.Connected or SessionIndicator.UpdatingAgent
        ? Visibility.Collapsed : Visibility.Visible;
    public Visibility CanDisconnect => Indicator is SessionIndicator.Connected or SessionIndicator.Connecting
        or SessionIndicator.Reconnecting or SessionIndicator.UpdatingAgent
        ? Visibility.Visible : Visibility.Collapsed;

    public Brush ItemBackground => _isActive ? ActiveBackgroundBrush : Brushes.Transparent;
    public Brush ItemBorderBrush => _isActive ? ActiveBorderBrush : Brushes.Transparent;

    /// <summary>Parses a color tag once per distinct value; invalid tags fall back to the default blue.</summary>
    private static Brush GetTagBrush(string? colorTag)
    {
        if (string.IsNullOrWhiteSpace(colorTag)) return DefaultTagBrush;
        if (TagBrushCache.TryGetValue(colorTag, out var cached)) return cached;

        Brush brush;
        try
        {
            brush = Frozen((Color)ColorConverter.ConvertFromString(colorTag));
        }
        catch (Exception ex) when (ex is FormatException or NotSupportedException)
        {
            brush = DefaultTagBrush;
        }

        TagBrushCache[colorTag] = brush;
        return brush;
    }

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>Collapses an element while the sidebar is in compact (narrow) mode.</summary>
public class HideWhenCompactConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}
