using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace SaruCodex.App;

/// <summary>Preserves the selected sort and column identity when refreshed records replace the view.</summary>
public sealed class ChatGridController
{
    public const string UpdatedMember = "Record.UpdatedAt";
    private readonly DataGrid _grid;
    private readonly DataGridColumn _stateColumn;
    private ChatRow[] _rows = Array.Empty<ChatRow>();
    private ListCollectionView _view;
    private string _sortMember = UpdatedMember;
    private ListSortDirection _sortDirection = ListSortDirection.Descending;
    private bool? _pendingSearchBoundary;

    public ChatGridController(DataGrid grid, DataGridColumn stateColumn)
    {
        _grid = grid;
        _stateColumn = stateColumn;
        _view = new ListCollectionView(_rows);
        _grid.ItemsSource = _view;
        _grid.Sorting += (_, e) =>
        {
            e.Handled = true;
            SortBy(e.Column.SortMemberPath, e.Column.SortDirection == ListSortDirection.Ascending
                ? ListSortDirection.Descending : ListSortDirection.Ascending);
        };
        ApplySort();
    }

    public void SetRows(ChatRow[] rows)
    {
        if (_rows.SequenceEqual(rows)) return;
        var selectedId = (_grid.SelectedItem as ChatRow)?.Record.Key;
        var restoreFocus = _grid.IsKeyboardFocusWithin && Window.GetWindow(_grid)?.IsActive == true;
        _rows = rows;
        _view = new ListCollectionView(rows);
        _grid.ItemsSource = _view;
        ApplySort();
        if (selectedId is not null) _grid.SelectedItem = rows.FirstOrDefault(row => row.Record.Key == selectedId);
        if (restoreFocus) FocusSelectedRow();
    }

    public void SortBy(string member, ListSortDirection direction)
    {
        if (!_grid.Columns.Any(column => column.CanUserSort && column.SortMemberPath == member && column.Visibility == Visibility.Visible)) return;
        _sortMember = member;
        _sortDirection = direction;
        ApplySort();
    }

    public void RequestSearchNavigation(bool last) => _pendingSearchBoundary = last;

    public void CancelSearchNavigation() => _pendingSearchBoundary = null;

    public void CompleteSearchNavigation(bool searchHasFocus)
    {
        var last = _pendingSearchBoundary;
        _pendingSearchBoundary = null;
        if (!searchHasFocus || last is null || _grid.Items.Count == 0) return;
        FocusItem(_grid.Items[last.Value ? _grid.Items.Count - 1 : 0]);
    }

    public bool FocusSelectedRow() => _grid.Items.Count > 0 && FocusItem(_grid.SelectedItem ?? _grid.Items[0]);

    private bool FocusItem(object item)
    {
        var column = _grid.Columns.FirstOrDefault(column => column.Visibility == Visibility.Visible
            && column.SortMemberPath == nameof(ChatRow.Title));
        if (column is null) return false;
        _grid.SelectedItem = item;
        _grid.CurrentCell = new DataGridCellInfo(item, column);
        _grid.ScrollIntoView(item, column);
        _grid.UpdateLayout();
        _grid.Focus();
        // Focus the title cell rather than the pin button or a previously current cell.
        if (_grid.ItemContainerGenerator.ContainerFromItem(item) is DataGridRow row)
            FindCell(row, column)?.Focus();
        return true;
    }

    private static DataGridCell? FindCell(DependencyObject parent, DataGridColumn column)
    {
        if (parent is DataGridCell cell) return cell.Column == column ? cell : null;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindCell(VisualTreeHelper.GetChild(parent, i), column) is { } match) return match;
        return null;
    }

    private void ApplySort()
    {
        using (_view.DeferRefresh())
        {
            _view.SortDescriptions.Clear();
            _view.SortDescriptions.Add(new SortDescription(nameof(ChatRow.IsPinned), ListSortDirection.Descending));
            _view.SortDescriptions.Add(new SortDescription(_sortMember, _sortDirection));
            _view.SortDescriptions.Add(new SortDescription("Record.Key", ListSortDirection.Ascending));
        }
        foreach (var column in _grid.Columns)
            column.SortDirection = column.SortMemberPath == _sortMember ? _sortDirection : null;
    }

    public void SetRuntimeAvailability(bool available)
    {
        _stateColumn.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        if (!available && _sortMember == _stateColumn.SortMemberPath)
        {
            _sortMember = UpdatedMember;
            _sortDirection = ListSortDirection.Descending;
            ApplySort();
        }
    }

    public void RestoreColumnWidths(IReadOnlyDictionary<string, double>? widths, double[]? legacyWidths)
    {
        // Old positional layout: status, title, folder, preview, updated, kind.
        // Migrate only retained identities. Removed folder/preview/kind widths cannot shift to another column.
        if (widths is null && legacyWidths?.Length == 6)
            widths = new Dictionary<string, double>
            {
                ["Status"] = legacyWidths[0], ["Title"] = legacyWidths[1],
                [UpdatedMember] = legacyWidths[4]
            };
        if (widths is null) return;
        foreach (var column in _grid.Columns)
            if (column.CanUserResize && widths.TryGetValue(column.SortMemberPath, out var width) && double.IsFinite(width) && width >= 60)
                column.Width = new DataGridLength(Math.Min(1500, width));
    }

    public Dictionary<string, double> CaptureColumnWidths() => _grid.Columns
        .Where(column => column.CanUserResize && double.IsFinite(column.ActualWidth) && column.ActualWidth >= 60)
        .ToDictionary(column => column.SortMemberPath, column => column.ActualWidth, StringComparer.Ordinal);
}
