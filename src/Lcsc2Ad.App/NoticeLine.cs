using System.Windows;
using System.Windows.Controls;

namespace Lcsc2Ad.App;

public enum NoticeKind { Info, Success, Warning, Error, Busy }

public sealed class NoticeLine : ContentControl
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(NoticeKind), typeof(NoticeLine), new PropertyMetadata(NoticeKind.Info));

    public NoticeKind Kind
    {
        get => (NoticeKind)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }
}
