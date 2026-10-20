using Basalt.Workspace.Immediate;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.VisualBasic;

namespace Basalt.Workspace.HotReload;

/// <summary>
/// A .NET startup hook that lets the IDE change the code of a program while it runs: it connects back to the
/// IDE over a named pipe and applies each metadata, IL and PDB delta it is sent with
/// <c>MetadataUpdater.ApplyUpdate</c>.
/// </summary>
/// <remarks>
/// <para>
/// The program is launched with "dotnet run --no-build", so the dotnet CLI process receives DOTNET_STARTUP_HOOKS
/// too, and so would load this hook. The hook runs only in the process whose entry assembly is the built program
/// (<see cref="ModuleVersionIdVariable"/>) and stays inert in the CLI, leaving every variable in place for the child.
/// </para>
/// <para>
/// The runtime accepts a delta only for an assembly loaded while DOTNET_MODIFIABLE_ASSEMBLIES is "debug";
/// without it ApplyUpdate throws "The assembly can not be edited or changed." Like <see cref="Debugging.DebuggerWaitHook"/>,
/// the hook is compiled against the installed runtime the program runs on and kept per runtime version.
/// </para>
/// </remarks>
public static class HotReloadAgent
{
    /// <summary>The variable naming the pipe the IDE listens on; the hook does nothing without it.</summary>
    public const string PipeVariable = "BASALT_HOT_RELOAD_PIPE";

    /// <summary>
    /// The variable holding the module version id of the program's assembly, which names the one process the hook
    /// serves. An id rather than a path: a path can be spelled several ways (links, junctions, drive substitutes),
    /// and the id is what the build wrote into the file.
    /// </summary>
    public const string ModuleVersionIdVariable = "BASALT_HOT_RELOAD_MVID";

    /// <summary>The runtime's variable that allows an assembly to receive deltas.</summary>
    public const string ModifiableAssembliesVariable = "DOTNET_MODIFIABLE_ASSEMBLIES";

    private const string AssemblyName = "Basalt.HotReloadAgent";

    /// <summary>
    /// The hook's source. The runtime looks for a type named StartupHook, outside any namespace, with a static
    /// Initialize. A message is four blocks, each an Int32 length and bytes: the assembly's simple name in UTF-8,
    /// then the metadata, IL and PDB deltas; the reply is one such block, "ok" or the text of what went wrong.
    /// Nothing leaves the hook as an exception: a failed start leaves the program unchanged, and a lost pipe
    /// ends the thread.
    /// </summary>
    internal const string Source = """
        Imports System
        Imports System.Collections.Generic
        Imports System.IO
        Imports System.IO.Pipes
        Imports System.Reflection
        Imports System.Reflection.Metadata
        Imports System.Text

        Friend Class StartupHook
            Public Shared Sub Initialize()
                Try
                    Dim pipeName As String = Environment.GetEnvironmentVariable("BASALT_HOT_RELOAD_PIPE")
                    Dim target As String = Environment.GetEnvironmentVariable("BASALT_HOT_RELOAD_MVID")

                    If String.IsNullOrEmpty(pipeName) OrElse Not IsTarget(target) Then Return

                    Dim userHooks As String = Environment.GetEnvironmentVariable("BASALT_USER_STARTUP_HOOKS")
                    Environment.SetEnvironmentVariable("BASALT_HOT_RELOAD_PIPE", Nothing)
                    Environment.SetEnvironmentVariable("BASALT_HOT_RELOAD_MVID", Nothing)
                    Environment.SetEnvironmentVariable("BASALT_USER_STARTUP_HOOKS", Nothing)
                    Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", If(String.IsNullOrEmpty(userHooks), Nothing, userHooks))

                    Dim worker As New System.Threading.Thread(Sub() Serve(pipeName))
                    worker.IsBackground = True
                    worker.Name = "Basalt hot reload"
                    worker.Start()
                Catch
                End Try
            End Sub

            Private Shared Function IsTarget(target As String) As Boolean
                Dim expected As Guid
                If Not Guid.TryParse(target, expected) Then Return False

                Dim entry As Assembly = Assembly.GetEntryAssembly()
                If entry Is Nothing Then Return False

                Return entry.ManifestModule.ModuleVersionId = expected
            End Function

            Private Shared Sub Serve(pipeName As String)
                Try
                    Using pipe As New NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly)
                        pipe.Connect(30000)

                        Dim reader As New BinaryReader(pipe)
                        Dim writer As New BinaryWriter(pipe)

                        Do
                            Dim assemblyName As String = Encoding.UTF8.GetString(ReadBlock(reader))
                            Dim metadata As Byte() = ReadBlock(reader)
                            Dim il As Byte() = ReadBlock(reader)
                            Dim pdb As Byte() = ReadBlock(reader)

                            Dim reply As Byte() = Encoding.UTF8.GetBytes(Apply(assemblyName, metadata, il, pdb))
                            writer.Write(reply.Length)
                            writer.Write(reply)
                            writer.Flush()
                        Loop
                    End Using
                Catch
                End Try
            End Sub

            Private Shared Function ReadBlock(reader As BinaryReader) As Byte()
                Dim length As Integer = reader.ReadInt32()
                Dim block As Byte() = reader.ReadBytes(length)
                If block.Length <> length Then Throw New EndOfStreamException()
                Return block
            End Function

            Private Shared Function Apply(assemblyName As String, metadata As Byte(), il As Byte(), pdb As Byte()) As String
                Try
                    Dim loaded As Assembly = Nothing

                    For Each candidate As Assembly In AppDomain.CurrentDomain.GetAssemblies()
                        If candidate.GetName().Name = assemblyName Then loaded = candidate
                    Next

                    If loaded Is Nothing Then Return "The assembly " & assemblyName & " is not loaded."

                    MetadataUpdater.ApplyUpdate(loaded, metadata, il, pdb)
                Catch ex As Exception
                    Return ex.GetType().FullName & ": " & ex.Message
                End Try

                NotifyHandlers()
                Return "ok"
            End Function

            ' The update is already in: a handler that fails must not turn it into a failure, nor stop the others.
            Private Shared Sub NotifyHandlers()
                Dim handlers As List(Of Type) = FindHandlers()

                For Each handler As Type In handlers
                    Invoke(handler, "ClearCache")
                Next

                For Each handler As Type In handlers
                    Invoke(handler, "UpdateApplication")
                Next
            End Sub

            Private Shared Function FindHandlers() As List(Of Type)
                Dim handlers As New List(Of Type)

                For Each candidate As Assembly In AppDomain.CurrentDomain.GetAssemblies()
                    Try
                        For Each attribute As Object In candidate.GetCustomAttributes(GetType(MetadataUpdateHandlerAttribute), False)
                            Dim handler As Type = DirectCast(attribute, MetadataUpdateHandlerAttribute).HandlerType
                            If Not handlers.Contains(handler) Then handlers.Add(handler)
                        Next
                    Catch
                    End Try
                Next

                Return handlers
            End Function

            Private Shared Sub Invoke(handler As Type, methodName As String)
                Try
                    Dim method As MethodInfo = handler.GetMethod(methodName, BindingFlags.Static Or BindingFlags.Public Or BindingFlags.NonPublic, Nothing, New Type() {GetType(Type())}, Nothing)
                    If method Is Nothing Then Return

                    method.Invoke(Nothing, New Object() {Nothing})
                Catch
                End Try
            End Sub
        End Class
        """;

    /// <summary>A short digest of <see cref="Source"/>, naming the folder its compiled form is kept in.</summary>
    private static readonly string SourceFingerprint = Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Source)))[..12];

    /// <summary>Where the compiled hooks are kept, one folder per runtime version.</summary>
    public static string DefaultCacheFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".basalt", "hot-reload");

    /// <summary>
    /// The hook compiled for a runtime, compiling it the first time. Throws when the compiler refuses it, which
    /// would be a defect here, not in the user's program.
    /// </summary>
    public static string EnsureFor(InstalledRuntime runtime, string? cacheFolder = null)
    {
        // Keyed by the source too, so a change to the hook is compiled again rather than read from an old copy.
        var folder = Path.Combine(cacheFolder ?? DefaultCacheFolder, runtime.Version + "-" + SourceFingerprint);
        var path = Path.Combine(folder, AssemblyName + ".dll");

        if (File.Exists(path)) return path;

        Directory.CreateDirectory(folder);

        var references = Directory.EnumerateFiles(runtime.Folder, "*.dll")
            .Where(IsManaged)
            .Select(file => (MetadataReference)MetadataReference.CreateFromFile(file));

        var compilation = VisualBasicCompilation.Create(
            AssemblyName,
            [VisualBasicSyntaxTree.ParseText(Source)],
            references,
            new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary, rootNamespace: ""));

        // Written beside, then moved: two IDEs starting a program at once must not load a half-written file.
        var temporary = Path.Combine(folder, $"{AssemblyName}.{Guid.NewGuid():N}.tmp");

        using (var output = File.Create(temporary))
        {
            var result = compilation.Emit(output);

            if (!result.Success)
            {
                output.Close();
                File.Delete(temporary);
                throw new InvalidOperationException(
                    "The hot reload agent did not compile: " + string.Join("; ", ImmediateProgram.ErrorsOf(result.Diagnostics)));
            }
        }

        try
        {
            File.Move(temporary, path, overwrite: false);
        }
        catch (IOException) when (File.Exists(path))
        {
            // Another start compiled it first; theirs is the same.
            File.Delete(temporary);
        }

        return path;
    }

    /// <summary>
    /// The environment that makes a program connect to the IDE and accept deltas, joined to any hooks the
    /// user's own environment already names.
    /// </summary>
    public static IReadOnlyDictionary<string, string> EnvironmentFor(
        string hookPath,
        string pipeName,
        Guid targetModuleVersionId,
        string? existingHooks)
    {
        var hooks = string.IsNullOrEmpty(existingHooks) ? hookPath : hookPath + Path.PathSeparator + existingHooks;

        var environment = new Dictionary<string, string>
        {
            [Debugging.DebuggerWaitHook.StartupHooksVariable] = hooks,
            [PipeVariable] = pipeName,
            [ModuleVersionIdVariable] = targetModuleVersionId.ToString("D"),
            [ModifiableAssembliesVariable] = "debug",
        };

        if (!string.IsNullOrEmpty(existingHooks)) environment[Debugging.DebuggerWaitHook.UserHooksVariable] = existingHooks;

        return environment;
    }

    private static bool IsManaged(string file)
    {
        try
        {
            System.Reflection.AssemblyName.GetAssemblyName(file);
            return true;
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException)
        {
            return false;
        }
    }
}
