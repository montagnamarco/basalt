using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Basalt.Core.Localization;
using Basalt.Workspace;

namespace Basalt.Shell;

internal sealed class DataSetSchemaOutlineDialog : Window
{
    private readonly string _schemaText;
    private readonly Func<string, CancellationToken, Task<DataSetSchemaOutlineResult>> _readOutline;
    private readonly ComboBox _tables = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ListBox _columns = new();
    private readonly TextBlock _name = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private CancellationTokenSource? _readCancellation;
    private bool _closed;
    private DataSetSchemaOutlineUnavailableReason _initialUnavailableReason;

    internal DataSetSchemaOutlineDialog(string fileName, string schemaText,
        Func<string, CancellationToken, Task<DataSetSchemaOutlineResult>>? readOutline = null)
    {
        _schemaText = schemaText;
        _readOutline = readOutline ?? DataSetSchemaOutlineReader.ReadAsync;
        Title = Localizer.Get(StringKeys.DataSetSchemaTitle, fileName);
        Width = 760;
        Height = 560;
        MinWidth = 520;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = BuildContent();
        _tables.SelectionChanged += (_, _) => ShowSelectedTable();
        Opened += (_, _) => CurrentReadForTests = ReadOutlineAsync();
        Closed += (_, _) => CloseReader();
    }

    internal static DataSetSchemaOutlineDialog ForUnavailable(
        string fileName, DataSetSchemaOutlineUnavailableReason reason) =>
        new(fileName, "") { _initialUnavailableReason = reason };

    internal Task CurrentReadForTests { get; private set; } = Task.CompletedTask;
    internal ComboBox TableSelectorForTests => _tables;
    internal ListBox ColumnListForTests => _columns;
    internal string StatusForTests => _status.Text ?? "";

    private Control BuildContent()
    {
        var content = new Grid
        {
            Margin = new Thickness(12),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*,Auto,Auto"),
            RowSpacing = 8
        };
        content.Children.Add(new TextBlock
        {
            Text = Localizer.Get(StringKeys.DataSetSchemaNote),
            TextWrapping = TextWrapping.Wrap
        });
        AddRow(content, _name, 1);
        AddRow(content, BuildTableRow(), 2);
        AddRow(content, ColumnRow(
            Localizer.Get(StringKeys.DataSetSchemaColumn),
            Localizer.Get(StringKeys.DataSetSchemaXmlType),
            Localizer.Get(StringKeys.DataSetSchemaNullable),
            Localizer.Get(StringKeys.DataSetSchemaMapping)), 3);
        _columns.ItemTemplate = new FuncDataTemplate<DataSetSchemaColumn>((column, _) => BuildColumnRow(column));
        AutomationProperties.SetName(_columns, Localizer.Get(StringKeys.DataSetSchemaColumn));
        AddRow(content, _columns, 4);
        AddRow(content, _status, 5);
        AddRow(content, BuildCloseButton(), 6);
        return content;
    }

    private Control BuildTableRow()
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        row.Children.Add(new TextBlock
        {
            Text = Localizer.Get(StringKeys.DataSetSchemaTable),
            VerticalAlignment = VerticalAlignment.Center
        });
        _tables.ItemTemplate = new FuncDataTemplate<DataSetSchemaTable>((table, _) => new TextBlock { Text = table?.Name });
        AutomationProperties.SetName(_tables, Localizer.Get(StringKeys.DataSetSchemaTable));
        Grid.SetColumn(_tables, 1);
        row.Children.Add(_tables);
        return row;
    }

    private static Control BuildColumnRow(DataSetSchemaColumn? column)
    {
        if (column is null) return new TextBlock();
        var type = column.XmlTypeName ?? Localizer.Get(StringKeys.DataSetSchemaNotSummarized);
        var nullable = NullableText(column.AllowsNull);
        var mapping = MappingText(column.Mapping);
        var row = ColumnRow(column.Name, type, nullable, mapping);
        AutomationProperties.SetName(row, Localizer.Get(StringKeys.DataSetSchemaColumnSummary,
            column.Name, type, nullable, mapping));
        return row;
    }

    private static Grid ColumnRow(string name, string type, string nullable, string mapping)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,130,130,110") };
        AddColumn(row, name, 0);
        AddColumn(row, type, 1);
        AddColumn(row, nullable, 2);
        AddColumn(row, mapping, 3);
        return row;
    }

    private static void AddColumn(Grid row, string value, int column)
    {
        var text = new TextBlock
        {
            Text = value,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(4)
        };
        ToolTip.SetTip(text, value);
        Grid.SetColumn(text, column);
        row.Children.Add(text);
    }

    private Control BuildCloseButton()
    {
        var close = new Button
        {
            Content = Localizer.Get(StringKeys.DialogClose),
            IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        close.Click += (_, _) => Close();
        return close;
    }

    private static void AddRow(Grid grid, Control control, int row)
    {
        Grid.SetRow(control, row);
        grid.Children.Add(control);
    }

    private async Task ReadOutlineAsync()
    {
        if (_closed) return;
        if (_initialUnavailableReason != DataSetSchemaOutlineUnavailableReason.None)
        {
            _status.Text = UnavailableText(_initialUnavailableReason);
            return;
        }
        var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _readCancellation = cancellation;
        _status.Text = Localizer.Get(StringKeys.DataSetSchemaLoading);
        try
        {
            var result = await _readOutline(_schemaText, cancellation.Token);
            if (_closed) return;
            if (cancellation.IsCancellationRequested)
            {
                _status.Text = Localizer.Get(StringKeys.DataSetSchemaUnreadable);
                return;
            }
            if (result.Outline is not { } outline)
            {
                _status.Text = UnavailableText(result.UnavailableReason);
                return;
            }

            _name.Text = Localizer.Get(StringKeys.DataSetSchemaName, outline.Name);
            _tables.ItemsSource = outline.Tables;
            if (outline.Tables.Length > 0) _tables.SelectedIndex = 0;
            else _status.Text = Localizer.Get(StringKeys.DataSetSchemaNoTables);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!_closed) _status.Text = Localizer.Get(StringKeys.DataSetSchemaUnreadable);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!_closed) _status.Text = Localizer.Get(StringKeys.DataSetSchemaUnreadable);
        }
        finally
        {
            if (ReferenceEquals(_readCancellation, cancellation)) _readCancellation = null;
            cancellation.Dispose();
        }
    }

    private void ShowSelectedTable()
    {
        if (_tables.SelectedItem is not DataSetSchemaTable table)
        {
            _columns.ItemsSource = null;
            return;
        }
        _columns.ItemsSource = table.Columns;
        _status.Text = Localizer.Get(StringKeys.DataSetSchemaColumnCount, table.Columns.Length);
    }

    private void CloseReader()
    {
        _closed = true;
        _readCancellation?.Cancel();
    }

    private static string NullableText(bool? nullable) => Localizer.Get(nullable switch
    {
        true => StringKeys.DataSetSchemaYes,
        false => StringKeys.DataSetSchemaNo,
        _ => StringKeys.DataSetSchemaNotSummarized
    });

    private static string MappingText(DataSetSchemaColumnMapping mapping) => Localizer.Get(mapping switch
    {
        DataSetSchemaColumnMapping.Attribute => StringKeys.DataSetSchemaAttribute,
        DataSetSchemaColumnMapping.Hidden => StringKeys.DataSetSchemaHidden,
        _ => StringKeys.DataSetSchemaElement
    });

    private static string UnavailableText(DataSetSchemaOutlineUnavailableReason reason) => Localizer.Get(reason switch
    {
        DataSetSchemaOutlineUnavailableReason.NotDataSet => StringKeys.DataSetSchemaNotDataSet,
        DataSetSchemaOutlineUnavailableReason.Invalid => StringKeys.DataSetSchemaInvalid,
        DataSetSchemaOutlineUnavailableReason.Unsupported => StringKeys.DataSetSchemaUnsupported,
        DataSetSchemaOutlineUnavailableReason.TooLarge => StringKeys.DataSetSchemaTooLarge,
        _ => StringKeys.DataSetSchemaUnreadable
    });
}
