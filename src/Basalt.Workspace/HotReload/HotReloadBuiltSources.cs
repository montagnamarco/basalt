using System.Reflection.Metadata;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Basalt.Workspace.HotReload;

/// <summary>
/// The source files the program was built from, as they were when the program was about to be launched, to bring
/// a compilation back to the text the build compiled. The build records in the PDB, for every source file, the
/// hash of the bytes the compiler read; edits typed between the build and the launch would otherwise end up in the
/// baseline, which would then describe code the program does not hold.
/// </summary>
/// <remarks>
/// <para>
/// The files are read once, when the session is prepared, and never again; only bytes are read and hashed then,
/// because the launch waits for it. A save made after the launch is an edit to apply, not a reason to distrust the
/// baseline, and the compilation is taken a moment later than the launch, so reading the disk at that point would
/// take a save for a stale build.
/// </para>
/// <para>
/// A file whose bytes are not the ones the build hashed cannot be trusted, and the session is turned off. A
/// compilation whose text differs from a file that did match (typed but not saved at the launch) is not a
/// problem: the tree is replaced with the text the build read, and the typing is an ordinary edit applied on the
/// next save. A file of the project that the build did not read is taken out of the baseline, so that the next
/// apply sees it as added.
/// </para>
/// <para>
/// Source-generated trees are in the PDB, and in the workspace, under a rooted path below obj that names the
/// generator and is not a file (measured with an SDK build: obj/Debug/net10.0/&lt;generator&gt;/&lt;type&gt;/hint.g.vb,
/// absent from the disk unless EmitCompilerGeneratedFiles is set). They cannot be told from a deleted source by
/// the path, so the caller says which they are, from the project's source-generated documents.
/// </para>
/// </remarks>
internal sealed class HotReloadBuiltSources
{
    private static readonly Guid Sha256 = new("8829d00f-11b8-4213-878b-770e8597ac16");
    private static readonly Guid Sha1 = new("ff1816ec-aa5e-4d10-87f7-6f4963833460");

    /// <summary>One source file of the build: the path the PDB gives, what is wrong with it, and the bytes the hash vouches for.</summary>
    private sealed record BuiltDocument(string Path, HotReloadDisabledReason? Problem, byte[]? Bytes, Guid Algorithm);

    /// <summary>What <see cref="Reconcile"/> made of a compilation: the one to build the baseline from, or why not.</summary>
    public readonly record struct Verdict(Compilation? Compilation, HotReloadDisabledReason? Reason, string? Detail);

    private readonly List<BuiltDocument> _documents;

    private HotReloadBuiltSources(List<BuiltDocument> documents) => _documents = documents;

    /// <summary>Reads every source file the PDB lists and checks it against the hash the compiler recorded.</summary>
    public static HotReloadBuiltSources Capture(MetadataReader pdbReader)
    {
        var documents = new List<BuiltDocument>();

        foreach (var handle in pdbReader.Documents)
        {
            var document = pdbReader.GetDocument(handle);

            if (document.Name.IsNil) continue;

            var path = pdbReader.GetString(document.Name);
            var hash = document.Hash.IsNil ? null : pdbReader.GetBlobBytes(document.Hash);
            var algorithm = document.HashAlgorithm.IsNil ? Guid.Empty : pdbReader.GetGuid(document.HashAlgorithm);

            documents.Add(Read(path, algorithm, hash));
        }

        return new HotReloadBuiltSources(documents);
    }

    private static BuiltDocument Read(string path, Guid algorithm, byte[]? recorded)
    {
        byte[] bytes;

        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new BuiltDocument(path, HotReloadDisabledReason.SourceMissing, null, algorithm);
        }

        var problem = HashEquals(algorithm, recorded, bytes) ? (HotReloadDisabledReason?)null : HotReloadDisabledReason.SourceChangedAfterBuild;

        return new BuiltDocument(path, problem, bytes, algorithm);
    }

    private static bool HashEquals(Guid algorithm, byte[]? recorded, byte[] bytes)
    {
        if (recorded is null) return true;

        byte[]? hash = null;

        if (algorithm == Sha256) hash = SHA256.HashData(bytes);
        else if (algorithm == Sha1) hash = SHA1.HashData(bytes);

        // An algorithm this does not know cannot be compared; the text comparison still stands.
        return hash is null || hash.AsSpan().SequenceEqual(recorded);
    }

    /// <summary>
    /// The compilation with every source file given the text the build read, or the reason it cannot be used.
    /// Trees without a path have no file. <paramref name="generatedPaths"/> are the trees a source generator made,
    /// which are left alone.
    /// </summary>
    public Verdict Reconcile(Compilation compilation, IReadOnlyCollection<string> generatedPaths, CancellationToken ct)
    {
        var documents = new Dictionary<string, BuiltDocument>(PathIdentity.Comparer);

        foreach (var document in _documents) documents[CanonicalOf(document.Path)] = document;

        var generated = new HashSet<string>(generatedPaths.Select(CanonicalOf), PathIdentity.Comparer);
        var matched = 0;

        foreach (var tree in compilation.SyntaxTrees)
        {
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(tree.FilePath)) continue;

            var key = CanonicalOf(tree.FilePath);

            // Generated trees are not counted as matched: only the project's own files prove that the PDB lists
            // sources under the paths the workspace uses.
            if (generated.Contains(key)) continue;

            // The build did not read this file: the program lacks its types, and a baseline that held them would
            // let a later delta refer to them. Without it, the next apply sees the file as added.
            if (!documents.TryGetValue(key, out var built))
            {
                compilation = compilation.RemoveSyntaxTrees(tree);
                continue;
            }

            matched++;

            if (built.Problem is { } problem) return new Verdict(null, problem, tree.FilePath);

            var builtText = Decode(built.Bytes!, built.Algorithm);

            if (!builtText.ContentEquals(tree.GetText(ct))) compilation = compilation.ReplaceSyntaxTree(tree, tree.WithChangedText(builtText));
        }

        // Paths the compiler mapped (deterministic builds with a path map) cannot be told from other files, and
        // guessing which is which would hide the very edits this exists to find.
        if (matched == 0 && documents.Count > 0) return new Verdict(null, HotReloadDisabledReason.SourcesNotListed, null);

        return new Verdict(compilation, null, null);
    }

    private static string CanonicalOf(string path)
    {
        try
        {
            return PathIdentity.Canonical(path);
        }
        catch (InvalidOperationException)
        {
            return Path.GetFullPath(path);
        }
    }

    /// <summary>
    /// The text of a file as the compiler reads one: UTF-8 (a byte order mark names the encoding it belongs to),
    /// and when the bytes are not valid UTF-8, Windows-1252, the code page of a file saved by an ANSI editor.
    /// </summary>
    private static SourceText Decode(byte[] bytes, Guid algorithm)
    {
        var checksumAlgorithm = algorithm == Sha256 ? SourceHashAlgorithm.Sha256 : SourceHashAlgorithm.Sha1;
        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        try
        {
            return SourceText.From(bytes, bytes.Length, strictUtf8, checksumAlgorithm);
        }
        catch (Exception ex) when (ex is DecoderFallbackException or InvalidDataException)
        {
            // The code pages ship with the runtime; Latin-1 is Windows-1252 but for a few punctuation marks.
            var ansi = CodePagesEncodingProvider.Instance.GetEncoding(1252) ?? Encoding.Latin1;

            return SourceText.From(bytes, bytes.Length, ansi, checksumAlgorithm);
        }
    }
}
