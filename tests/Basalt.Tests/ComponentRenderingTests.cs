using static Basalt.Tests.ComponentRendering;

namespace Basalt.Tests;

/// <summary>
/// Visual Basic components rendered by Blazor itself, checked by the markup
/// they produce.
/// </summary>
/// <remarks>
/// The other component tests read the generated code; these run it. A render
/// tree that compiles can still be one Blazor rejects, or one that puts
/// content in the wrong place, and only rendering it says which. Events are
/// exercised in a browser by the end-to-end tests.
/// </remarks>
public class ComponentRenderingTests
{
    [Fact]
    public async Task ACustomEventCanUseATypedMethodReference()
    {
        var html = await RenderAsync("Page", ["""
            Namespace Global.ProbeEvents
                <Microsoft.AspNetCore.Components.EventHandler("onmousebasaltprobe", GetType(ProbeEventArgs), True, True)>
                Public Class EventHandlers
                End Class

                Public Class ProbeEventArgs
                    Inherits EventArgs
                End Class
            End Namespace
            """],
            Component("Page", """
                @Imports ProbeEvents
                <button @onmousebasaltprobe="AddressOf Receive">Probe</button>
                @Code
                    Private Sub Receive(args As ProbeEventArgs)
                    End Sub
                End Code
                """));

        Assert.Contains("Probe</button>", html);
    }

    private const string Parameter = "<Parameter>";

    [Fact]
    public async Task LocalAndImportedEventDeclarationsCanBothSupplyArgumentTypes()
    {
        var library = Emit(GeneratorRun.Run("VbComponentGenerator", new GeneratorRun.Setup
        {
            ProjectDirectory = Site,
            AssemblyName = "LibraryEvents",
            Code = ["""
                Namespace LibraryEvents
                    <Microsoft.AspNetCore.Components.EventHandler("onlibraryprobe", GetType(LibraryArgs), True, True)>
                    Public Class EventHandlers
                    End Class

                    Public Class LibraryArgs
                        Inherits EventArgs
                    End Class
                End Namespace
                """],
        }));

        var page = GeneratorRun.Run("VbComponentGenerator", new GeneratorRun.Setup
        {
            ProjectDirectory = Site,
            OptionStrict = true,
            Code = ["""
                Namespace LocalEvents
                    <Microsoft.AspNetCore.Components.EventHandler("onlocalprobe", GetType(LocalArgs), True, True)>
                    Public Class EventHandlers
                    End Class

                    Public Class LocalArgs
                        Inherits EventArgs
                    End Class
                End Namespace
                """],
            References = [Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(library)],
        }, Component("Page", """
            @Namespace LocalEvents
            @Imports LibraryEvents
            <button @onlocalprobe="AddressOf ReceiveLocal">Local</button>
            <button @onlibraryprobe="AddressOf ReceiveLibrary">Library</button>
            @Code
                Private Sub ReceiveLocal(args As LocalArgs)
                End Sub

                Private Sub ReceiveLibrary(args As LibraryArgs)
                End Sub
            End Code
            """));

        var html = await RenderAsync("Page", page, library);
        Assert.Contains("Local</button>", html);
        Assert.Contains("Library</button>", html);
    }

    [Fact]
    public async Task ALocalEventDeclarationCannotRetypeTheBuiltInInputEvent()
    {
        var html = await RenderAsync("Page", ["""
            Namespace ProbeEvents
                <Microsoft.AspNetCore.Components.EventHandler("oninput", GetType(EventArgs), True, True)>
                Public Class EventHandlers
                End Class
            End Namespace
            """],
            Component("Page", """
                @Namespace ProbeEvents
                <input @oninput="AddressOf ReceiveInput" />
                @Code
                    Private Sub ReceiveInput(args As ChangeEventArgs)
                    End Sub
                End Code
                """));

        Assert.Contains("<input", html);
    }

    private static readonly (string, string) Card = Component("Card", $"""
        <section><header>@Header</header><div class="body">@ChildContent</div></section>
        @Code
            {Parameter} Public Property Header As RenderFragment
            {Parameter} Public Property ChildContent As RenderFragment
        End Code
        """);

    [Fact]
    public async Task NamedFragmentsRenderWhereTheComponentPutsThem()
    {
        var html = await RenderAsync("Page", [], Card,
            Component("Page", """
                <Card>
                    <Header><b>Orders</b></Header>
                    <ChildContent><p>Three open</p></ChildContent>
                </Card>
                """));

        Assert.Contains("<header><b>Orders</b></header>", html);
        Assert.Contains("<div class=\"body\"><p>Three open</p></div>", html);
    }

    [Fact]
    public async Task ChildContentWithoutANameIsTheComponentsContent()
    {
        var html = await RenderAsync("Page", [], Card,
            Component("Page", "<Card><p>plain</p></Card>\n"));

        Assert.Contains("<div class=\"body\"><p>plain</p></div>", html);
    }

    [Fact]
    public async Task AFragmentOfTHandsItsValueToTheContent()
    {
        var html = await RenderAsync("Page", [],
            Component("Grid", $"""
                @typeparam TItem
                <ul>
                @For Each item In Items
                    @<li>@Row(item)</li>
                Next
                </ul>
                @Code
                    {Parameter} Public Property Items As IEnumerable(Of TItem)
                    {Parameter} Public Property Row As RenderFragment(Of TItem)
                End Code
                """),
            Component("Page", """
                <Grid Items="@numbers">
                    <Row Context="n"><span>@(n * 10)</span></Row>
                </Grid>
                @Code
                    Private numbers As Integer() = {1, 2, 3}
                End Code
                """));

        Assert.Contains("<li><span>10</span></li><li><span>20</span></li><li><span>30</span></li>", html.Replace("\n", "").Replace(" ", ""));
    }

    [Fact]
    public async Task TypedParametersArriveAsTheirTypes()
    {
        var html = await RenderAsync("Page", [],
            Component("Stepper", $"""
                <p>@(Count * 2) @(If(Big, "big", "small")) @Label</p>
                @Code
                    {Parameter} Public Property Count As Integer
                    {Parameter} Public Property Big As Boolean
                    {Parameter} Public Property Label As String = ""
                End Code
                """),
            Component("Page", """<Stepper Count="21" Big="True" Label="done" />"""));

        Assert.Contains("<p>42 big done</p>", html);
    }

    [Fact]
    public async Task ACascadedValueArrivesInADescendant()
    {
        var html = await RenderAsync("Page",
            [
                """
                Namespace Components
                    Public Class Theme
                        Public Property Name As String = ""
                    End Class
                End Namespace
                """,
            ],
            Component("Child", """
                <p>@(If(Current Is Nothing, "none", Current.Name))</p>
                @Code
                    <CascadingParameter> Public Property Current As Theme
                End Code
                """),
            Component("Page", """
                <CascadingValue Value="@theme"><div><Child /></div></CascadingValue>
                @Code
                    Private theme As New Theme With {.Name = "dark"}
                End Code
                """));

        Assert.Contains("<p>dark</p>", html);
    }

    [Fact]
    public async Task MixedAttributesAndDirectiveAttributesRender()
    {
        var html = await RenderAsync("Page", [],
            Component("Page", """
                <div class="card @kind" title="@kind" @key="kind" @attributes="extra">x</div>
                <input type="checkbox" @bind="done" />
                @Code
                    Private kind As String = "wide"
                    Private done As Boolean = True
                    Private extra As New Dictionary(Of String, Object) From {{"data-id", "7"}}
                End Code
                """));

        Assert.Contains("class=\"card wide\"", html);
        Assert.Contains("title=\"wide\"", html);
        Assert.Contains("data-id=\"7\"", html);
        Assert.Contains("checked", html);
    }

    [Fact]
    public async Task ComponentsInsideComponentsRenderInsideEachOther()
    {
        var html = await RenderAsync("Page", [], Card,
            Component("Page", "<Card><Card><em>deep</em></Card></Card>\n"));

        // The inner Card's own line break follows its </section>.
        Assert.Contains("<div class=\"body\"><section><header></header><div class=\"body\"><em>deep</em></div></section></div>", html.Replace("\n", ""));
    }

    [Fact]
    public async Task AComponentLibraryInVisualBasicIsUsedLikeAnyOther()
    {
        // A Razor class library written in Visual Basic, compiled on its own
        // and referenced: its components are found, typed and inferred from
        // metadata as the project's own are.
        var library = GeneratorRun.Run("VbComponentGenerator",
            new GeneratorRun.Setup { ProjectDirectory = Site, OptionStrict = true, AssemblyName = "Widgets", RootNamespace = "Widgets" },
            Component("Badge", $"""
                <span class="badge">@(Count + 1) @ChildContent</span>
                @Code
                    {Parameter} Public Property Count As Integer
                    {Parameter} Public Property ChildContent As RenderFragment
                End Code
                """),
            Component("Tile", $"""
                @typeparam TItem
                <div class="tile">@Item</div>
                @Code
                    {Parameter} Public Property Item As TItem
                End Code
                """));

        var widgets = Emit(library);

        var app = GeneratorRun.Run("VbComponentGenerator",
            new GeneratorRun.Setup
            {
                ProjectDirectory = Site,
                OptionStrict = true,
                AssemblyName = "App",
                RootNamespace = "App",
                References = [Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(widgets)],
            },
            Component("Page", """
                @Imports Widgets.Components
                <Badge Count="2">new</Badge>
                <Tile Item="@(40 + 2)" />
                """));

        var page = Assert.Single(app.Sources).Value;

        Assert.Contains("OpenComponent(Of Global.Widgets.Components.Badge)", page);
        Assert.Contains("OpenComponent(Of Global.Widgets.Components.Tile(Of Integer))", page);

        var html = await RenderAsync("Page", app, widgets);

        Assert.Contains("<span class=\"badge\">3 new</span>", html);
        Assert.Contains("<div class=\"tile\">42</div>", html);
    }

    [Fact]
    public async Task SectionContentFillsItsOutlet()
    {
        // As a layout's <SectionOutlet SectionName="top" /> is filled by a
        // page's <SectionContent SectionName="top">.
        var html = await RenderAsync("Page", [],
            Component("Page", """
                @Imports Microsoft.AspNetCore.Components.Sections
                <header><SectionOutlet SectionName="top" /></header>
                <SectionContent SectionName="top"><b>from the page</b></SectionContent>
                """));

        Assert.Contains("<header><b>from the page</b></header>", html);
    }

    [Fact]
    public async Task ANamedCascadeReachesOnlyTheParameterOfThatName()
    {
        var html = await RenderAsync("Page", [],
            Component("Child", $"""
                <p>@(If(Accent, "?")) @(If(Other, "?"))</p>
                @Code
                    <CascadingParameter(Name:="Accent")> Public Property Accent As String
                    <CascadingParameter(Name:="Other")> Public Property Other As String
                End Code
                """),
            Component("Page", """
                <CascadingValue Name="Accent" Value="@("teal")"><Child /></CascadingValue>
                """));

        Assert.Contains("<p>teal ?</p>", html);
    }
}
