using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Lcsc2Ad.App;

public partial class NotificationCard : UserControl
{
    internal NotificationCard(string message, string title, NoticeKind kind)
    {
        InitializeComponent();
        Status.Kind = kind;
        Heading.Text = title;
        Message.Text = message;
        System.Windows.Automation.AutomationProperties.SetName(this, title + "：" + message);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(Heading.Text + Environment.NewLine + Message.Text);
            CopyIcon.Data = Geometry.Parse("M 1,7 L 5,11 L 13,3");
            Copy.ToolTip = "已复制";
        }
        catch (ExternalException) { Copy.ToolTip = "剪贴板忙，请重试"; }
    }
}

internal static class Notices
{
    public static void Info(Window owner, string message, string title = "提示") => Show(owner, message, title, NoticeKind.Info);
    public static void Success(Window owner, string message, string title) => Show(owner, message, title, NoticeKind.Success);
    public static void Warning(Window owner, string message, string title) => Show(owner, message, title, NoticeKind.Warning);
    public static void Error(Window owner, string message, string title) => Show(owner, message, title, NoticeKind.Error);

    // One independent, non-activating popup per owner: a WPF adorner would be
    // hidden by the native child HWND in the OpenGL preview.
    private static readonly DependencyProperty Current = DependencyProperty.RegisterAttached(
        "Current", typeof(Toast), typeof(Notices));

    public static void Show(Window owner, string message, string title, NoticeKind kind)
    {
        if (!owner.IsLoaded || owner.Content is not FrameworkElement target) return;
        (owner.GetValue(Current) as Toast)?.Close();
        var toast = new Toast(owner, target, new NotificationCard(message, title, kind));
        owner.SetValue(Current, toast);
        toast.Open();
    }

    private sealed class Toast(Window owner, FrameworkElement target, NotificationCard card)
    {
        private readonly Popup _popup = new()
        {
            PlacementTarget = target, Placement = PlacementMode.Relative, Child = card,
            StaysOpen = true, AllowsTransparency = true, Focusable = false
        };
        private readonly DispatcherTimer _timer = new(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(card.Status.Kind switch
            {
                NoticeKind.Error => 10, NoticeKind.Warning => 7, _ => 4
            })
        };

        public void Open()
        {
            owner.Closed += End;
            owner.Activated += Activate;
            owner.Deactivated += Hide;
            owner.LocationChanged += Position;
            target.SizeChanged += Position;
            card.Dismiss.Click += End;
            card.MouseEnter += (_,_) => _timer.Stop();
            card.MouseLeave += (_,_) => { if (_popup.IsOpen) _timer.Start(); };
            _timer.Tick += End;
            if (owner.IsActive) Activate(null, EventArgs.Empty);
        }

        private void Position(object? sender, EventArgs e)
        {
            card.Width = Math.Clamp(target.ActualWidth, 200, 398);
            card.Body.MaxHeight = Math.Clamp(target.ActualHeight - 112, 50, 152);
            var left = Math.Max(0, target.ActualWidth - card.Width);
            // Moving the top-level HWND alone does not reposition a relative Popup.
            if (_popup.IsOpen && _popup.HorizontalOffset == left) _popup.HorizontalOffset = left + 0.01;
            _popup.HorizontalOffset = left;
        }

        private void Activate(object? sender, EventArgs e)
        {
            Position(sender, e);
            if (SystemParameters.ClientAreaAnimation)
                card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(135)));
            _popup.IsOpen = true;
            _timer.Start();
        }

        private void Hide(object? sender, EventArgs e)
        {
            _popup.IsOpen = false;
            _timer.Stop();
        }

        private void End(object? sender, EventArgs e) => Close();

        public void Close()
        {
            owner.Closed -= End;
            owner.Activated -= Activate;
            owner.Deactivated -= Hide;
            owner.LocationChanged -= Position;
            target.SizeChanged -= Position;
            _timer.Tick -= End;
            Hide(null, EventArgs.Empty);
            owner.ClearValue(Current);
        }
    }

    public static void Details(Window owner, string message, string title) =>
        Dialog(owner, message, title, null, null);

    public static bool Confirm(Window owner, string message, string title, string action, UIElement? options = null) =>
        Dialog(owner, message, title, action, options);

    private static bool Dialog(Window owner, string message, string title, string? action, UIElement? options)
    {
        var card = new NotificationCard(message, title, action == null ? NoticeKind.Info : NoticeKind.Warning);
        var dialog = new Window
        {
            Owner = owner, Title = title, Content = card, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, WindowStyle = WindowStyle.None,
            AllowsTransparency = true, Background = Brushes.Transparent, ResizeMode = ResizeMode.NoResize,
            Width = action == null ? 536 : 472, SizeToContent = SizeToContent.Height
        };
        card.Heading.FontSize = 16;
        card.Body.MaxHeight = 330;
        card.Options.Content = options;
        card.Actions.Visibility = Visibility.Visible;
        card.Header.MouseLeftButtonDown += (_,e) => { if (!e.Handled) dialog.DragMove(); };
        card.Dismiss.Click += (_,_) => dialog.DialogResult = false;
        card.Cancel.Visibility = action == null ? Visibility.Collapsed : Visibility.Visible;
        card.Cancel.IsDefault = action != null;
        card.Accept.IsDefault = action == null;
        card.Accept.IsCancel = action == null;
        card.Accept.Content = action ?? "知道了";
        card.Accept.Click += (_,_) => dialog.DialogResult = true;
        dialog.Loaded += (_,_) => (action == null ? card.Accept : card.Cancel).Focus();
        return dialog.ShowDialog() == true;
    }
}
