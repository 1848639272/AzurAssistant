using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AzurAssistant.UI;

/// <summary>Shows an insertion point and applies reordering at drop time while keeping the list virtualized.</summary>
public sealed class RouteDragList : ListBox
{
    private const string DragFormat = "AzurAssistant.RouteRow";
    internal static readonly object SelectionDragHandle = new();
    private const double EdgeSize = 44;
    private readonly DispatcherTimer _scrollTimer;
    private Point _start;
    private Point _pointer;
    private int _source = -1;
    private int _destination = -1;
    private int _insertion = -1;
    private int _dragCount;
    private object? _dragItem;
    private ScrollViewer? _scroll;
    private ScrollContentPresenter? _viewport;
    private DragPreview? _preview;

    public static readonly DependencyProperty CanReorderProperty =
        DependencyProperty.Register(nameof(CanReorder), typeof(bool), typeof(RouteDragList));

    public bool CanReorder
    {
        get => (bool)GetValue(CanReorderProperty);
        set => SetValue(CanReorderProperty, value);
    }

    public event Action<int, int>? Reordered;
    internal event Action<int>? SelectionDropped;

    public RouteDragList()
    {
        AllowDrop = true;
        SetValue(VirtualizingPanel.IsVirtualizingProperty, true);
        SetValue(VirtualizingPanel.VirtualizationModeProperty, VirtualizationMode.Recycling);
        SetValue(VirtualizingPanel.ScrollUnitProperty, ScrollUnit.Pixel);
        SetValue(ScrollViewer.CanContentScrollProperty, true);
        _scrollTimer = new DispatcherTimer(DispatcherPriority.Input)
        { Interval = TimeSpan.FromMilliseconds(40) };
        _scrollTimer.Tick += (_, _) => ScrollAtEdge();
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        _source = -1;
        if (!CanReorder || e.OriginalSource is not DependencyObject source
            || ContainerFromElement(this, source) is not ListBoxItem row) return;
        if (SelectionDropped is not null)
        {
            if (Keyboard.Modifiers != ModifierKeys.None) return;
            for (var node = source; node is not null && node != row; node = ParentOf(node))
            {
                if (node is not FrameworkElement element || !ReferenceEquals(element.Tag, SelectionDragHandle)) continue;
                _source = ItemContainerGenerator.IndexFromContainer(row);
                if (!row.IsSelected) SelectedIndex = _source;
                _start = e.GetPosition(this);
                // A plain click on an already selected handle keeps the block selected for dragging.
                e.Handled = true;
                return;
            }
            return;
        }
        for (var node = source; node is not null && node != row; node = ParentOf(node))
        {
            if (node is ButtonBase or ScrollBar) return;
            if (node is TextBoxBase)
            {
                SelectedIndex = ItemContainerGenerator.IndexFromContainer(row);
                return;
            }
        }
        _source = ItemContainerGenerator.IndexFromContainer(row);
        _start = e.GetPosition(this);
    }

    private static DependencyObject? ParentOf(DependencyObject item) => item is Visual
        ? VisualTreeHelper.GetParent(item) : LogicalTreeHelper.GetParent(item);

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        if (_preview is not null || !CanReorder || _source < 0 || e.LeftButton != MouseButtonState.Pressed) return;
        var position = e.GetPosition(this);
        if (Math.Abs(position.X - _start.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(position.Y - _start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        if (ItemContainerGenerator.ContainerFromIndex(_source) is not ListBoxItem row
            || AdornerLayer.GetAdornerLayer(this) is not { } layer) return;
        _scroll = Descendant<ScrollViewer>(this);
        _viewport = _scroll is null ? null : Descendant<ScrollContentPresenter>(_scroll);
        if (_viewport is null) return;

        var dpi = VisualTreeHelper.GetDpi(row);
        var image = new RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(row.ActualWidth * dpi.DpiScaleX)),
            Math.Max(1, (int)Math.Ceiling(row.ActualHeight * dpi.DpiScaleY)), dpi.PixelsPerInchX, dpi.PixelsPerInchY,
            PixelFormats.Pbgra32);
        image.Render(row);
        image.Freeze();
        _dragCount = Items.Count;
        _dragItem = Items[_source];
        var offset = _start - row.TranslatePoint(new Point(), this);
        _preview = new DragPreview(this, image, offset) { IsHitTestVisible = false };
        layer.Add(_preview);
        try { DragDrop.DoDragDrop(this, new DataObject(DragFormat, this), DragDropEffects.Move); }
        finally
        {
            _scrollTimer.Stop();
            layer.Remove(_preview);
            _preview = null;
            _scroll = null;
            _viewport = null;
            _dragItem = null;
            _source = _destination = _insertion = -1;
        }
    }

    protected override void OnPreviewDragOver(DragEventArgs e)
    {
        if (!OwnDrag(e)) { base.OnPreviewDragOver(e); return; }
        _pointer = e.GetPosition(this);
        UpdateTarget();
        if (_destination >= 0) _scrollTimer.Start();
        else _scrollTimer.Stop();
        e.Effects = _destination >= 0 ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    protected override void OnPreviewDragLeave(DragEventArgs e)
    {
        base.OnPreviewDragLeave(e);
        if (!OwnDrag(e) || new Rect(RenderSize).Contains(e.GetPosition(this))) return;
        _scrollTimer.Stop();
        _preview?.Update(null, null);
    }

    protected override void OnPreviewDrop(DragEventArgs e)
    {
        if (!OwnDrag(e)) { base.OnPreviewDrop(e); return; }
        _pointer = e.GetPosition(this);
        UpdateTarget();
        if (_destination >= 0)
        {
            if (SelectionDropped is { } dropSelection) dropSelection(_insertion);
            else if (_destination != _source) Reordered?.Invoke(_source, _destination);
        }
        e.Effects = _destination >= 0 ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private bool OwnDrag(DragEventArgs e) => _preview is not null
        && ReferenceEquals(e.Data.GetData(DragFormat, autoConvert: false), this);

    private void UpdateTarget()
    {
        _destination = _insertion = -1;
        _preview?.Update(null, null);
        if (_viewport is null || !CanReorder || Items.Count != _dragCount
            || !ReferenceEquals(Items[_source], _dragItem)) return;
        var origin = _viewport.TranslatePoint(new Point(), this);
        var view = new Rect(origin, _viewport.RenderSize);
        if (!view.Contains(_pointer)) return;

        ListBoxItem? row = null;
        if (InputHitTest(_pointer) is DependencyObject hit) row = ContainerFromElement(this, hit) as ListBoxItem;
        // A row can have transparent space to the right of its content or below the last item.
        if (row is null && Descendant<VirtualizingStackPanel>(_viewport) is { } panel)
        {
            double closest = double.PositiveInfinity;
            foreach (var child in panel.Children.OfType<ListBoxItem>())
            {
                var y = child.TranslatePoint(new Point(), this).Y;
                if (y >= view.Bottom || y + child.ActualHeight <= view.Top) continue;
                var distance = Math.Abs(_pointer.Y - (y + child.ActualHeight / 2));
                if (distance >= closest) continue;
                closest = distance;
                row = child;
            }
        }
        if (row is null) return;
        var index = ItemContainerGenerator.IndexFromContainer(row);
        if (index < 0) return;
        var top = row.TranslatePoint(new Point(), this).Y;
        var after = _pointer.Y >= top + row.ActualHeight / 2;
        _insertion = index + (after ? 1 : 0);
        _destination = _insertion <= _source ? _insertion : _insertion - 1;
        _destination = Math.Clamp(_destination, 0, Items.Count - 1);
        var line = Math.Clamp(after ? top + row.ActualHeight : top, view.Top, Math.Max(view.Top, view.Bottom - 2));
        _preview?.Update(_pointer, new Rect(view.Left, line, view.Width, 2));
    }

    private void ScrollAtEdge()
    {
        if (_viewport is null || _scroll is null) return;
        var position = TranslatePoint(_pointer, _viewport);
        var height = _viewport.ActualHeight;
        var edge = Math.Min(EdgeSize, height / 3);
        if (position.X < 0 || position.X > _viewport.ActualWidth || position.Y < 0 || position.Y > height || edge <= 0)
        { _scrollTimer.Stop(); return; }
        var edgeDepth = position.Y < edge ? position.Y - edge : Math.Max(0, position.Y - (height - edge));
        if (edgeDepth == 0) return;
        var offset = Math.Clamp(_scroll.VerticalOffset + edgeDepth * 0.9, 0, _scroll.ScrollableHeight);
        if (offset == _scroll.VerticalOffset) return;
        _scroll.ScrollToVerticalOffset(offset);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_preview is not null) UpdateTarget();
        }));
    }

    private static T? Descendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            if (Descendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private sealed class DragPreview(RouteDragList list, BitmapSource bitmap, Vector offset) : Adorner(list)
    {
        private Point? _position;
        private Rect? _line;

        public void Update(Point? position, Rect? line)
        {
            _position = position;
            _line = line;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (_position is not { } position || _line is not { } line) return;
            drawingContext.PushClip(new RectangleGeometry(new Rect(list.RenderSize)));
            drawingContext.PushOpacity(0.7);
            drawingContext.DrawImage(bitmap, new Rect(position - offset, new Size(bitmap.Width, bitmap.Height)));
            drawingContext.Pop();
            drawingContext.DrawRectangle(list.TryFindResource("DropIndicatorBrush") as Brush ?? Brushes.Teal, null, line);
            drawingContext.Pop();
        }
    }
}
