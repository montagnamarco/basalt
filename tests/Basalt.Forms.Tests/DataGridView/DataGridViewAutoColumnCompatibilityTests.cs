using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using Grid = System.Windows.Forms.DataGridView;

namespace Basalt.Forms.Tests.DataGridView;

public sealed class DataGridViewAutoColumnCompatibilityTests
{
    private sealed class Person
    {
        public string Name { get; set; } = string.Empty;

        public int Age { get; set; }
    }

    private sealed class Product
    {
        public int Price { get; set; }
    }

    private sealed class ImageValues
    {
        public Image? Photo { get; set; }

        public byte[]? Bytes { get; set; }

        public Icon? Icon { get; set; }

        public CheckState State { get; set; }
    }

    [Fact]
    public void Rebinding_preserves_matching_generated_columns_and_their_custom_settings()
    {
        var grid = new Grid { BindingContext = new BindingContext() };
        grid.DataSource = new BindingList<Person> { new() { Name = "Ann", Age = 30 } };
        var nameColumn = grid.Columns["Name"]!;
        nameColumn.Width = 277;
        nameColumn.Visible = false;
        nameColumn.HeaderText = "Customer";
        nameColumn.DisplayIndex = 1;

        grid.DataSource = new BindingList<Person> { new() { Name = "Bob", Age = 40 } };

        var reboundNameColumn = Assert.IsType<DataGridViewTextBoxColumn>(grid.Columns["Name"]);
        Assert.NotSame(nameColumn, reboundNameColumn);
        Assert.Equal(277, reboundNameColumn.Width);
        Assert.False(reboundNameColumn.Visible);
        Assert.Equal("Customer", reboundNameColumn.HeaderText);
        Assert.Equal(1, reboundNameColumn.DisplayIndex);
    }

    [Fact]
    public void Property_descriptor_refresh_preserves_generated_column_settings()
    {
        var people = new DescriptorRefreshList<Person> { new() { Name = "Ann", Age = 30 } };
        var grid = new Grid { BindingContext = new BindingContext() };
        grid.DataSource = people;
        var nameColumn = grid.Columns[nameof(Person.Name)]!;
        nameColumn.Width = 277;
        nameColumn.Visible = false;
        nameColumn.HeaderText = "Customer";

        people.RaisePropertyDescriptorChanged();

        var refreshedNameColumn = Assert.IsType<DataGridViewTextBoxColumn>(grid.Columns[nameof(Person.Name)]);
        Assert.NotSame(nameColumn, refreshedNameColumn);
        Assert.Equal(277, refreshedNameColumn.Width);
        Assert.False(refreshedNameColumn.Visible);
        Assert.Equal("Customer", refreshedNameColumn.HeaderText);
    }

    [Fact]
    public void Rebinding_removes_unmatched_generated_columns_but_keeps_unbound_columns()
    {
        var grid = new Grid { BindingContext = new BindingContext() };
        var unboundColumn = new DataGridViewTextBoxColumn { Name = "Notes", HeaderText = "Notes" };
        grid.Columns.Add(unboundColumn);
        grid.DataSource = new BindingList<Person> { new() { Name = "Ann", Age = 30 } };

        grid.DataSource = new BindingList<Product> { new() { Price = 5 } };

        Assert.Null(grid.Columns["Name"]);
        Assert.Null(grid.Columns["Age"]);
        Assert.Same(unboundColumn, grid.Columns["Notes"]);
        Assert.NotNull(grid.Columns["Price"]);
    }

    [Fact]
    public void Auto_generation_does_not_duplicate_a_matching_user_bound_column()
    {
        var grid = new Grid { BindingContext = new BindingContext() };
        var manualColumn = new DataGridViewTextBoxColumn
        {
            Name = "NameColumn",
            DataPropertyName = nameof(Person.Name),
            HeaderText = "Display name",
            Width = 240,
        };
        grid.Columns.Add(manualColumn);

        grid.DataSource = new BindingList<Person> { new() { Name = "Ann" } };

        Assert.Single(
            grid.Columns.Cast<DataGridViewColumn>(),
            column => column.DataPropertyName == nameof(Person.Name));
        var reboundColumn = Assert.IsType<DataGridViewTextBoxColumn>(grid.Columns["NameColumn"]);
        Assert.NotSame(manualColumn, reboundColumn);
        Assert.Equal("Display name", reboundColumn.HeaderText);
        Assert.Equal(240, reboundColumn.Width);
        Assert.True(reboundColumn.IsDataBound);
    }

    [Fact]
    public void A_manual_column_with_no_matching_property_remains_unbound_and_is_preserved()
    {
        var grid = new Grid { BindingContext = new BindingContext() };
        var unmatchedColumn = new DataGridViewTextBoxColumn
        {
            Name = "ExternalValue",
            DataPropertyName = "MissingProperty",
        };
        Assert.False(unmatchedColumn.IsDataBound);
        grid.Columns.Add(unmatchedColumn);

        grid.DataSource = new BindingList<Person> { new() { Name = "Ann" } };

        Assert.Same(unmatchedColumn, grid.Columns["ExternalValue"]);
        Assert.False(unmatchedColumn.IsDataBound);
        Assert.Equal(3, grid.Columns.Count);
    }

    [Fact]
    public void A_column_that_was_bound_to_the_previous_schema_is_removed_when_the_field_disappears()
    {
        var grid = new Grid { BindingContext = new BindingContext() };
        var nameColumn = new DataGridViewTextBoxColumn
        {
            Name = "PersonName",
            DataPropertyName = nameof(Person.Name),
        };
        grid.Columns.Add(nameColumn);
        grid.DataSource = new BindingList<Person> { new() { Name = "Ann" } };
        Assert.True(grid.Columns["PersonName"]!.IsDataBound);

        grid.DataSource = new BindingList<Product> { new() { Price = 5 } };

        Assert.Null(grid.Columns["PersonName"]);
        Assert.NotNull(grid.Columns[nameof(Product.Price)]);
    }

    [Fact]
    public void Adding_a_matching_column_after_binding_marks_it_bound_and_populates_existing_rows()
    {
        var grid = new Grid { BindingContext = new BindingContext() };
        grid.DataSource = new BindingList<Person> { new() { Name = "Ann" } };
        var addedColumn = new DataGridViewTextBoxColumn
        {
            Name = "ManualName",
            DataPropertyName = nameof(Person.Name),
        };
        Assert.False(addedColumn.IsDataBound);

        grid.Columns.Add(addedColumn);

        Assert.True(addedColumn.IsDataBound);
        Assert.Equal("Ann", grid.Rows[0].Cells[addedColumn.Index].Value);
    }

    [Fact]
    public void Changing_a_bound_column_property_name_refreshes_its_bound_state()
    {
        var grid = new Grid { BindingContext = new BindingContext() };
        grid.DataSource = new BindingList<Person> { new() { Name = "Ann", Age = 30 } };
        var column = grid.Columns[nameof(Person.Name)]!;

        column.DataPropertyName = "MissingProperty";

        Assert.False(column.IsDataBound);

        column.DataPropertyName = nameof(Person.Age);

        Assert.True(column.IsDataBound);
    }

    [Fact]
    public void Cloning_or_removing_a_bound_column_does_not_leave_the_detached_column_marked_bound()
    {
        var grid = new Grid { BindingContext = new BindingContext() };
        grid.DataSource = new BindingList<Person> { new() { Name = "Ann" } };
        var boundColumn = grid.Columns[nameof(Person.Name)]!;

        var clone = (DataGridViewColumn)boundColumn.Clone();
        grid.Columns.Remove(boundColumn);

        Assert.False(clone.IsDataBound);
        Assert.False(boundColumn.IsDataBound);
    }

    [Fact]
    public void Rebinding_clones_each_duplicate_bound_user_column()
    {
        var grid = new Grid { BindingContext = new BindingContext() };
        var firstManualColumn = new DataGridViewTextBoxColumn
        {
            Name = "PrimaryName",
            DataPropertyName = nameof(Person.Name),
            HeaderText = "Primary",
            Width = 210,
        };
        var secondManualColumn = new DataGridViewTextBoxColumn
        {
            Name = "AlternateName",
            DataPropertyName = nameof(Person.Name),
            HeaderText = "Alternate",
            Width = 260,
        };
        grid.Columns.Add(firstManualColumn);
        grid.Columns.Add(secondManualColumn);

        grid.DataSource = new BindingList<Person> { new() { Name = "Ann" } };

        var nameColumns = grid.Columns
            .Cast<DataGridViewColumn>()
            .Where(column => column.DataPropertyName == nameof(Person.Name))
            .ToArray();
        Assert.Equal(2, nameColumns.Length);
        Assert.DoesNotContain(firstManualColumn, nameColumns);
        Assert.DoesNotContain(secondManualColumn, nameColumns);
        Assert.Contains(nameColumns, column => column.HeaderText == "Primary" && column.Width == 210);
        Assert.Contains(nameColumns, column => column.HeaderText == "Alternate" && column.Width == 260);
    }

    [Fact]
    public void Rebinding_uses_the_custom_bound_column_clone_override()
    {
        var grid = new Grid { BindingContext = new BindingContext() };
        var manualColumn = new CloneTrackingColumn
        {
            Name = "CustomName",
            DataPropertyName = nameof(Person.Name),
        };
        grid.Columns.Add(manualColumn);

        grid.DataSource = new BindingList<Person> { new() { Name = "Ann" } };

        var reboundColumn = Assert.IsType<CloneTrackingColumn>(grid.Columns["CustomName"]);
        Assert.NotSame(manualColumn, reboundColumn);
        Assert.True(reboundColumn.WasCloned);
    }

    [Fact]
    public void A_removed_generated_column_is_generated_again_on_rebind()
    {
        using var grid = new Grid { BindingContext = new BindingContext() };
        grid.DataSource = new BindingList<Person>();
        grid.Columns.Remove(grid.Columns["Name"]!);

        grid.DataSource = new BindingList<Person>();

        Assert.NotNull(grid.Columns["Name"]);
        Assert.Equal(2, grid.Columns.Count);
    }

    [Fact]
    public void Matching_user_column_names_are_case_insensitive()
    {
        using var grid = new Grid { BindingContext = new BindingContext() };
        var manualColumn = new DataGridViewTextBoxColumn { DataPropertyName = "name" };
        grid.Columns.Add(manualColumn);

        grid.DataSource = new BindingList<Person> { new() { Name = "Ann" } };

        Assert.Equal(2, grid.Columns.Count);
        Assert.Equal("Ann", grid.Rows[0].Cells[0].Value);
    }

    [Fact]
    public void List_properties_are_not_generated_as_text_columns()
    {
        using var grid = new Grid { BindingContext = new BindingContext() };

        grid.DataSource = new BindingList<RelatedValues>();

        Assert.Single(grid.Columns);
        Assert.Equal(nameof(RelatedValues.Name), grid.Columns[0].DataPropertyName);
    }

    private sealed class RelatedValues
    {
        public string Name { get; set; } = string.Empty;

        public BindingList<Person> Children { get; set; } = new();
    }

    private sealed class CloneTrackingColumn : DataGridViewTextBoxColumn
    {
        public bool WasCloned { get; private set; }

        public override object Clone()
        {
            var clone = (CloneTrackingColumn)base.Clone();
            clone.WasCloned = true;

            return clone;
        }
    }

    private sealed class DescriptorRefreshList<T> : BindingList<T>
    {
        public void RaisePropertyDescriptorChanged()
        {
            OnListChanged(new ListChangedEventArgs(ListChangedType.PropertyDescriptorChanged, -1));
        }
    }

    [Fact]
    public void Image_bytes_and_icons_generate_image_columns()
    {
        var grid = new Grid { BindingContext = new BindingContext() };

        grid.DataSource = new BindingList<ImageValues>();

        Assert.IsType<DataGridViewImageColumn>(grid.Columns[nameof(ImageValues.Photo)]);
        Assert.IsType<DataGridViewImageColumn>(grid.Columns[nameof(ImageValues.Bytes)]);
        var iconColumn = Assert.IsType<DataGridViewImageColumn>(grid.Columns[nameof(ImageValues.Icon)]);
        Assert.True(iconColumn.ValuesAreIcons);
    }

    [Fact]
    public void CheckState_generates_a_three_state_checkbox_column()
    {
        var grid = new Grid { BindingContext = new BindingContext() };

        grid.DataSource = new BindingList<ImageValues>();

        var stateColumn = Assert.IsType<DataGridViewCheckBoxColumn>(grid.Columns[nameof(ImageValues.State)]);
        Assert.True(stateColumn.ThreeState);
    }
}
