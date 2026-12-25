using System.Text;
using Basalt.Workspace.Ai.Copilot;

namespace Basalt.Tests;

/// <summary>
/// The two places a language server client goes wrong without crashing:
/// where it says a position is, and where it thinks a message ends.
/// </summary>
public class CopilotProtocolTests
{
    // ------------------------------------------------------------------
    // Positions. LSP counts UTF-16 code units from zero; a .NET string
    // already does, so what must be right is the line structure.
    // ------------------------------------------------------------------
    [Fact]
    public void AnOffsetOnTheFirstLineIsItsColumn()
    {
        Assert.Equal(new LspPosition(0, 3), LspPositions.ToPosition("Dim x", 3));
    }

    [Fact]
    public void ACrLfCountsAsOneLineBreak()
    {
        const string text = "ab\r\ncd\r\nef";

        Assert.Equal(new LspPosition(1, 0), LspPositions.ToPosition(text, 4));
        Assert.Equal(new LspPosition(1, 2), LspPositions.ToPosition(text, 6));
        Assert.Equal(new LspPosition(2, 1), LspPositions.ToPosition(text, 9));
    }

    [Fact]
    public void AnOffsetBetweenTheCrAndTheLfIsTheEndOfItsLine()
    {
        // Offset 3 is inside the "\r\n" of "ab\r\ncd": no position of its own, so the end of line 0.
        Assert.Equal(new LspPosition(0, 2), LspPositions.ToPosition("ab\r\ncd", 3));
    }

    [Fact]
    public void ALoneCrAndALoneLfEachEndALine()
    {
        Assert.Equal(new LspPosition(1, 1), LspPositions.ToPosition("a\rbc", 3));
        Assert.Equal(new LspPosition(2, 0), LspPositions.ToPosition("a\nb\nc", 4));
    }

    [Fact]
    public void ACharacterOutsideTheBasicPlaneIsTwoUnits()
    {
        // U+1F600 is a surrogate pair: the column after it is 2, not 1, and the next character is at 3.
        var text = "\U0001F600x";

        Assert.Equal(2, text.IndexOf('x'));
        Assert.Equal(new LspPosition(0, 2), LspPositions.ToPosition(text, 2));
        Assert.Equal(2, LspPositions.ToOffset(text, new LspPosition(0, 2)));
    }

    [Fact]
    public void ATabIsOneColumnWhateverTheTabWidth()
    {
        Assert.Equal(new LspPosition(0, 3), LspPositions.ToPosition("\t\t\tx", 3));
        Assert.Equal(3, LspPositions.ToOffset("\t\t\tx", new LspPosition(0, 3)));
    }

    [Fact]
    public void ABeyondTheEndColumnIsClampedToTheEndOfItsLine()
    {
        const string text = "ab\r\ncd";

        // Not into the "\r\n", and not into the next line.
        Assert.Equal(2, LspPositions.ToOffset(text, new LspPosition(0, 99)));
        Assert.Equal(6, LspPositions.ToOffset(text, new LspPosition(1, 99)));
        Assert.Equal(6, LspPositions.ToOffset(text, new LspPosition(7, 0)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("one line")]
    [InlineData("a\r\nb\r\n\r\nc")]
    [InlineData("\tx\n\U0001F600\ty\rz")]
    [InlineData("ends with break\r\n")]
    public void EveryOffsetThatHasAPositionRoundTrips(string text)
    {
        for (var offset = 0; offset <= text.Length; offset++)
        {
            var insideCrLf = offset > 0 && offset < text.Length && text[offset - 1] == '\r' && text[offset] == '\n';

            if (insideCrLf) continue;

            Assert.Equal(offset, LspPositions.ToOffset(text, LspPositions.ToPosition(text, offset)));
        }
    }

    // ------------------------------------------------------------------
    // Incremental changes: applying the one edit must give the new text,
    // for edits that touch the awkward places.
    // ------------------------------------------------------------------
    [Theory]
    [InlineData("Dim x", "Dim xy")]
    [InlineData("Dim x", "Dim")]
    [InlineData("a\r\nb", "a\r\nxb")]
    [InlineData("a\r\nb", "a\nb")]
    [InlineData("a\nb", "a\r\nb")]
    [InlineData("a\r", "a\r\n")]
    [InlineData("a\r\nb", "a\rb")]
    [InlineData("x\U0001F600y", "x\U0001F601y")]
    [InlineData("x\U0001F600y", "x\U0001F600\U0001F600y")]
    [InlineData("", "hello")]
    [InlineData("hello", "")]
    [InlineData("aaa", "aa")]
    [InlineData("\t\tx", "\tx")]
    public void TheSingleChangeTurnsTheOldTextIntoTheNew(string before, string after)
    {
        var change = LspPositions.Diff(before, after);

        Assert.NotNull(change);
        Assert.Equal(after, Apply(before, change));
    }

    [Fact]
    public void TextThatDidNotChangeHasNoChange()
    {
        Assert.Null(LspPositions.Diff("same", "same"));
    }

    [Fact]
    public void AChangeNeverStartsOrEndsInsideACrLfOrASurrogatePair()
    {
        // "a\r\nb" to "a\nb" shares "a" and "\nb" with the old text; the shared "\n" would split the pair.
        var change = LspPositions.Diff("a\r\nb", "a\nb")!;

        Assert.Equal(new LspPosition(0, 1), change.Range.Start);
        Assert.Equal(new LspPosition(1, 0), change.Range.End);
        Assert.Equal("\n", change.Text);

        var emoji = LspPositions.Diff("x\U0001F600y", "x\U0001F601y")!;

        Assert.Equal(new LspPosition(0, 1), emoji.Range.Start);
        Assert.Equal(new LspPosition(0, 3), emoji.Range.End);
    }

    private static string Apply(string text, LspTextChange change)
    {
        var start = LspPositions.ToOffset(text, change.Range.Start);
        var end = LspPositions.ToOffset(text, change.Range.End);

        return text[..start] + change.Text + text[end..];
    }

    // ------------------------------------------------------------------
    // Framing. A pipe returns whatever it holds: a frame arrives in pieces,
    // or two arrive at once.
    // ------------------------------------------------------------------
    private static byte[] Frame(string json) =>
        [.. Encoding.ASCII.GetBytes($"Content-Length: {Encoding.UTF8.GetByteCount(json)}\r\n\r\n"), .. Encoding.UTF8.GetBytes(json)];

    private static async Task<List<string>> ReadAllAsync(Stream stream)
    {
        var reader = new LspFrameReader(stream);
        var bodies = new List<string>();

        while (await reader.ReadAsync(CancellationToken.None) is { } body) bodies.Add(body);

        return bodies;
    }

    [Fact]
    public async Task AFrameCutAtEveryBytePositionIsStillOneMessage()
    {
        var frame = Frame("""{"jsonrpc":"2.0","method":"x","params":{"t":"h\u00e9llo \ud83d\ude00"}}""");

        for (var cut = 1; cut < frame.Length; cut++)
        {
            var pipe = new ChunkedPipe();

            pipe.Writer.Write(frame, 0, cut);
            pipe.Writer.Write(frame, cut, frame.Length - cut);
            pipe.Complete();

            Assert.Single(await ReadAllAsync(pipe.Reader));
        }
    }

    [Fact]
    public async Task AFrameDeliveredOneByteAtATimeIsRead()
    {
        var frame = Frame("""{"id":1,"result":null}""");
        var pipe = new ChunkedPipe();

        foreach (var single in frame) pipe.Writer.Write([single], 0, 1);

        pipe.Complete();

        Assert.Equal(["""{"id":1,"result":null}"""], await ReadAllAsync(pipe.Reader));
    }

    [Fact]
    public async Task TwoFramesInOneReadAreTwoMessages()
    {
        var pipe = new ChunkedPipe();
        byte[] both = [.. Frame("""{"a":1}"""), .. Frame("""{"b":2}""")];

        pipe.Writer.Write(both, 0, both.Length);
        pipe.Complete();

        Assert.Equal(["""{"a":1}""", """{"b":2}"""], await ReadAllAsync(pipe.Reader));
    }

    [Fact]
    public async Task TheLengthIsCountedInBytesNotCharacters()
    {
        // "\u00e9" is two bytes and the emoji four: a reader counting characters would swallow the next frame's header.
        var pipe = new ChunkedPipe();
        byte[] both = [.. Frame("{\"t\":\"\u00e9\U0001F600\"}"), .. Frame("""{"next":true}""")];

        pipe.Writer.Write(both, 0, both.Length);
        pipe.Complete();

        var bodies = await ReadAllAsync(pipe.Reader);

        Assert.Equal(2, bodies.Count);
        Assert.Equal("""{"next":true}""", bodies[1]);
    }

    [Fact]
    public async Task AnotherHeaderBesidesTheLengthIsTolerated()
    {
        var pipe = new ChunkedPipe();
        var body = """{"ok":true}""";
        var bytes = Encoding.ASCII.GetBytes(
            $"content-type: application/vscode-jsonrpc; charset=utf-8\r\nCONTENT-LENGTH: {body.Length}\r\n\r\n{body}");

        pipe.Writer.Write(bytes, 0, bytes.Length);
        pipe.Complete();

        Assert.Equal([body], await ReadAllAsync(pipe.Reader));
    }

    [Fact]
    public async Task AHeaderWithoutALengthIsAnError()
    {
        var pipe = new ChunkedPipe();
        var bytes = Encoding.ASCII.GetBytes("Content-Type: x\r\n\r\n{}");

        pipe.Writer.Write(bytes, 0, bytes.Length);
        pipe.Complete();

        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAllAsync(pipe.Reader));
    }

    [Fact]
    public async Task AStreamThatEndsInsideAMessageIsAnErrorNotAShortMessage()
    {
        var pipe = new ChunkedPipe();
        var frame = Frame("""{"long":"enough"}""");

        pipe.Writer.Write(frame, 0, frame.Length - 3);
        pipe.Complete();

        await Assert.ThrowsAsync<EndOfStreamException>(() => ReadAllAsync(pipe.Reader));
    }

    [Fact]
    public async Task AnEmptyStreamIsAnEndNotAnError()
    {
        var pipe = new ChunkedPipe();

        pipe.Complete();

        Assert.Empty(await ReadAllAsync(pipe.Reader));
    }
}
