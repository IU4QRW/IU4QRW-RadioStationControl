using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DualRigControl.ViewModels;

namespace DualRigControl.Views;

public partial class MemoryPanel : UserControl
{
    private PcMemoryItem? _gripItem;
    private Point _gripStart;
    private long _lastDragScroll;

    public MemoryPanel() => InitializeComponent();

    private RadioViewModel? Radio => DataContext as RadioViewModel;

    /// <summary>La scheda aperta (0 PC, 1 radio, 2 console).</summary>
    public int SelectedTab
    {
        get => Tabs.SelectedIndex;
        set => Tabs.SelectedIndex = value;
    }

    internal static T? Ancestor<T>(object source) where T : DependencyObject
    {
        var current = source as DependencyObject;
        while (current != null && current is not T)
            current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
        return current as T;
    }

    internal static T? Descendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            if (Descendant<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    private void RecallPcClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PcMemoryItem item } || Radio == null) return;
        Radio.SelectedPcMemory = item;
        Radio.RecallPcMemory(item);
    }

    // Doppio clic sulle colonne non modificabili = richiama; su nome, gruppo e note = modifica.
    private void PcMemoryDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var cell = Ancestor<DataGridCell>(e.OriginalSource);
        // Le prime due colonne (maniglia e ▶) hanno il proprio comando.
        if (cell is { Column.IsReadOnly: true, DataContext: PcMemoryItem item } && cell.Column.DisplayIndex > 1) Radio?.RecallPcMemory(item);
    }

    private async void RadioMemoryDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Radio != null && Ancestor<DataGridRow>(e.OriginalSource) is { Item: RadioMemoryRow row })
            await Radio.RecallRadioMemoryAsync(row);
    }

    // ---------- Riordino ----------

    /// <summary>Chiude l'eventuale casella in modifica: la tabella non si può riordinare mentre si scrive.</summary>
    private void FinishEditing()
    {
        PcGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        PcGrid.CommitEdit(DataGridEditingUnit.Row, true);
    }

    private void MoveClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse<MemoryMove>(tag, out var move)) MoveSelected(move);
    }

    private void MoveSelected(MemoryMove move)
    {
        if (Radio == null) return;
        FinishEditing();
        var item = Radio.SelectedPcMemory;
        if (Radio.MovePcMemory(item, move) && item != null) Show(item);
    }

    /// <summary>Tiene in vista la memoria spostata e la lascia attiva, così si può continuare con la tastiera.</summary>
    private void Show(PcMemoryItem item)
    {
        PcGrid.SelectedItem = item;
        PcGrid.ScrollIntoView(item);
        PcGrid.UpdateLayout();
        if (PcGrid.ItemContainerGenerator.ContainerFromItem(item) is not DataGridRow row) return;
        var column = PcGrid.Columns[2];
        PcGrid.CurrentCell = new DataGridCellInfo(item, column);
        if (column.GetCellContent(row)?.Parent is DataGridCell cell) cell.Focus();
    }

    private void MemoryKeyPressed(object sender, KeyEventArgs e)
    {
        // Con Alt il tasto premuto arriva in SystemKey.
        if (Keyboard.Modifiers != ModifierKeys.Alt) return;
        MemoryMove? move = e.SystemKey switch
        {
            Key.Up => MemoryMove.Up,
            Key.Down => MemoryMove.Down,
            Key.Home => MemoryMove.Top,
            Key.End => MemoryMove.Bottom,
            _ => null,
        };
        if (move == null) return;
        e.Handled = true;
        MoveSelected(move.Value);
    }

    private void RestoreOrderClicked(object sender, RoutedEventArgs e)
    {
        FinishEditing();
        Radio?.RestoreOwnOrder();
        ClearSortArrows();
    }

    private void KeepOrderClicked(object sender, RoutedEventArgs e)
    {
        FinishEditing();
        Radio?.KeepSortedOrder();
        if (Radio is { IsPcSorted: false }) ClearSortArrows();
    }

    private void ClearSortArrows()
    {
        foreach (var column in PcGrid.Columns) column.SortDirection = null;
    }

    private void GripPressed(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PcMemoryItem item } || Radio == null) return;
        FinishEditing();
        Radio.SelectedPcMemory = item;
        _gripItem = item;
        _gripStart = e.GetPosition(PcGrid);
        e.Handled = true;
    }

    private void GripReleased(object sender, MouseButtonEventArgs e) => _gripItem = null;

    private void GripMoved(object sender, MouseEventArgs e)
    {
        if (_gripItem == null) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _gripItem = null;
            return;
        }
        // Un piccolo tremolio del mouse non è un trascinamento.
        var moved = e.GetPosition(PcGrid) - _gripStart;
        if (Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance &&
            Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance) return;
        var item = _gripItem;
        _gripItem = null;
        try { DragDrop.DoDragDrop(PcGrid, new DataObject(typeof(PcMemoryItem), item), DragDropEffects.Move); }
        finally { DropLine.Visibility = Visibility.Collapsed; }
    }

    /// <summary>La riga sotto il mouse; sotto l'ultima riga si intende «in fondo».</summary>
    private DataGridRow? DropRow(DragEventArgs e, out bool after)
    {
        after = false;
        var row = Ancestor<DataGridRow>(e.OriginalSource);
        if (row == null && PcGrid.Items.Count > 0 &&
            PcGrid.ItemContainerGenerator.ContainerFromIndex(PcGrid.Items.Count - 1) is DataGridRow last &&
            e.GetPosition(last).Y > last.ActualHeight)
        {
            after = true;
            return last;
        }
        if (row != null) after = e.GetPosition(row).Y > row.ActualHeight / 2;
        return row;
    }

    private void MemoryDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        DropLine.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(typeof(PcMemoryItem)) is not PcMemoryItem || Radio == null) return;

        // Vicino ai bordi l'elenco scorre, per portare una memoria lontano.
        var y = e.GetPosition(PcGrid).Y;
        if (Environment.TickCount64 - _lastDragScroll > 90 && Descendant<ScrollViewer>(PcGrid) is { } scroller)
        {
            _lastDragScroll = Environment.TickCount64;
            if (y < 40) scroller.LineUp();
            else if (y > PcGrid.ActualHeight - 22) scroller.LineDown();
        }

        if (Radio.IsPcSorted) return;
        if (DropRow(e, out var after) is not { Item: PcMemoryItem } row) return;
        var place = row.TranslatePoint(new Point(0, after ? row.ActualHeight : 0), PcHost);
        DropLine.Margin = new Thickness(0, Math.Max(0, place.Y - 1), 0, 0);
        DropLine.Visibility = Visibility.Visible;
        e.Effects = DragDropEffects.Move;
    }

    private void MemoryDragLeave(object sender, DragEventArgs e) => DropLine.Visibility = Visibility.Collapsed;

    private void MemoryDropped(object sender, DragEventArgs e)
    {
        e.Handled = true;
        DropLine.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(typeof(PcMemoryItem)) is not PcMemoryItem item || Radio == null) return;
        if (DropRow(e, out var after) is { Item: PcMemoryItem target } && Radio.MovePcMemory(item, target, after)) Show(item);
    }
}
