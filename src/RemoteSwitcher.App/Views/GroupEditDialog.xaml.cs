using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using RemoteSwitcher.Core.Models;

namespace RemoteSwitcher.App.Views;

public partial class GroupEditDialog : Window
{
    public class GroupComboItem
    {
        public Guid? Id { get; set; }
        public string DisplayText { get; set; } = string.Empty;
    }

    private readonly HostGroup? _editingGroup;
    private readonly IReadOnlyList<HostGroup> _allGroups;

    public HostGroup? ResultGroup { get; private set; }

    public GroupEditDialog(IReadOnlyList<HostGroup> allGroups, HostGroup? editingGroup = null, Guid? defaultParentId = null)
    {
        InitializeComponent();
        _allGroups = allGroups;
        _editingGroup = editingGroup;

        TxtTitle.Text = editingGroup == null ? "새 그룹 추가" : "그룹 수정";

        PopulateParentCombo(defaultParentId);

        if (editingGroup != null)
        {
            TxtGroupName.Text = editingGroup.Name;
            CmbParentGroup.SelectedValue = editingGroup.ParentId;
        }
    }

    private void PopulateParentCombo(Guid? defaultParentId)
    {
        var items = new List<GroupComboItem>
        {
            new() { Id = null, DisplayText = "(최상위 / 루트 그룹)" }
        };

        // If editing, find all descendants to avoid circular parenting
        var invalidParentIds = new HashSet<Guid>();
        if (_editingGroup != null)
        {
            invalidParentIds.Add(_editingGroup.Id);
            bool added;
            do
            {
                added = false;
                foreach (var g in _allGroups)
                {
                    if (g.ParentId.HasValue && invalidParentIds.Contains(g.ParentId.Value) && !invalidParentIds.Contains(g.Id))
                    {
                        invalidParentIds.Add(g.Id);
                        added = true;
                    }
                }
            } while (added);
        }

        // Build hierarchical path display
        void AddChildren(Guid? parentId, string prefix)
        {
            var children = _allGroups
                .Where(g => g.ParentId == parentId && !invalidParentIds.Contains(g.Id))
                .OrderBy(g => g.Order)
                .ThenBy(g => g.Name);

            foreach (var child in children)
            {
                string displayText = string.IsNullOrEmpty(prefix) ? $"📁 {child.Name}" : $"{prefix} > 📁 {child.Name}";
                items.Add(new GroupComboItem { Id = child.Id, DisplayText = displayText });
                AddChildren(child.Id, string.IsNullOrEmpty(prefix) ? child.Name : $"{prefix} > {child.Name}");
            }
        }

        AddChildren(null, string.Empty);
        CmbParentGroup.ItemsSource = items;

        if (defaultParentId.HasValue && items.Any(i => i.Id == defaultParentId.Value))
        {
            CmbParentGroup.SelectedValue = defaultParentId.Value;
        }
        else
        {
            CmbParentGroup.SelectedValue = null;
        }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        TxtGroupName.Focus();
        TxtGroupName.SelectAll();
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        string name = TxtGroupName.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            TxtError.Text = "그룹 이름을 입력해주세요.";
            ErrorBorder.Visibility = Visibility.Visible;
            TxtGroupName.Focus();
            return;
        }

        Guid? selectedParentId = (Guid?)CmbParentGroup.SelectedValue;

        var group = _editingGroup ?? new HostGroup();
        group.Name = name;
        group.ParentId = selectedParentId;

        ResultGroup = group;
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
