using System.Drawing;
using System.Windows.Forms;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Grid = System.Windows.Forms.DataGridView;

namespace Basalt.Forms.Tests.DataGridView;

[Collection(SharedStateCollection.Name)]
public sealed class DataGridViewHeaderDividerCompatibilityTests
{
    [AvaloniaFact]
    public void Double_clicking_a_header_divider_resizes_without_sorting_or_raising_thread_exceptions()
    {
        var grid = new Grid { Size = new Size(260, 160) };
        grid.Columns.Add("Value", "Value");
        grid.Columns.Add("Other", "Other");
        grid.Rows.Add((object)1, (object)2);
        grid.Rows.Add((object)3, (object)4);
        grid.Columns[0].Width = 30;
        grid.Rows[0].Cells[0].Value = "A much wider value than thirty pixels";
        var firstRowBeforeClick = grid.Rows[0];
        var sortedCalls = 0;
        Exception? threadException = null;
        grid.Sorted += (_, _) => sortedCalls++;

        var form = new Form { ClientSize = new Size(300, 200) };
        form.Controls.Add(grid);
        form.Show();
        Dispatcher.UIThread.RunJobs();
        grid.Focus();

        System.Threading.ThreadExceptionEventHandler captureException = (_, args) => threadException = args.Exception;
        Application.ThreadException += captureException;
        try
        {
            var dividerX = grid.GetCellDisplayRectangle(0, -1, cutOverflow: false).Right;
            var dividerPoint = new Point(dividerX, 5);
            grid.RaiseMouseDown(MouseButtons.Left, 2, dividerPoint);
            grid.RaiseMouseUp(MouseButtons.Left, 2, dividerPoint, releasedOverThisControl: true);
        }
        finally
        {
            Application.ThreadException -= captureException;
        }

        Assert.Null(threadException);
        Assert.Equal(0, sortedCalls);
        Assert.Same(firstRowBeforeClick, grid.Rows[0]);
        Assert.Equal(SortOrder.None, grid.SortOrder);
        Assert.True(grid.Columns[0].Width > 30);

        form.Close();
    }
}
