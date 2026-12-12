using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace JeekRemoteManager.Views;

internal static class DialogHeading
{
    public static Grid Create(string glyph, string text, bool warning = false)
    {
        var tile = new Border
        {
            Classes = { "icon-tile" },
            Width = 32,
            Height = 32,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock { Text = glyph, Classes = { "toolbar-action-icon", "edit" } },
        };
        tile.Classes.Set("warning", warning);
        var title = new TextBlock
        {
            Classes = { "section-title" },
            Text = text,
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetColumn(title, 1);
        return new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 10,
            Children = { tile, title },
        };
    }
}
