using System.Text;
using Porchlight.Multiplexer;

namespace Porchlight.Core;

// One decoder per TermControl view. Only a confirmed exit flushes an incomplete scalar.
public sealed class TermControlOutput(CursorBlinkStream stream) : ITerminalOutput
{
    readonly Decoder decoder = Encoding.UTF8.GetDecoder();

    public void Write(ReadOnlySpan<byte> bytes) => Decode(bytes, flush: false);
    public void EndOfStream() => Decode([], flush: true);

    void Decode(ReadOnlySpan<byte> bytes, bool flush)
    {
        var chars = new char[decoder.GetCharCount(bytes, flush)];
        decoder.GetChars(bytes, chars, flush);
        if (chars.Length != 0) stream.Render(chars);
    }
}
