using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Lcsc2Ad.App;

/// <summary>One vector master for each action. Resource keys are retained so dynamic
/// menu commands and keyboard assignments need no font or localization changes.</summary>
public sealed class StudioIcon : Control
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(object), typeof(StudioIcon),
        new FrameworkPropertyMetadata(null,FrameworkPropertyMetadataOptions.AffectsRender));
    public object? Text { get => GetValue(TextProperty); set => SetValue(TextProperty,value); }

    private static Geometry Shape(string path)
    {
        var geometry=Geometry.Parse(path);
        geometry.Freeze();
        return geometry;
    }

    private static readonly Dictionary<char,Geometry> Paths = new()
    {
        ['\uE8C8'] = Shape("M7 7H17V18H7Z M4 14H3V3H13V4"), // Copy
        ['\uE70D'] = Shape("M4 7L10 13 16 7"), // Chevron
        ['\uE70F'] = Shape("M3 17L4 12 13 3Q14 2 15 3L17 5Q18 6 17 7L8 16Z M11 5L15 9"), // Edit
        ['\uE710'] = Shape("M10 3V17M3 10H17"), // Add
        ['\uE711'] = Shape("M4 4L16 16M16 4L4 16"), // Dismiss
        ['\uE712'] = Shape("M3 10H4M9.5 10H10.5M16 10H17"), // More
        ['\uE718'] = Shape("M6 3H14L13 9L16 12H4L7 9Z M10 12V18"), // Pin
        ['\uE71C'] = Shape("M2 4H18L12 11V15L8 17V11Z"), // Filter
        ['\uE721'] = Shape("M14 8.5A5.9 5.9 0 1 1 2.2 8.5A5.9 5.9 0 1 1 14 8.5M12.3 12.7L17 17.4"), // Find
        ['\uE72A'] = Shape("M3 10H17M11 4L17 10 11 16"), // Forward
        ['\uE72C'] = Shape("M17 8A7 7 0 1 0 16 14M17 3V8H12"), // Refresh
        ['\uE734'] = Shape("M10 2L12.5 7.3 18 8.2 14 12 15 17.5 10 15 5 17.5 6 12 2 8.2 7.5 7.3Z"), // Star
        ['\uE738'] = Shape("M3 10H17"), // Remove
        ['\uE73E'] = Shape("M3 10L8 15 17 5"), // Check
        ['\uE73F'] = Shape("M2 7H7V2M18 13H13V18M7 7L2 2M13 13L18 18"), // Fit
        ['\uE740'] = Shape("M3 10V17H10M10 3H17V10M3 17L17 3"), // Expand
        ['\uE74D'] = Shape("M2.5 5H17.5M7 5V2H13V5M5 5L6 17.5H14L15 5M8.5 8.5V14M11.5 8.5V14"), // Delete
        ['\uE74E'] = Shape("M10 2V13M6 9L10 13 14 9M3 12V16Q3 17 4 17H16Q17 17 17 16V12"), // Export
        ['\uE765'] = Shape("M3 4H17Q18 4 18 5V15Q18 16 17 16H3Q2 16 2 15V5Q2 4 3 4ZM5 8H5.5M8 8H8.5M11 8H11.5M14 8H14.5M6 12H14"), // Keys
        ['\uE76B'] = Shape("M13 3L6 10 13 17"), // Previous
        ['\uE76C'] = Shape("M7 3L14 10 7 17"), // Next
        ['\uE774'] = Shape("M18 10A8 8 0 1 1 2 10A8 8 0 1 1 18 10M2 10H18M10 2C5.5 5 5.5 15 10 18C14.5 15 14.5 5 10 2"), // Online
        ['\uE77A'] = Shape("M3 2L6 15 9 11 15 17 17 15 11 9 15 6Z"), // Place
        ['\uE790'] = Shape("M10 2A8 8 0 1 0 18 10Q18 8 16 8H13Q10 8 11.5 5Q13 2 10 2Z M6 7H6.3M5 11H5.3M9 14H9.3M13 12H13.3"), // Theme
        ['\uE81C'] = Shape("M3 8A7.5 7.5 0 1 1 4 14M3 3V8H8M10 6V10L13 12"), // Recent
        ['\uE838'] = Shape("M4 4C4 1 16 1 16 4C16 7 4 7 4 4V16C4 19 16 19 16 16V4M4 10C4 13 16 13 16 10"), // Storage
        ['\uE8A5'] = Shape("M4 2H12L16 6V18H4ZM11 2V7H16M7 10H13M7 14H12"), // Datasheet
        ['\uE8A7'] = Shape("M3 3H17Q18 3 18 4V16Q18 17 17 17H3Q2 17 2 16V4Q2 3 3 3ZM12 3V17M5 10H9M7 8L9 10 7 12"), // Dock
        ['\uE8B5'] = Shape("M4 2H13L16 5V18H4V14M4 6V2M1 10H11M8 7L11 10 8 13"), // Import
        ['\uE8B7'] = Shape("M2 5Q2 4 3 4H8L10 6H17Q18 6 18 7V15Q18 16 17 16H3Q2 16 2 15ZM2 9H18"), // Folder
        ['\uE8EF'] = Shape("M11 2L4 11H9L8 18 16 8H11Z"), // Power
        ['\uE8F1'] = Shape("M3 3H6V17H3ZM10 3V17M13 4L17 16M3 7H6"), // Library
        ['\uE8F4'] = Shape("M2 6H8L10 8H18V17H2ZM4 3H10L12 5H16M7 12H13M10 10V14"), // Classify
        ['\uE90D'] = Shape("M2 4H18V16H2ZM7 4V16M13 4V16"), // Columns
        ['\uE90F'] = Shape("M17 4L13 8 11 6 15 2A5 5 0 0 0 8 9L2 15 5 18 11 12A5 5 0 0 0 17 4Z"), // Repair
        ['\uE946'] = Shape("M18 10A8 8 0 1 1 2 10A8 8 0 1 1 18 10M10 6V6.3M9 9H10V14H11"), // Info
        ['\uECC6'] = Shape("M2 13L13 2 18 7 7 18ZM5 10L7 12M8 7L11 10M11 4L13 6"), // Measure
    };

    public StudioIcon()
    {
        Focusable=false;
        IsHitTestVisible=false;
        SnapsToDevicePixels=false;
    }

    protected override Size MeasureOverride(Size constraint) => new(FontSize,FontSize);

    protected override void OnRender(DrawingContext drawing)
    {
        if(Text is not string { Length:1 } text || !Paths.TryGetValue(text[0],out var path)) return;
        var side = Math.Min(FontSize,Math.Min(ActualWidth,ActualHeight));
        if(side<=0)return;
        var scale=side/20;
        var weight=Math.Clamp(1.55/scale,1.55,2.25);
        var pen = new Pen(Foreground,weight) {StartLineCap=PenLineCap.Round,EndLineCap=PenLineCap.Round,LineJoin=PenLineJoin.Round};
        drawing.PushTransform(new MatrixTransform(scale,0,0,scale,(ActualWidth-side)/2,(ActualHeight-side)/2));
        drawing.DrawGeometry(null,pen,path);
        drawing.Pop();
    }
}
