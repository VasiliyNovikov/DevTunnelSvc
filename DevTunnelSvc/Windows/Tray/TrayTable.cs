using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DevTunnelSvc.Platform;

internal sealed class TrayTable
{
    private readonly ListView list;
    private readonly (string Title, GridLength Width)[] columns;

    internal TrayTable(ListView list, params (string Title, int Weight)[] columns)
    {
        this.list = list;
        this.columns = [.. columns.Select(c => (c.Title, c.Weight == 0 ? new GridLength(40) : new GridLength(c.Weight, GridUnitType.Star)))];
        // Old buttons must not animate over the new snapshot.
        list.ItemContainerTransitions = [];
        var header = Row(columns.Select(c => c.Title), header: true);
        header.Margin = new Thickness(12, 8, 12, 4);
        list.Header = header;
    }

    internal void Fill<T>(IEnumerable<T> rows, Func<T, string[]> cells, Func<T, FrameworkElement> actions)
    {
        list.Items.Clear();
        foreach (var row in rows)
        {
            var values = cells(row);
            var grid = Row(values.Take(columns.Length - 1), header: false);
            var action = actions(row);
            Grid.SetColumn(action, columns.Length - 1);
            grid.Children.Add(action);
            var item = new ListViewItem { Tag = row, Content = grid, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(item, string.Join("; ", columns.Zip(values, (column, value) => $"{column.Title}: {value}")));
            list.Items.Add(item);
        }
        list.Visibility = list.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal static Button IconButton(string glyph, string label)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 14 },
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"]
        };
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        return button;
    }

    private Grid Row(IEnumerable<string> cells, bool header)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        foreach (var column in columns)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = column.Width });
        foreach (var value in cells)
        {
            var text = new TextBlock { Text = value, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            if (header) text.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
            ToolTipService.SetToolTip(text, value);
            Grid.SetColumn(text, grid.Children.Count);
            grid.Children.Add(text);
        }
        return grid;
    }
}
