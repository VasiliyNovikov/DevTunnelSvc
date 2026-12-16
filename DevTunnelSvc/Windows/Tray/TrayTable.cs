using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace DevTunnelSvc.Platform;

internal sealed class TrayTable
{
    private readonly ListView list;
    private readonly (string Title, int Weight)[] columns;

    internal TrayTable(ListView list, params (string Title, int Weight)[] columns)
    {
        this.list = list;
        this.columns = columns;
        // These short lists are replaced as a snapshot; old rows must not animate over the new selection.
        list.ItemContainerTransitions = [];
        var header = Row(columns.Select(c => c.Title), header: true);
        header.Margin = new Thickness(12, 8, 12, 4);
        list.Header = header;
    }

    internal void Fill<T>(IEnumerable<T> rows, Func<T, string[]> cells)
    {
        list.Items.Clear();
        foreach (var row in rows)
        {
            var values = cells(row);
            var item = new ListViewItem { Tag = row, Content = Row(values, header: false), HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(item, string.Join("; ", columns.Zip(values, (column, value) => $"{column.Title}: {value}")));
            list.Items.Add(item);
        }
    }

    private Grid Row(IEnumerable<string> cells, bool header)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        foreach (var column in columns)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(column.Weight, GridUnitType.Star) });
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
