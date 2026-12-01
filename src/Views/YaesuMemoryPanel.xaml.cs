using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using DualRigControl.ViewModels;
using DualRigControl.Localization;

namespace DualRigControl.Views;

/// <summary>Le memorie della FT-991A; riordino con la maniglia o con Alt e le frecce, come nelle schede Icom.</summary>
public partial class YaesuMemoryPanel : UserControl
{
    private YaesuMemory? _gripItem;
    private Point _gripStart;
    private long _lastDragScroll;

    public YaesuMemoryPanel() => InitializeComponent();

    private YaesuViewModel? Model => DataContext as YaesuViewModel;

    /// <summary>La scheda aperta (0 PC, 1 radio, 2 porte CAT).</summary>
    public void ShowTab(int index)
    {
        if (index >= 0 && index < Tabs.Items.Count) Tabs.SelectedIndex = index;
    }

    private void RecallPcClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: YaesuMemory item } || Model == null) return;
        Model.SelectedMemory = item;
        Model.Recall(item);
    }

    // Doppio clic sulle colonne non modificabili = richiama; su nome, gruppo e note = modifica.
    private void PcMemoryDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var cell = MemoryPanel.Ancestor<DataGridCell>(e.OriginalSource);
        // Le prime due colonne (maniglia e ▶) hanno il proprio comando.
        if (cell is { Column.IsReadOnly: true, DataContext: YaesuMemory item } && cell.Column.DisplayIndex > 1) Model?.Recall(item);
    }

    private void RadioMemoryDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Solo sul contenuto di una riga, non sull'intestazione.
        if (MemoryPanel.Ancestor<DataGridRow>(e.OriginalSource) is { Item: YaesuRadioMemory memory }) Model?.RecallChannel(memory);
    }

    // ---------- File CSV ----------

    private void ImportClicked(object sender, RoutedEventArgs e)
    {
        if (Model == null) return;
        var dialog = new OpenFileDialog { Filter = L.T("File CSV|*.csv|Tutti i file|*.*") };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) Model.ImportPcMemories(dialog.FileName);
    }

    private void ExportClicked(object sender, RoutedEventArgs e)
    {
        if (Model == null) return;
        var dialog = new SaveFileDialog { Filter = L.T("File CSV|*.csv"), FileName = $"memorie-{Model.Device.DataKey}.csv" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) Model.ExportPcMemories(dialog.FileName);
    }

    private void ExportRadioClicked(object sender, RoutedEventArgs e)
    {
        if (Model == null) return;
        if (!Model.RadioMemories.Any(m => m.HasData))
        {
            Model.Status = L.T("Prima leggi le memorie dalla radio.");
            return;
        }
        var dialog = new SaveFileDialog { Filter = L.T("File CSV (*.csv)|*.csv"), FileName = $"memorie-{Model.Device.DataKey}-radio.csv" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) Model.ExportRadioMemories(dialog.FileName);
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
        if (Model == null) return;
        FinishEditing();
        var item = Model.SelectedMemory;
        if (Model.MovePcMemory(item, move) && item != null) Show(item);
    }

    /// <summary>Tiene in vista la memoria spostata e la lascia attiva, così si può continuare con la tastiera.</summary>
    private void Show(YaesuMemory item)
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

    private void GripPressed(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: YaesuMemory item } || Model == null) return;
        FinishEditing();
        Model.SelectedMemory = item;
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
        try { DragDrop.DoDragDrop(PcGrid, new DataObject(typeof(YaesuMemory), item), DragDropEffects.Move); }
        finally { DropLine.Visibility = Visibility.Collapsed; }
    }

    /// <summary>La riga sotto il mouse; sotto l'ultima riga si intende «in fondo».</summary>
    private DataGridRow? DropRow(DragEventArgs e, out bool after)
    {
        after = false;
        var row = MemoryPanel.Ancestor<DataGridRow>(e.OriginalSource);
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
        if (e.Data.GetData(typeof(YaesuMemory)) is not YaesuMemory || Model == null) return;

        // Vicino ai bordi l'elenco scorre, per portare una memoria lontano.
        var y = e.GetPosition(PcGrid).Y;
        if (Environment.TickCount64 - _lastDragScroll > 90 && MemoryPanel.Descendant<ScrollViewer>(PcGrid) is { } scroller)
        {
            _lastDragScroll = Environment.TickCount64;
            if (y < 40) scroller.LineUp();
            else if (y > PcGrid.ActualHeight - 22) scroller.LineDown();
        }

        if (DropRow(e, out var after) is not { Item: YaesuMemory } row) return;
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
        if (e.Data.GetData(typeof(YaesuMemory)) is not YaesuMemory item || Model == null) return;
        if (DropRow(e, out var after) is { Item: YaesuMemory target } && Model.MovePcMemory(item, target, after)) Show(item);
    }
}
