using System.Collections.Immutable;
using System.IO.Pipes;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using Basalt.Workspace.Debugging;
using Basalt.Workspace.Immediate;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace Basalt.Workspace.HotReload;

/// <summary>
/// One program run with hot reload: the IDE's side of the pipe its <see cref="HotReloadAgent"/> connects to, and
/// the Roslyn baseline the next delta is computed against.
/// </summary>
/// <remarks>
/// <para>
/// A session is made in two steps so that starting the program never waits for a compilation.
/// <see cref="PrepareAsync"/> reads the program as built and opens the pipe, and gives the environment to launch
/// with; <see cref="InitializeAsync"/> then takes the compilation, while the program starts, and builds the
/// baseline. <see cref="ApplyAsync"/> waits for it.
/// </para>
/// <para>
/// The baseline and the compilation it came from advance together, and only when the program has taken the
/// delta. A delta that failed, on either side, leaves both where they were, so the next try starts from what the
/// program really has. The one exception is an update the program did not answer: it may still land, so the
/// state is unknown and the session is disabled.
/// </para>
/// </remarks>
public sealed class HotReloadSession : IAsyncDisposable
{
    private static readonly Guid SlotMapKind = new("755F52A8-91C5-45BE-B4B8-209571E552BD");
    private static readonly Guid LambdaMapKind = new("A643004C-0240-496F-A783-30D64F4979DE");
    private static readonly Guid StateMachineMapKind = new("8B78CD68-2EDE-420B-980B-E15884B8AAA3");

    private const string AgentAccepted = "ok";

    /// <summary>Why the session was turned off, with the one argument its words take.</summary>
    private sealed record DisabledState(HotReloadDisabledReason Reason, string? Detail);

    /// <summary>How long the program may take to apply a delta. It is a metadata update, not a computation.</summary>
    private static readonly TimeSpan ReplyLimit = TimeSpan.FromSeconds(10);

    private readonly NamedPipeServerStream _pipe;
    private readonly ModuleMetadata _module;
    private readonly PEReader _peReader;
    private readonly MetadataReader _metadata;
    private readonly MetadataReaderProvider _pdbProvider;
    private readonly string _assemblyName;
    private readonly HotReloadBuildOptions _buildOptions;
    private readonly HotReloadBuiltSources _builtSources;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _applyGate = new(1, 1);
    private readonly Lock _initializeLock = new();
    private readonly Task _accepting;

    private EmitBaseline? _baseline;
    private Compilation? _runningCompilation;
    private Task? _initializing;
    private volatile DisabledState? _disabled;
    private volatile bool _accepted;
    private volatile bool _lost;
    private volatile bool _disposed;

    private HotReloadSession(
        NamedPipeServerStream pipe,
        ModuleMetadata module,
        PEReader peReader,
        MetadataReaderProvider pdbProvider,
        string assemblyName,
        HotReloadBuildOptions buildOptions,
        HotReloadBuiltSources builtSources,
        IReadOnlyDictionary<string, string> environment)
    {
        _pipe = pipe;
        _module = module;
        _peReader = peReader;
        _metadata = peReader.GetMetadataReader();
        _pdbProvider = pdbProvider;
        _assemblyName = assemblyName;
        _buildOptions = buildOptions;
        _builtSources = builtSources;
        Environment = environment;
        _accepting = AcceptAgentAsync();
    }

    /// <summary>The variables to add to the launched program's environment.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; }

    /// <summary>
    /// The conditional compilation constants the build used, read from its PDB, for the caller to apply to every
    /// project it compiles (<see cref="HotReloadBuildDefines.Apply"/>).
    /// </summary>
    public IReadOnlyDictionary<string, object> BuildDefines => _buildOptions.Defines;

    /// <summary>Whether the program has connected and the pipe still stands.</summary>
    public bool IsConnected => _accepted && !_lost && _pipe.IsConnected;

    /// <summary>Why the session cannot apply anything, once it knows; null while it can.</summary>
    public HotReloadDisabledReason? DisabledReason => _disabled?.Reason;

    /// <summary>The path, diagnostic or exception text that <see cref="DisabledReason"/> is about; null when it has none.</summary>
    public string? DisabledDetail => _disabled?.Detail;

    /// <summary>For tests: holds an apply inside its turn, where the readers must stay alive.</summary>
    internal Func<Task>? ApplyHoldForTests { get; set; }

    /// <summary>For tests: whether the program's files are still readable.</summary>
    internal bool ReadersAreUsable => _pdbProvider.GetMetadataReader().Documents.Count >= 0 && _module.GetMetadataReader().IsAssembly;

    /// <summary>
    /// Reads the program as built and opens the pipe it will connect to. Nothing here compiles the user's code:
    /// it is the part that must finish before the program is launched.
    /// </summary>
    /// <exception cref="HotReloadUnavailableException">The build has no portable PDB, or the agent did not compile.</exception>
    public static Task<HotReloadSession> PrepareAsync(string builtAssemblyPath, InstalledRuntime runtime, CancellationToken ct)
    {
        return Task.Run(() => Prepare(builtAssemblyPath, runtime), ct);
    }

    private static HotReloadSession Prepare(string builtAssemblyPath, InstalledRuntime runtime)
    {
        // The bytes of the program about to be launched, kept in memory: the build may replace the file, and
        // nothing here may keep it locked while the program runs.
        var image = ImmutableCollectionsMarshal.AsImmutableArray(File.ReadAllBytes(builtAssemblyPath));
        var peReader = new PEReader(image);
        MetadataReaderProvider? pdbProvider = null;
        ModuleMetadata? module = null;
        NamedPipeServerStream? pipe = null;

        try
        {
            var metadata = peReader.GetMetadataReader();
            var assemblyName = metadata.GetString(metadata.GetAssemblyDefinition().Name);
            var moduleVersionId = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);

            if (!peReader.TryOpenAssociatedPortablePdb(builtAssemblyPath, OpenCopyIfExists, out pdbProvider, out _)
                || pdbProvider is null)
            {
                throw new HotReloadUnavailableException(HotReloadUnavailableReason.NoPortablePdb, builtAssemblyPath);
            }

            // Before the agent is compiled or the pipe opened: with no record of the build's options nothing can say
            // a compilation is the program's, and a launch that waited for hot reload would wait for nothing.
            var buildOptions = HotReloadBuildOptions.ReadFrom(pdbProvider.GetMetadataReader())
                ?? throw new HotReloadUnavailableException(HotReloadUnavailableReason.BuildOptionsUnreadable, builtAssemblyPath);

            var hookPath = EnsureAgent(runtime);

            // Read now, just before the launch: see HotReloadBuiltSources for why the disk is not read again.
            var builtSources = HotReloadBuiltSources.Capture(pdbProvider.GetMetadataReader());
            module = ModuleMetadata.CreateFromImage(image);

            var pipeName = "basalt-hr-" + Guid.NewGuid().ToString("N");
            if (!OperatingSystem.IsWindows())
            {
                // Unix domain sockets have a short path limit. An absolute pipe name keeps
                // both processes independent of the length or location of their temporary directories.
                pipeName = Path.Combine("/tmp", pipeName);
            }

            pipe = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            var existingHooks = System.Environment.GetEnvironmentVariable(DebuggerWaitHook.StartupHooksVariable);
            var environment = HotReloadAgent.EnvironmentFor(hookPath, pipeName, moduleVersionId, existingHooks);

            return new HotReloadSession(pipe, module, peReader, pdbProvider, assemblyName, buildOptions, builtSources, environment);
        }
        catch
        {
            pipe?.Dispose();
            module?.Dispose();
            pdbProvider?.Dispose();
            peReader.Dispose();
            throw;
        }
    }

    private static string EnsureAgent(InstalledRuntime runtime)
    {
        try
        {
            return HotReloadAgent.EnsureFor(runtime);
        }
        catch (InvalidOperationException ex)
        {
            throw new HotReloadUnavailableException(HotReloadUnavailableReason.AgentDidNotCompile, ex.Message);
        }
    }

    private void Disable(HotReloadDisabledReason reason, string? detail) => _disabled = new DisabledState(reason, detail);

    /// <summary>
    /// Builds the baseline from the compilation the program was built from, taken with the build's constants
    /// applied. Does not throw for a compilation that cannot be used: the session is disabled instead, with the
    /// reason in <see cref="DisabledReason"/> and in every result of <see cref="ApplyAsync"/>. Called once.
    /// </summary>
    /// <exception cref="InvalidOperationException">Called a second time.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled; the session is then disabled.</exception>
    public Task InitializeAsync(Compilation launchCompilation, CancellationToken ct) =>
        InitializeAsync(launchCompilation, [], ct);

    /// <summary>
    /// <see cref="InitializeAsync(Compilation, CancellationToken)"/> for a project that has source generators.
    /// </summary>
    /// <param name="launchCompilation">The project compiled with the build's constants applied.</param>
    /// <param name="generatedFilePaths">
    /// The paths of the trees the generators made (the file paths of <c>Project.GetSourceGeneratedDocumentsAsync()</c>).
    /// They name no file, so the sources check leaves them alone.
    /// </param>
    /// <param name="ct">Cancels the initialization.</param>
    public Task InitializeAsync(Compilation launchCompilation, IReadOnlyCollection<string> generatedFilePaths, CancellationToken ct)
    {
        lock (_initializeLock)
        {
            if (_initializing is not null) throw new InvalidOperationException("The session was already initialized.");

            _initializing = Task.Run(() => Initialize(launchCompilation, generatedFilePaths, ct), CancellationToken.None);

            return _initializing;
        }
    }

    private void Initialize(Compilation launchCompilation, IReadOnlyCollection<string> generatedFilePaths, CancellationToken ct)
    {
        try
        {
            var compilation = FindUsableCompilation(launchCompilation, generatedFilePaths, ct);

            if (compilation is null) return;

            _baseline = EmitBaseline.CreateInitialBaseline(
                compilation,
                _module,
                handle => ReadEncDebugInfo(_pdbProvider.GetMetadataReader(), handle),
                handle => ReadLocalSignature(_peReader, _metadata, handle),
                hasPortableDebugInformation: true);

            _runningCompilation = compilation;
        }
        catch (OperationCanceledException)
        {
            Disable(HotReloadDisabledReason.Cancelled, null);
            throw;
        }
        catch (Exception ex)
        {
            Disable(HotReloadDisabledReason.BaselineFailed, ex.Message);
        }
    }

    /// <summary>
    /// The compilation to build the baseline from, or null after turning the session off. The text of each file is
    /// brought back to what the build read; then a compilation with errors cannot be diffed against, and one with
    /// other constants or options compiles other code than the program holds.
    /// </summary>
    private Compilation? FindUsableCompilation(
        Compilation launchCompilation,
        IReadOnlyCollection<string> generatedFilePaths,
        CancellationToken ct)
    {
        if (launchCompilation.Language != LanguageNames.VisualBasic)
        {
            Disable(HotReloadDisabledReason.NotVisualBasic, null);
            return null;
        }

        var built = _builtSources.Reconcile(launchCompilation, generatedFilePaths, ct);

        if (built.Compilation is null)
        {
            Disable(built.Reason!.Value, built.Detail);
            return null;
        }

        var errors = ImmediateProgram.ErrorsOf(built.Compilation.GetDiagnostics(ct));

        if (errors.Count > 0)
        {
            Disable(HotReloadDisabledReason.LaunchCompilationHasErrors, string.Join("; ", errors.Take(3)));
            return null;
        }

        var mismatch = _buildOptions.DescribeMismatch(built.Compilation);

        if (mismatch is not null)
        {
            Disable(HotReloadDisabledReason.BuildOptionsDiffer, mismatch);
            return null;
        }

        return built.Compilation;
    }

    /// <summary>
    /// Sends the program the edits made since the last apply. Calls are served one at a time, and wait for
    /// <see cref="InitializeAsync"/> to finish.
    /// </summary>
    /// <exception cref="OperationCanceledException">The token was cancelled, or the session was disposed.</exception>
    public async Task<HotReloadResult> ApplyAsync(Compilation currentCompilation, CancellationToken ct)
    {
        // The lifetime source is disposed with the session, and its token is not available afterwards.
        if (_disposed) return Result(HotReloadOutcome.NotConnected);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);

        await _applyGate.WaitAsync(linked.Token).ConfigureAwait(false);

        try
        {
            if (_disposed) return Result(HotReloadOutcome.NotConnected);

            var notReady = await WaitUntilInitializedAsync(linked.Token).ConfigureAwait(false);

            if (notReady is not null) return notReady;

            return await Task.Run(() => ApplyCore(currentCompilation, linked.Token), linked.Token).ConfigureAwait(false);
        }
        finally
        {
            _applyGate.Release();
        }
    }

    /// <summary>The result to give instead of applying, or null when the session is ready.</summary>
    private async Task<HotReloadResult?> WaitUntilInitializedAsync(CancellationToken ct)
    {
        var initializing = _initializing;

        if (initializing is null) return Disabled(new DisabledState(HotReloadDisabledReason.NotInitialized, null));

        try
        {
            await initializing.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The initialization itself was cancelled by its caller; it left its reason behind.
        }

        var disabled = _disabled;

        return disabled is null ? null : Disabled(disabled);
    }

    private async Task<HotReloadResult> ApplyCore(Compilation editedCompilation, CancellationToken ct)
    {
        if (ApplyHoldForTests is { } hold) await hold().ConfigureAwait(false);

        if (!IsConnected) return Result(HotReloadOutcome.NotConnected);

        var currentCompilation = WithEncodedSources(editedCompilation);

        // Before anything else, even before "nothing changed": a save that does not compile should say so, and
        // code being typed is rarely valid. The launch compilation had no errors, so these are the edit's.
        var errors = ImmediateProgram.ErrorsOf(currentCompilation.GetDiagnostics(ct));

        if (errors.Count > 0) return Result(HotReloadOutcome.CompileErrors, detail: string.Join("\n", errors));

        var analysis = HotReloadChangeAnalyzer.Analyze(_runningCompilation!, currentCompilation, ct);

        if (!analysis.HasChanges) return Result(HotReloadOutcome.NoChanges);

        if (analysis.RestartReason is { } reason) return Restart(reason);

        var delta = EmitDelta(currentCompilation, analysis, ct, out var failure);

        if (delta is null) return failure!;

        var reply = await SendAsync(delta, ct).ConfigureAwait(false);

        if (reply.TimedOut) return Disabled(_disabled!);

        if (reply.Text is null) return Result(HotReloadOutcome.NotConnected);

        if (reply.Text != AgentAccepted) return Result(HotReloadOutcome.AgentFailed, detail: reply.Text);

        _baseline = delta.Difference.Baseline!;
        _runningCompilation = currentCompilation;

        return Result(HotReloadOutcome.Applied, analysis.UpdatedMembers);
    }

    /// <summary>What Roslyn produced for one apply: the new baseline and the three streams the runtime takes.</summary>
    private sealed record Delta(EmitDifferenceResult Difference, byte[] Metadata, byte[] Il, byte[] Pdb);

    /// <summary>What came back from the program: its answer, or nothing for a lost pipe, or a missed deadline.</summary>
    private readonly record struct AgentReply(string? Text, bool TimedOut);

    private Delta? EmitDelta(
        Compilation currentCompilation,
        HotReloadAnalysis analysis,
        CancellationToken ct,
        out HotReloadResult? failure)
    {
        failure = null;

        using var metadataDelta = new MemoryStream();
        using var ilDelta = new MemoryStream();
        using var pdbDelta = new MemoryStream();

        try
        {
            var difference = currentCompilation.EmitDifference(
                _baseline!,
                analysis.Edits,
                _ => false,
                metadataDelta,
                ilDelta,
                pdbDelta,
                ct);

            if (difference.Success)
                return new Delta(difference, metadataDelta.ToArray(), ilDelta.ToArray(), pdbDelta.ToArray());

            var errors = ImmediateProgram.ErrorsOf(difference.Diagnostics);
            failure = Restart(HotReloadRestartReason.EmitFailed, string.Join("\n", errors));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failure = Restart(HotReloadRestartReason.EmitFailed, ex.Message);
        }

        return null;
    }

    private async Task<AgentReply> SendAsync(Delta delta, CancellationToken ct)
    {
        var message = new MemoryStream();

        using (var writer = new BinaryWriter(message, Encoding.UTF8, leaveOpen: true))
        {
            WriteBlock(writer, Encoding.UTF8.GetBytes(_assemblyName));
            WriteBlock(writer, delta.Metadata);
            WriteBlock(writer, delta.Il);
            WriteBlock(writer, delta.Pdb);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ReplyLimit);

        try
        {
            await _pipe.WriteAsync(message.ToArray(), deadline.Token).ConfigureAwait(false);
            await _pipe.FlushAsync(deadline.Token).ConfigureAwait(false);

            var lengthBytes = new byte[sizeof(int)];
            await _pipe.ReadExactlyAsync(lengthBytes, deadline.Token).ConfigureAwait(false);

            var reply = new byte[BitConverter.ToInt32(lengthBytes)];
            await _pipe.ReadExactlyAsync(reply, deadline.Token).ConfigureAwait(false);

            return new AgentReply(Encoding.UTF8.GetString(reply), TimedOut: false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // ReadExactly ends in EndOfStreamException, an IOException, when the program has gone.
            _lost = true;
            return new AgentReply(null, TimedOut: false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The delta may still be applied after the deadline, and a later one built on the baseline we kept
            // would then land on a program that already has this one.
            _lost = true;
            Disable(HotReloadDisabledReason.AgentDidNotAnswer, null);
            return new AgentReply(null, TimedOut: true);
        }
        catch (OperationCanceledException)
        {
            // Half a message may be on the pipe, and the agent would read the next one out of step.
            _lost = true;
            throw;
        }
    }

    /// <summary>
    /// The compilation with every source text given an encoding. Text an editor hands to Roslyn from memory has
    /// none, and a delta that carries debug information for it fails with BC37236; the build wrote its files as
    /// UTF-8, which is what the PDB records.
    /// </summary>
    private static Compilation WithEncodedSources(Compilation compilation)
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            var text = tree.GetText();

            if (text.Encoding is not null) continue;

            var encoded = SourceText.From(text.ToString(), Encoding.UTF8, text.ChecksumAlgorithm);
            compilation = compilation.ReplaceSyntaxTree(tree, tree.WithChangedText(encoded));
        }

        return compilation;
    }

    private static void WriteBlock(BinaryWriter writer, byte[] block)
    {
        writer.Write(block.Length);
        writer.Write(block);
    }

    private async Task AcceptAgentAsync()
    {
        try
        {
            await _pipe.WaitForConnectionAsync(_lifetime.Token).ConfigureAwait(false);
            _accepted = true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Disposed before the program connected: there is nobody to tell.
        }
    }

    private static HotReloadResult Result(HotReloadOutcome outcome, IReadOnlyList<string>? members = null, string? detail = null) =>
        new(outcome, members ?? [], null, detail);

    private static HotReloadResult Disabled(DisabledState state) =>
        new(HotReloadOutcome.Disabled, [], null, state.Detail, state.Reason);

    private static HotReloadResult Restart(HotReloadRestartReason reason, string? detail = null) =>
        new(HotReloadOutcome.NeedsRestart, [], reason, detail);

    /// <summary>
    /// The PDB beside the program, copied into memory so that its file is closed again at once.
    /// </summary>
    private static Stream? OpenCopyIfExists(string path) =>
        File.Exists(path) ? new MemoryStream(File.ReadAllBytes(path)) : null;

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;

        _lifetime.Cancel();
        _lost = true;

        await _pipe.DisposeAsync().ConfigureAwait(false);
        await _accepting.ConfigureAwait(false);
        await FinishInitializationAsync().ConfigureAwait(false);

        // An apply in flight is inside EmitDifference, reading these. The cancel above is ending it; wait for
        // it to let go before the readers are freed.
        await _applyGate.WaitAsync().ConfigureAwait(false);

        try
        {
            _disposed = true;
            _pdbProvider.Dispose();
            _peReader.Dispose();
            _module.Dispose();

            // _lifetime is not disposed: an apply that began a moment ago may still read its token, and the source
            // holds no timer or handle that would leak.
        }
        finally
        {
            _applyGate.Release();
        }
    }

    private async Task FinishInitializationAsync()
    {
        var initializing = _initializing;

        if (initializing is null) return;

        try
        {
            await initializing.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by its caller; the baseline is not wanted.
        }
    }

    // The slot, lambda and state machine maps Roslyn wrote into the PDB are what lets it keep the locals of a
    // method it changes; the baseline asks for them method by method.
    private static EditAndContinueMethodDebugInformation ReadEncDebugInfo(MetadataReader pdbReader, MethodDefinitionHandle method)
    {
        var slotMap = ImmutableArray<byte>.Empty;
        var lambdaMap = ImmutableArray<byte>.Empty;
        var stateMachineMap = ImmutableArray<byte>.Empty;

        foreach (var handle in pdbReader.GetCustomDebugInformation(method))
        {
            var information = pdbReader.GetCustomDebugInformation(handle);
            var kind = pdbReader.GetGuid(information.Kind);
            var blob = pdbReader.GetBlobContent(information.Value);

            if (kind == SlotMapKind) slotMap = blob;
            else if (kind == LambdaMapKind) lambdaMap = blob;
            else if (kind == StateMachineMapKind) stateMachineMap = blob;
        }

        return EditAndContinueMethodDebugInformation.Create(slotMap, lambdaMap, stateMachineMap);
    }

    private static StandaloneSignatureHandle ReadLocalSignature(PEReader peReader, MetadataReader metadata, MethodDefinitionHandle method)
    {
        var relativeAddress = metadata.GetMethodDefinition(method).RelativeVirtualAddress;

        return relativeAddress == 0 ? default : peReader.GetMethodBody(relativeAddress).LocalSignature;
    }
}
