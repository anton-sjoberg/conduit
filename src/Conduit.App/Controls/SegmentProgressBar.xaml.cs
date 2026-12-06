using Conduit.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace Conduit.App.Controls;

public sealed partial class SegmentProgressBar : UserControl
{
    private static readonly SolidColorBrush ActiveSegmentBrush = new(Color.FromArgb(255, 14, 165, 233));
    private static readonly SolidColorBrush CompletedSegmentBrush = new(Color.FromArgb(235, 37, 99, 235));
    private static readonly SolidColorBrush SegmentBoundaryBrush = new(Color.FromArgb(95, 255, 255, 255));

    private readonly List<Rectangle> _fillRectPool = [];
    private readonly List<Rectangle> _dividerPool = [];

    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.Register(
        nameof(Segments),
        typeof(IReadOnlyList<SegmentSnapshot>),
        typeof(SegmentProgressBar),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    public static readonly DependencyProperty TotalBytesProperty = DependencyProperty.Register(
        nameof(TotalBytes),
        typeof(long?),
        typeof(SegmentProgressBar),
        new PropertyMetadata(null, OnVisualPropertyChanged));

    public static readonly DependencyProperty ProgressRatioProperty = DependencyProperty.Register(
        nameof(ProgressRatio),
        typeof(double),
        typeof(SegmentProgressBar),
        new PropertyMetadata(0.0, OnVisualPropertyChanged));

    public static readonly DependencyProperty IsIndeterminateProperty = DependencyProperty.Register(
        nameof(IsIndeterminate),
        typeof(bool),
        typeof(SegmentProgressBar),
        new PropertyMetadata(false, OnVisualPropertyChanged));

    public static readonly DependencyProperty SegmentVersionProperty = DependencyProperty.Register(
        nameof(SegmentVersion),
        typeof(int),
        typeof(SegmentProgressBar),
        new PropertyMetadata(0, OnVisualPropertyChanged));

    public IReadOnlyList<SegmentSnapshot>? Segments
    {
        get => (IReadOnlyList<SegmentSnapshot>?)GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public long? TotalBytes
    {
        get => (long?)GetValue(TotalBytesProperty);
        set => SetValue(TotalBytesProperty, value);
    }

    public double ProgressRatio
    {
        get => (double)GetValue(ProgressRatioProperty);
        set => SetValue(ProgressRatioProperty, value);
    }

    public bool IsIndeterminate
    {
        get => (bool)GetValue(IsIndeterminateProperty);
        set => SetValue(IsIndeterminateProperty, value);
    }

    public int SegmentVersion
    {
        get => (int)GetValue(SegmentVersionProperty);
        set => SetValue(SegmentVersionProperty, value);
    }

    public SegmentProgressBar()
    {
        InitializeComponent();
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SegmentProgressBar bar)
        {
            bar.Render();
        }
    }

    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        Render();
    }

    private void Render()
    {
        if (IsIndeterminate)
        {
            TrackBorder.Visibility = Visibility.Collapsed;
            IndeterminateBar.Visibility = Visibility.Visible;
            return;
        }

        TrackBorder.Visibility = Visibility.Visible;
        IndeterminateBar.Visibility = Visibility.Collapsed;

        var width = Math.Max(0, TrackBorder.ActualWidth - 2);
        var height = Math.Max(0, TrackBorder.ActualHeight - 2);
        if (width <= 1 || height <= 1)
        {
            return;
        }

        var segments = Segments;
        var totalBytes = TotalBytes;

        var usedFills = 0;
        var usedDividers = 0;

        if (segments is { Count: > 0 } && totalBytes is > 0)
        {
            var total = (double)totalBytes.Value;
            foreach (var seg in segments)
            {
                var startX = (seg.StartOffset / total) * width;
                var segDownloaded = seg.BytesDownloaded;

                if (segDownloaded > 0)
                {
                    var segWidth = Math.Max(1.5, (segDownloaded / total) * width);
                    if (startX + segWidth > width)
                    {
                        segWidth = Math.Max(0, width - startX);
                    }

                    var rect = GetOrCreateFillRect(usedFills++);
                    rect.Width = segWidth;
                    rect.Height = height;
                    rect.Fill = seg.IsActive ? ActiveSegmentBrush : CompletedSegmentBrush;
                    rect.Visibility = Visibility.Visible;
                    Canvas.SetLeft(rect, startX);
                    Canvas.SetTop(rect, 0);
                }

                if (seg.StartOffset > 0 && startX > 1 && startX < width - 1)
                {
                    var divider = GetOrCreateDividerRect(usedDividers++);
                    divider.Width = 1;
                    divider.Height = height;
                    divider.Visibility = Visibility.Visible;
                    Canvas.SetLeft(divider, startX);
                    Canvas.SetTop(divider, 0);
                }
            }
        }
        else if (ProgressRatio > 0)
        {
            var rect = GetOrCreateFillRect(usedFills++);
            rect.Width = Math.Clamp(ProgressRatio, 0, 1) * width;
            rect.Height = height;
            rect.Fill = ActiveSegmentBrush;
            rect.Visibility = Visibility.Visible;
            Canvas.SetLeft(rect, 0);
            Canvas.SetTop(rect, 0);
        }

        for (var i = usedFills; i < _fillRectPool.Count; i++)
        {
            _fillRectPool[i].Visibility = Visibility.Collapsed;
        }

        for (var i = usedDividers; i < _dividerPool.Count; i++)
        {
            _dividerPool[i].Visibility = Visibility.Collapsed;
        }
    }

    private Rectangle GetOrCreateFillRect(int index)
    {
        while (_fillRectPool.Count <= index)
        {
            var rect = new Rectangle
            {
                RadiusX = 2,
                RadiusY = 2
            };
            _fillRectPool.Add(rect);
            SegmentCanvas.Children.Add(rect);
        }

        return _fillRectPool[index];
    }

    private Rectangle GetOrCreateDividerRect(int index)
    {
        while (_dividerPool.Count <= index)
        {
            var rect = new Rectangle
            {
                Fill = SegmentBoundaryBrush
            };
            _dividerPool.Add(rect);
            SegmentCanvas.Children.Add(rect);
        }

        return _dividerPool[index];
    }
}
