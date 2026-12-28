using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TfsDesktop;

public sealed partial class MainWindow
{
    private static Border DialogDivider() => new(){Style=(Style)Application.Current.Resources["DialogDivider"]};

    private static TextBlock SecondaryText(string value) => new()
    {
        Text=value,Style=(Style)Application.Current.Resources["Detail"],FontSize=13,
        VerticalAlignment=VerticalAlignment.Center
    };

    private static Grid DialogRow(string glyph,string label,string? detail=null,bool path=false,bool bold=true)
    {
        var row=new Grid{ColumnSpacing=12};
        row.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        row.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});
        row.Children.Add(new FontIcon{Glyph=glyph,FontSize=17,VerticalAlignment=VerticalAlignment.Center});
        var name=Note(label,bold);
        name.VerticalAlignment=VerticalAlignment.Center;
        if(path)
        {
            name.IsTextSelectionEnabled=true;
            name.FlowDirection=FlowDirection.LeftToRight;
            name.TextReadingOrder=TextReadingOrder.UseFlowDirection;
        }
        Grid.SetColumn(name,1);
        row.Children.Add(name);
        if(detail!=null)
        {
            var value=SecondaryText(detail);
            value.MaxWidth=162;
            value.TextAlignment=TextAlignment.Right;
            Grid.SetColumn(value,2);
            row.Children.Add(value);
        }
        return row;
    }

    private ContentDialog QuestionDialog(string title,StackPanel body,string primary,double width=392)
    {
        var dialog=FolderDialog(title,body,primary);
        dialog.DefaultButton=ContentDialogButton.Close;
        if(dialog.Content is ScrollViewer scroll)
        {
            scroll.Width=Math.Min(width,Math.Max(216,PageRoot.XamlRoot.Size.Width-96));
            scroll.MaxHeight=Math.Clamp(PageRoot.XamlRoot.Size.Height-222,110,395);
            scroll.Padding=new Thickness(0);
        }
        return dialog;
    }
}
