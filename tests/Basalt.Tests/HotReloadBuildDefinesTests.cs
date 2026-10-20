using System.Text;
using Basalt.Workspace.HotReload;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.VisualBasic;

namespace Basalt.Tests;

/// <summary>
/// The constants the build passed to the compiler, put back into a project whose options lost them, as
/// MSBuildWorkspace does on macOS and Linux.
/// </summary>
public sealed class HotReloadBuildDefinesTests
{
    [Fact]
    public void TheEvaluatedListIsReadWithItsStringAndNumberValues()
    {
        var defines = HotReloadBuildDefines.Parse(
            "CONFIG=\"Debug\",DEBUG=-1,TRACE=-1,_MyType=\"Console\",PLATFORM=\"AnyCPU\",FEATURE_X=True");

        Assert.NotNull(defines);
        Assert.Equal("Debug", defines["CONFIG"]);
        Assert.Equal("Console", defines["_MyType"]);
        Assert.Equal(-1, Convert.ToInt32(defines["DEBUG"]));
        Assert.Equal(true, defines["FEATURE_X"]);
    }

    [Fact]
    public async Task AProjectThatLostTheConstantsCompilesAsTheBuildDidOnceTheyAreBack()
    {
        // Without CONFIG the Debug-only line is not compiled, as MSBuildWorkspace leaves it on macOS and Linux.
        // The BC30002 of a lost _MyType appears only in a project MSBuild opened; HotReloadSessionTests covers it.
        var source = """
            Module Program
                Sub Main()
            #If CONFIG = "Debug" Then
                    Dim debugOnly As Integer = 1
            #End If
                End Sub
            End Module
            """;
        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject("App", LanguageNames.VisualBasic)
            .WithCompilationOptions(new VisualBasicCompilationOptions(OutputKind.ConsoleApplication))
            .AddMetadataReferences(Net10References())
            .AddDocument("Program.vb", source).Project;
        var defines = HotReloadBuildDefines.Parse("CONFIG=\"Debug\",DEBUG=-1,TRACE=-1,_MyType=\"Empty\"")!;
        Assert.DoesNotContain("debugOnly", await DeclaredNamesAsync(project));

        var repaired = HotReloadBuildDefines.Apply(project, defines);

        Assert.Empty(await ErrorsOfAsync(repaired));
        Assert.Contains("debugOnly", await DeclaredNamesAsync(repaired));
    }

    /// <summary>The define value a dotnet build wrote into its PDB (measured), with VBC_VER in a comma culture.</summary>
    private const string MeasuredPdbDefines =
        "TRACE=-1,NET8_0_OR_GREATER=-1,NETCOREAPP2_2_OR_GREATER=-1,NET10_0=-1,_MyType=\"Empty\",NETCOREAPP=-1,"
        + "CONFIG=\"Debug\",NET=-1,PLATFORM=\"AnyCPU\",NET10_0_OR_GREATER=-1,DEBUG=-1,VBC_VER=17,13,TARGET=\"exe\"";

    [Fact]
    public void TheListInThePdbIsReadWithItsLateConstantsAndWithoutTheCompilersOwnTwo()
    {
        var defines = HotReloadBuildDefines.ParseFromPdb(MeasuredPdbDefines);

        Assert.NotNull(defines);
        Assert.Equal(-1, Convert.ToInt32(defines["NET"]));
        Assert.Equal(-1, Convert.ToInt32(defines["NET10_0_OR_GREATER"]));
        Assert.Equal("Empty", defines["_MyType"]);
        Assert.Equal("Debug", defines["CONFIG"]);
        Assert.DoesNotContain("VBC_VER", defines.Keys);
        Assert.DoesNotContain("TARGET", defines.Keys);
        Assert.Equal(11, defines.Count);
    }

    [Theory]
    [InlineData("VBC_VER=17.13,TARGET=\"exe\"")]
    [InlineData("TARGET=\"exe\",VBC_VER=17,13")]
    public void TheDecimalSeparatorOfTheCompilerVersionDoesNotBreakTheList(string compilerOwned)
    {
        var defines = HotReloadBuildDefines.ParseFromPdb("DEBUG=-1," + compilerOwned + ",TRACE=-1");

        Assert.NotNull(defines);
        Assert.Equal(["DEBUG", "TRACE"], defines.Keys.Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void AValueWithADecimalCommaKeepsItsConstantAndItsNumber()
    {
        // A user's <DefineConstants>APP_LEVEL=1.5</DefineConstants>, written in a culture that has a decimal comma.
        var defines = HotReloadBuildDefines.ParseFromPdb("DEBUG=-1,APP_LEVEL=1,5,TRACE=-1,VBC_VER=17,13,TARGET=\"exe\"");

        Assert.NotNull(defines);
        Assert.Equal(["APP_LEVEL", "DEBUG", "TRACE"], defines.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(1.5, Convert.ToDouble(defines["APP_LEVEL"], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void AStringValueWithACommaInsideItsQuotesIsOneConstant()
    {
        var defines = HotReloadBuildDefines.ParseFromPdb("GREETING=\"a,b\",DEBUG=-1");

        Assert.NotNull(defines);
        Assert.Equal("a,b", defines["GREETING"]);
        Assert.Equal(2, defines.Count);
    }

    [Theory]
    [InlineData("1,5,DEBUG=-1")]
    [InlineData("DEBUG=-1,FEATURE=")]
    public void AListTheCompilerCannotReadIsNull(string defineValue)
    {
        Assert.Null(HotReloadBuildDefines.ParseFromPdb(defineValue));
    }

    [Fact]
    public void AnOptionsRecordWithAnUnreadableListIsNoRecord()
    {
        var blob = Encoding.UTF8.GetBytes("option-strict\0Off\0define\0,5,DEBUG=-1\0");

        Assert.Null(HotReloadBuildOptions.Parse(blob));
    }

    [Fact]
    public void TheOptionsRecordIsReadFromItsNullSeparatedStrings()
    {
        var blob = Encoding.UTF8.GetBytes(
            "version\02\0option-strict\0Custom\0option-infer\0True\0define\0DEBUG=-1,VBC_VER=17,13,TARGET=\"exe\"\0");

        var options = HotReloadBuildOptions.Parse(blob);

        Assert.NotNull(options);
        Assert.Equal(["DEBUG"], options.Defines.Keys.ToArray());
    }

    private static Compilation CompileWith(
        VisualBasicParseOptions parseOptions,
        Func<VisualBasicCompilationOptions, VisualBasicCompilationOptions>? changeOptions = null)
    {
        var options = new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary, parseOptions: parseOptions);
        var tree = VisualBasicSyntaxTree.ParseText("Public Class C\nEnd Class", parseOptions);

        return VisualBasicCompilation.Create("C", [tree], options: changeOptions?.Invoke(options) ?? options);
    }

    private static HotReloadBuildOptions BuildRecording(string defines, string moreOptions = "") =>
        HotReloadBuildOptions.Parse(Encoding.UTF8.GetBytes(
            "option-strict\0Off\0option-infer\0True\0option-explicit\0True\0option-compare-text\0False\0"
            + moreOptions + "define\0" + defines + "\0"))!;

    private static VisualBasicParseOptions Constants(params (string Name, object Value)[] constants) =>
        VisualBasicParseOptions.Default.WithPreprocessorSymbols(
            constants.Select(constant => new KeyValuePair<string, object>(constant.Name, constant.Value)));

    [Fact]
    public void ACompilationBuiltFromTheSameConstantsAndOptionsAgreesWithTheBuild()
    {
        var build = BuildRecording("DEBUG=-1,_MyType=\"Empty\",VBC_VER=17,13,TARGET=\"exe\"");
        var compilation = CompileWith(Constants(("DEBUG", -1), ("_MYTYPE", "Empty")));

        Assert.Null(build.DescribeMismatch(compilation));
    }

    [Fact]
    public void AMissingOrExtraConstantIsAMismatch()
    {
        var build = BuildRecording("DEBUG=-1,NET=-1");

        Assert.Contains("constants", build.DescribeMismatch(CompileWith(Constants(("DEBUG", -1)))), StringComparison.Ordinal);
        Assert.Contains(
            "constants",
            build.DescribeMismatch(CompileWith(Constants(("DEBUG", -1), ("NET", -1), ("EXTRA", 1)))),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ADifferentLanguageOptionIsAMismatch()
    {
        var build = BuildRecording("DEBUG=-1");
        var compilation = CompileWith(Constants(("DEBUG", -1)), options => options.WithOptionStrict(OptionStrict.On));

        Assert.Contains("option-strict", build.DescribeMismatch(compilation), StringComparison.Ordinal);
    }

    [Fact]
    public void AnApplyKeepsTheWorkspacesOwnConstantsAndLetsTheBuildsWin()
    {
        using var workspace = new AdhocWorkspace();
        var parseOptions = Constants(("VBC_VER", "17.13"), ("DEBUG", 0), ("_MYTYPE", "Windows"));
        var project = workspace.AddProject("App", LanguageNames.VisualBasic)
            .WithParseOptions(parseOptions)
            .WithCompilationOptions(new VisualBasicCompilationOptions(OutputKind.ConsoleApplication, parseOptions: parseOptions));
        var build = HotReloadBuildDefines.ParseFromPdb("DEBUG=-1,_MyType=\"Empty\"")!;

        var merged = (VisualBasicParseOptions)HotReloadBuildDefines.Apply(project, build).ParseOptions!;
        var symbols = merged.PreprocessorSymbols.ToDictionary(symbol => symbol.Key, symbol => symbol.Value, StringComparer.OrdinalIgnoreCase);

        Assert.Equal("17.13", symbols["VBC_VER"]);
        Assert.Equal(-1, Convert.ToInt32(symbols["DEBUG"]));
        Assert.Equal("Empty", symbols["_MyType"]);
        Assert.Equal(3, symbols.Count);
    }

    private static async Task<IReadOnlyList<string>> DeclaredNamesAsync(Project project)
    {
        var tree = await project.Documents.Single().GetSyntaxTreeAsync();
        var root = await tree!.GetRootAsync();

        return root.DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.VisualBasic.Syntax.ModifiedIdentifierSyntax>()
            .Select(identifier => identifier.Identifier.Text)
            .ToList();
    }

    private static async Task<IReadOnlyList<Diagnostic>> ErrorsOfAsync(Project project)
    {
        var compilation = await project.GetCompilationAsync();

        return compilation!.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToList();
    }

    private static IEnumerable<MetadataReference> Net10References() =>
        Directory.EnumerateFiles(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "*.dll")
            .Where(IsManaged)
            .Select(file => MetadataReference.CreateFromFile(file));

    private static bool IsManaged(string file)
    {
        try
        {
            System.Reflection.AssemblyName.GetAssemblyName(file);
            return true;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }
}
