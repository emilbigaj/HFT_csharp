//BEGIN_FILE HFT/Widget/WidgetContainer.axaml.cs
using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Widget;

public enum WidgetResizeEdge
{
    None, Left, Right, Top, Bottom, TopLeft, TopRight, BottomLeft, BottomRight
}

/// A widget's floating frame on the Workspace canvas: title bar, minimise and close buttons, dragging by the title bar and
/// resizing by the edges. Its creator sets its size and position. UI thread, cold path.
public partial class WidgetContainer : UserControl
{
    private const double ResizeBorderThickness = 6;
    private const double TitleBarHeight = 32;
    private const double ContainerMinWidth = 160;
    private const double ContainerMinHeight = 80;

    public IWidget Widget { get; } = null!;

    private bool _isDragging;
    private bool _isResizing;
    private WidgetResizeEdge _resizeEdge;
    private Point _pointerGestureStartPoint;   // where a drag or resize started, on the canvas
    private Rect _pointerGestureStartRect;     // the container's layout rect when it started (GetLayoutRect)
    private double _restoredHeight;            // the height before a minimise, put back by the restore (UI thread)

    public WidgetContainer()
    {
        InitializeComponent();
    }

    public WidgetContainer(IWidget widget)
    {
        Widget = widget ?? throw new ArgumentNullException(nameof(widget));
        InitializeComponent();

        PART_ContentPresenter.Content = widget;
        ShowTitle();

        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top;

        RootEvents();
    }

    /// Shows the widget's title (a ladder's follows its instrument).
    public void ShowTitle() => TitleText.Text = Widget.Title;

    /// Where the container sits on its canvas (an unset position as 0) and its size: as laid out, else as set.
    public Rect GetLayoutRect()
    {
        double left = Canvas.GetLeft(this);
        double top = Canvas.GetTop(this);
        return new Rect(double.IsNaN(left) ? 0 : left, double.IsNaN(top) ? 0 : top, Bounds.Width > 0 ? Bounds.Width : Width, Bounds.Height > 0 ? Bounds.Height : Height);
    }

    private void RootEvents()
    {
        TitleBar.PointerPressed += OnTitleBarPointerPressed;

        this.AddHandler(PointerPressedEvent, OnRootPointerPressed, RoutingStrategies.Bubble, true);
        this.AddHandler(PointerMovedEvent, OnHoverCursorUpdate, RoutingStrategies.Bubble, true);

        this.PointerMoved += OnRootPointerMoved;
        this.PointerReleased += OnRootPointerReleased;
        this.PointerCaptureLost += (_, _) => EndPointerGesture();

        this.AttachedToVisualTree += (_, _) => BringToFront();

        CloseButton.Click += (_, _) => Close();
        MinimizeButton.Click += (_, _) => OnMinimizeClick();
    }

    /// Minimises the frame to its title bar, or restores it to the height it had before.
    private void OnMinimizeClick()
    {
        bool isMinimizing = PART_ContentPresenter.IsVisible;
        if (isMinimizing)
            _restoredHeight = Bounds.Height > 0 ? Bounds.Height : Height;
        PART_ContentPresenter.IsVisible = !isMinimizing;
        Height = isMinimizing ? TitleBarHeight : _restoredHeight;
    }

    private Canvas? GetParentCanvas() => this.FindAncestorOfType<Canvas>();

    private void BringToFront()
    {
        Canvas? canvas = GetParentCanvas();
        if (canvas == null) return;

        int maxZ = 0;
        foreach (Control child in canvas.Children)
        {
            int z = child.ZIndex;
            if (z > maxZ) maxZ = z;
        }

        this.ZIndex = maxZ + 1;
    }

    private void OnHoverCursorUpdate(object? sender, PointerEventArgs e)
    {
        if (_isDragging || _isResizing || !IsFromFrame(e)) return;

        WidgetResizeEdge resizeEdge = HitTestResizeEdge(e);

        if (resizeEdge != WidgetResizeEdge.None)
        {
            this.Cursor = resizeEdge switch
            {
                WidgetResizeEdge.Left or WidgetResizeEdge.Right => new Cursor(StandardCursorType.SizeWestEast),
                WidgetResizeEdge.Top or WidgetResizeEdge.Bottom => new Cursor(StandardCursorType.SizeNorthSouth),
                WidgetResizeEdge.TopLeft or WidgetResizeEdge.BottomRight => new Cursor(StandardCursorType.TopLeftCorner),
                WidgetResizeEdge.TopRight or WidgetResizeEdge.BottomLeft => new Cursor(StandardCursorType.TopRightCorner),
                _ => new Cursor(StandardCursorType.Arrow)
            };
        }
        else
        {
            this.Cursor = Cursor.Default;
        }
    }

    /// Right button: the widget's title-bar menu, when it has one. Left button off the resize edges: a drag.
    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        PointerPoint pointerPoint = e.GetCurrentPoint(this);

        if (pointerPoint.Properties.IsRightButtonPressed)
        {
            List<MenuItem> titleBarMenuItems = Widget.GetTitleBarMenuItems().ToList();
            TitleBar.OpenMenu(titleBarMenuItems);
            e.Handled = titleBarMenuItems.Count > 0;
            return;
        }

        if (!pointerPoint.Properties.IsLeftButtonPressed) return;
        if (HitTestResizeEdge(e) == WidgetResizeEdge.None)
            StartDrag(e);
    }

    /// Any press brings the container to the front; a left press on an edge resizes, on the title bar drags, in the content focuses it.
    private void OnRootPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        BringToFront();

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || !IsFromFrame(e)) return;

        WidgetResizeEdge resizeEdge = HitTestResizeEdge(e);

        if (resizeEdge != WidgetResizeEdge.None)
        {
            StartResize(e, resizeEdge);
            e.Handled = true;
            return;
        }

        if (e.Handled) return;

        if (e.GetPosition(this).Y <= TitleBarHeight)
            StartDrag(e);
        else if (PART_ContentPresenter.Content is IInputElement inputElement)
            inputElement.Focus();
    }

    /// Moves the container (a drag) or moves and resizes it (a resize) by how far the pointer has gone since the gesture started.
    private void OnRootPointerMoved(object? sender, PointerEventArgs e)
    {
        Canvas? canvas = GetParentCanvas();
        if (canvas == null || !(_isDragging || _isResizing)) return;

        // Step 1: how far the pointer has moved, and where the container started
        Point canvasPoint = e.GetPosition(canvas);
        double deltaX = canvasPoint.X - _pointerGestureStartPoint.X;
        double deltaY = canvasPoint.Y - _pointerGestureStartPoint.Y;
        Rect startRect = _pointerGestureStartRect;

        // Step 2: a drag moves the whole container
        if (_isDragging)
        {
            double draggedLeft = startRect.X + deltaX;
            double draggedTop = startRect.Y + deltaY;
            ClampTitleBar(canvas, ref draggedLeft, ref draggedTop);
            Canvas.SetLeft(this, draggedLeft);
            Canvas.SetTop(this, draggedTop);
            return;
        }

        // Step 3: a resize moves the grabbed edges, a left or top edge stopping where the minimum size puts it
        bool isLeftEdge = _resizeEdge is WidgetResizeEdge.Left or WidgetResizeEdge.TopLeft or WidgetResizeEdge.BottomLeft;
        bool isRightEdge = _resizeEdge is WidgetResizeEdge.Right or WidgetResizeEdge.TopRight or WidgetResizeEdge.BottomRight;
        bool isTopEdge = _resizeEdge is WidgetResizeEdge.Top or WidgetResizeEdge.TopLeft or WidgetResizeEdge.TopRight;
        bool isBottomEdge = _resizeEdge is WidgetResizeEdge.Bottom or WidgetResizeEdge.BottomLeft or WidgetResizeEdge.BottomRight;

        double newLeft = startRect.X;
        double newTop = startRect.Y;
        double newWidth = startRect.Width;
        double newHeight = startRect.Height;

        if (isLeftEdge) { newLeft = startRect.X + deltaX; newWidth = startRect.Width - deltaX; }
        if (isRightEdge) { newWidth = startRect.Width + deltaX; }
        if (isTopEdge) { newTop = startRect.Y + deltaY; newHeight = startRect.Height - deltaY; }
        if (isBottomEdge) { newHeight = startRect.Height + deltaY; }

        if (newWidth < ContainerMinWidth) { newWidth = ContainerMinWidth; if (isLeftEdge) newLeft = startRect.X + (startRect.Width - ContainerMinWidth); }
        if (newHeight < ContainerMinHeight) { newHeight = ContainerMinHeight; if (isTopEdge) newTop = startRect.Y + (startRect.Height - ContainerMinHeight); }

        // Step 4: the new rect, its title bar kept on the canvas
        ClampTitleBar(canvas, ref newLeft, ref newTop);
        Width = newWidth;
        Height = newHeight;
        Canvas.SetLeft(this, newLeft);
        Canvas.SetTop(this, newTop);
    }

    private void OnRootPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        e.Pointer.Capture(null);
        EndPointerGesture();
    }

    /// Ends a drag or resize: the pointer released, or its capture lost.
    private void EndPointerGesture()
    {
        _isDragging = false;
        _isResizing = false;
        _resizeEdge = WidgetResizeEdge.None;
        this.Cursor = Cursor.Default;
    }

    private void StartDrag(PointerPressedEventArgs e) => StartPointerGesture(e, isResizing: false, WidgetResizeEdge.None);

    private void StartResize(PointerPressedEventArgs e, WidgetResizeEdge resizeEdge) => StartPointerGesture(e, isResizing: true, resizeEdge);

    /// Starts a drag or a resize from where the pointer and the container are now, capturing the pointer; nothing off a canvas.
    private void StartPointerGesture(PointerPressedEventArgs e, bool isResizing, WidgetResizeEdge resizeEdge)
    {
        Canvas? canvas = GetParentCanvas();
        if (canvas == null) return;
        _isDragging = !isResizing;
        _isResizing = isResizing;
        _resizeEdge = resizeEdge;
        _pointerGestureStartPoint = e.GetPosition(canvas);
        _pointerGestureStartRect = GetLayoutRect();
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    /// Whether the pointer is over the frame's own visuals, not a popup (a ComboBox's drop-down): a popup's events bubble here from
    /// outside the frame, and one opened above it would otherwise read as a press on its top edge or title bar.
    private bool IsFromFrame(PointerEventArgs e) => e.Source is Visual sourceVisual && (sourceVisual == this || this.IsVisualAncestorOf(sourceVisual));

    /// The resize edge under the pointer; None off the edges.
    private WidgetResizeEdge HitTestResizeEdge(PointerEventArgs e)
    {
        // Step 1: which edges the pointer is within the border thickness of
        Point containerPoint = e.GetPosition(this);
        bool isLeft = containerPoint.X <= ResizeBorderThickness;
        bool isRight = containerPoint.X >= Bounds.Width - ResizeBorderThickness;
        bool isTop = containerPoint.Y <= ResizeBorderThickness;
        bool isBottom = containerPoint.Y >= Bounds.Height - ResizeBorderThickness;

        // Step 2: a corner where two meet
        if (isLeft && isTop) return WidgetResizeEdge.TopLeft;
        if (isRight && isTop) return WidgetResizeEdge.TopRight;
        if (isLeft && isBottom) return WidgetResizeEdge.BottomLeft;
        if (isRight && isBottom) return WidgetResizeEdge.BottomRight;
        if (isLeft) return WidgetResizeEdge.Left;
        if (isRight) return WidgetResizeEdge.Right;
        if (isTop) return WidgetResizeEdge.Top;
        if (isBottom) return WidgetResizeEdge.Bottom;
        return WidgetResizeEdge.None;
    }

    private void ClampTitleBar(Canvas canvas, ref double left, ref double top)
    {
        if (canvas == null) return;
        Rect bounds = canvas.Bounds;
        double minX = -Width * 0.5;
        double maxX = bounds.Width - Width * 0.5;
        double minY = 0;
        double maxY = bounds.Height - TitleBarHeight;
        left = Math.Clamp(left, minX, maxX);
        top = Math.Clamp(top, minY, maxY);
    }

    private void Close()
    {
        if (Widget is IDisposable d) d.Dispose();
        Canvas? canvas = GetParentCanvas();
        canvas?.Children.Remove(this);
    }
}

//END_FILE HFT/Widget/WidgetContainer.axaml.cs