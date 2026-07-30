using System.Windows;
using System.Windows.Controls.Primitives;

namespace Lcsc2Ad.App.Theming;

public enum MenuPopupPlacement
{
    Below,
    Right,
}

/// <summary>
/// Positions application menus independently of the Windows left-handed menu
/// alignment preference while still providing an opposite-side fallback near
/// a screen edge.
/// </summary>
public sealed class AlignedMenuPopup : Popup
{
    public static readonly DependencyProperty MenuPlacementProperty = DependencyProperty.Register(
        nameof(MenuPlacement),
        typeof(MenuPopupPlacement),
        typeof(AlignedMenuPopup),
        new PropertyMetadata(MenuPopupPlacement.Right));

    public AlignedMenuPopup()
    {
        Placement = PlacementMode.Custom;
        CustomPopupPlacementCallback = PlacePopup;
    }

    public MenuPopupPlacement MenuPlacement
    {
        get => (MenuPopupPlacement)GetValue(MenuPlacementProperty);
        set => SetValue(MenuPlacementProperty, value);
    }

    private CustomPopupPlacement[] PlacePopup(Size popupSize, Size targetSize, Point offset)
    {
        return MenuPlacement switch
        {
            MenuPopupPlacement.Below =>
            [
                new CustomPopupPlacement(new Point(offset.X, targetSize.Height + offset.Y), PopupPrimaryAxis.Horizontal),
                new CustomPopupPlacement(new Point(offset.X, -popupSize.Height + offset.Y), PopupPrimaryAxis.Horizontal),
            ],
            _ =>
            [
                new CustomPopupPlacement(new Point(targetSize.Width + offset.X, offset.Y), PopupPrimaryAxis.Vertical),
                new CustomPopupPlacement(new Point(-popupSize.Width + offset.X, offset.Y), PopupPrimaryAxis.Vertical),
            ],
        };
    }
}
