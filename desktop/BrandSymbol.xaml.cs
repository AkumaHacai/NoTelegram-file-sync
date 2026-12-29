using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class BrandSymbol : UserControl
{
    public BrandSymbol() => InitializeComponent();

    internal void CheckAppearance(ElementTheme theme,double size)
    {
        if (ActualWidth != size || ActualHeight != size ||
            BrandFolder.Data == null || BrandArrows.Data == null ||
            BrandTile.Fill is not Microsoft.UI.Xaml.Media.SolidColorBrush tile ||
            BrandFolder.Stroke is not Microsoft.UI.Xaml.Media.SolidColorBrush glyph ||
            BrandArrows.Stroke is not Microsoft.UI.Xaml.Media.SolidColorBrush arrows ||
            glyph.Color != Microsoft.UI.Colors.White || arrows.Color != Microsoft.UI.Colors.White)
            throw new InvalidDataException($"Invalid title bar icon in {theme} theme");
        App.Record($"Title bar icon {theme}: {tile.Color} / {glyph.Color}");
    }
}
