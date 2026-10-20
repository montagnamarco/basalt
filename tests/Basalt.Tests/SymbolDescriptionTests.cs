using Basalt.Extensibility;

namespace Basalt.Tests;

/// <summary>
/// The shared description model.
///
/// The point of the abstraction: a tooltip draws what it is given without
/// knowing where it came from. Visual Basic fills it from Roslyn.
/// </summary>
public class SymbolDescriptionModelTests
{
    [Fact]
    public void ASignatureCanBeReadAsPlainText()
    {
        var description = new SymbolDescription(
        [
            SymbolPart.Keyword("Function"),
            SymbolPart.Plain(" "),
            SymbolPart.Name("Greet"),
            SymbolPart.Plain("("),
            SymbolPart.Parameter("name"),
            SymbolPart.Plain(")")
        ]);

        Assert.Equal("Function Greet(name)", description.PlainSignature);
    }

    [Fact]
    public void APartKnowsWhatKindOfThingItIs()
    {
        // The parts carry meaning rather than appearance: the tooltip decides
        // that a parameter is bold, and decides it the same way for every
        // language.
        var description = new SymbolDescription([SymbolPart.Parameter("count")]);

        Assert.Equal(SymbolPartKind.ParameterName, description.Signature[0].Kind);
    }

    [Fact]
    public void NoActiveParameterMeansMinusOne()
    {
        // Hovering a name is not writing a call: nothing should be bold.
        var description = SymbolDescription.FromText("Dim x As Integer");

        Assert.Equal(-1, description.ActiveParameter);
    }

    [Fact]
    public void AParameterReadsAsNameAndType()
    {
        Assert.Equal("count As Integer",
            new ParameterDescription("count", "Integer").Display);
    }

    [Fact]
    public void AParameterWithoutATypeIsJustItsName()
    {
        Assert.Equal("count", new ParameterDescription("count").Display);
    }
}
