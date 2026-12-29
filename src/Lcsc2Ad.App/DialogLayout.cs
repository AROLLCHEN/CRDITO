using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Screen = System.Windows.Forms.Screen;

namespace Lcsc2Ad.App;

// A centered dialog must fit the monitor containing the owner, not the primary
// display. Preserve normal control sizes until the declared minimum cannot fit.
internal static class DialogLayout
{
    public static void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is not Window window || window is MainWindow || window.Content is not FrameworkElement body ||
            window.SizeToContent != SizeToContent.Manual ||
            !double.IsFinite(window.Width) || !double.IsFinite(window.Height) ||
            !body.LayoutTransform.Value.IsIdentity) return;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle==IntPtr.Zero) return;
        if (GetAttached(window)) return;
        window.SetValue(AttachedProperty,true);
        var minWidth=window.MinWidth;
        var minHeight=window.MinHeight;
        var fixedSize=window.ResizeMode==ResizeMode.NoResize;
        var designWidth=fixedSize ? window.Width : minWidth;
        var designHeight=fixedSize ? window.Height : minHeight;
        var frameWidth=Math.Max(0,window.ActualWidth-body.ActualWidth);
        var frameHeight=Math.Max(0,window.ActualHeight-body.ActualHeight);
        var lastArea=System.Drawing.Rectangle.Empty;
        double scale=0;
        void Fit()
        {
            if(window.WindowState!=WindowState.Normal) return;
            var dpi=VisualTreeHelper.GetDpi(window);
            var area=Screen.FromHandle(handle).WorkingArea;
            if(area==lastArea && scale==dpi.DpiScaleX)return;
            scale=dpi.DpiScaleX;
            lastArea=area;
            var width=Math.Max(1,area.Width/scale-16);
            var height=Math.Max(1,area.Height/dpi.DpiScaleY-16);
            window.MinWidth=Math.Min(width,minWidth);
            window.MinHeight=Math.Min(height,minHeight);
            var targetWidth=Math.Min(width,fixedSize?designWidth:window.Width);
            var targetHeight=Math.Min(height,fixedSize?designHeight:window.Height);
            if(window.Width!=targetWidth || window.Height!=targetHeight)
            {
                var (bounds,_)=SplitWorkspace.FloatingBounds(handle,null,null,null,targetWidth,targetHeight);
                SplitWorkspace.RestoreBounds(handle,bounds);
            }
            if(body.ActualWidth>0 && body.ActualHeight>0) ScaleContent();
        }
        void ScaleContent()
        {
            var factor=Math.Min(1,Math.Min(
                Math.Max(1,window.ActualWidth-frameWidth)/Math.Max(1,designWidth-frameWidth),
                Math.Max(1,window.ActualHeight-frameHeight)/Math.Max(1,designHeight-frameHeight)));
            if(Math.Abs(body.LayoutTransform.Value.M11-factor)>.002)
                body.LayoutTransform=factor>=1 ? Transform.Identity : new ScaleTransform(factor,factor);
        }
        window.DpiChanged+=(_,_)=>window.Dispatcher.BeginInvoke(Fit);
        window.LocationChanged+=(_,_)=>Fit();
        window.SizeChanged+=(_,_)=>ScaleContent();
        Fit();
    }

    private static readonly DependencyProperty AttachedProperty = DependencyProperty.RegisterAttached(
        "Attached",typeof(bool),typeof(DialogLayout),new PropertyMetadata(false));
    private static bool GetAttached(Window window)=>(bool)window.GetValue(AttachedProperty);
}
