using Microsoft.Maui.Controls.PlatformConfiguration;
using Microsoft.Maui.Controls.PlatformConfiguration.iOSSpecific;
using Microsoft.Maui.Controls.Shapes;

namespace projectFrameCut.Controls;

internal abstract class DimmedModalPage : ContentPage
{
    protected DimmedModalPage()
    {
        BackgroundColor = Color.FromArgb("#A0000000");
        Padding = 0;
        Shell.SetNavBarIsVisible(this, false);
        Microsoft.Maui.Controls.NavigationPage.SetHasNavigationBar(this, false);
        On<iOS>().SetModalPresentationStyle(UIModalPresentationStyle.OverFullScreen);
    }

    protected static Border CreateModalPanel(View content, double maximumWidth)
    {
        var panel = new Border
        {
            Content = content,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            MaximumWidthRequest = maximumWidth,
            Margin = 16,
            Padding = 24,
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = 8 },
        };
        var colors = Microsoft.Maui.Controls.Application.Current!.Resources;
        panel.SetAppThemeColor(BackgroundColorProperty, (Color)colors["White"], (Color)colors["OffBlack"]);
        return panel;
    }
}
