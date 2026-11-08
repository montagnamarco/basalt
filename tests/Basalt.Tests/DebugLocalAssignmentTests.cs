using Basalt.Workspace.Debugging;

namespace Basalt.Tests;

public sealed class DebugLocalAssignmentTests
{
    [Theory]
    [InlineData("total = 17", "total", "17")]
    [InlineData("[Class] = True", "Class", "true")]
    [InlineData("name = \"C:\\folder\"", "name", "\"C:\\\\folder\"")]
    [InlineData("name = Nothing", "name", "null")]
    [InlineData("initial = \"A\"c", "initial", "'A'")]
    public void ParsesOnlyTheSupportedLiteralAndKeepsTheRealIdentifier(string source, string name, string adapterValue)
    {
        var assignment = Assert.IsType<DebugLocalAssignment>(DebugLocalAssignment.Parse(source));

        Assert.Equal(name, assignment.Name);
        Assert.Equal(adapterValue, assignment.AdapterValue);
    }

    [Theory]
    [InlineData("total = -17")]
    [InlineData("total = +17")]
    public void AllowsSignedNumericLiterals(string source) => Assert.NotNull(DebugLocalAssignment.Parse(source));

    [Theory]
    [InlineData("customer.Name = \"Ada\"")]
    [InlineData("values(0) = 17")]
    [InlineData("total += 1")]
    [InlineData("total = Compute()")]
    [InlineData("total = 1 : Console.WriteLine(\"side effect\")")]
    [InlineData("total = 1\ntotal = 2")]
    [InlineData("#Const FLAG = True\ntotal = 1")]
    [InlineData("dateValue = #1/1/2026#")]
    [InlineData("total = other")]
    [InlineData("total = 1 + 2")]
    [InlineData("total = -True")]
    [InlineData("total =")]
    [InlineData("Console.WriteLine(17)")]
    public void RefusesCodeAndUnsupportedAssignmentTargets(string source) => Assert.Null(DebugLocalAssignment.Parse(source));
}
