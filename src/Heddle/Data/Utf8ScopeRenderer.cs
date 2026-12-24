using System;
using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;

namespace Heddle.Data
{
    /// <summary>
    /// <see cref="IUtf8ScopeRenderer"/> over a host-supplied <see cref="IBufferWriter{T}"/> of <see cref="byte"/>,
    /// producing UTF-8. Write-through into writer-provided spans; the writer is never completed,
    /// flushed, or disposed — the host owns its lifecycle (e.g. a <c>PipeWriter</c> the host later
    /// <c>FlushAsync</c>es). Each instance belongs to one render.
    /// </summary>
    public sealed class Utf8ScopeRenderer : IUtf8ScopeRenderer, IEncoderCarrier
    {
        // 16 KB buffer keeps single-call tier for typical inputs; 5461+ UTF-16 units use chunked conversion.
        private const int MaxUtf8SizeHint = 16 * 1024;

        private readonly IBufferWriter<byte> _writer;
        private TextEncoder _outputEncoder;   // HTML encoder from render entry point (legacy: null).

        // Standalone Render calls are complete inputs. The template owns a continuous
        // sequence and calls Complete once, even when its final write is a lone surrogate.
        private readonly bool _continuous;
        private char _pendingHigh;

        public Utf8ScopeRenderer(IBufferWriter<byte> writer) : this(writer, false)
        {
        }

        internal Utf8ScopeRenderer(IBufferWriter<byte> writer, bool continuous)
        {
            _continuous = continuous;
            _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        }

        // Surfaces configured encoder to encode proxy; encode happens before transcoding to UTF-8.
        internal void SetOutputEncoder(TextEncoder encoder) => _outputEncoder = encoder;
        TextEncoder IEncoderCarrier.Encoder => _outputEncoder;

        public void Render(string data)
        {
            if (!string.IsNullOrEmpty(data))
                Render(data.AsSpan());
        }

        public void Render(ReadOnlySpan<char> data)
        {
            if (data.IsEmpty)
                return;
            if (_continuous)
            {
                if (_pendingHigh != 0)
                {
                    if (char.IsLowSurrogate(data[0]))
                    {
                        ReadOnlySpan<char> pair = stackalloc char[] { _pendingHigh, data[0] };
                        _pendingHigh = default;
                        RenderSingle(pair);
                        data = data.Slice(1);
                        if (data.IsEmpty)
                            return;
                    }
                    else
                        Complete();
                }
                if (char.IsHighSurrogate(data[data.Length - 1]))
                {
                    _pendingHigh = data[data.Length - 1];
                    data = data.Slice(0, data.Length - 1);
                    if (data.IsEmpty)
                        return;
                }
            }
            // UTF-8 worst case: 3 bytes per UTF-16 unit; single call handles surrogates atomically.
            if (data.Length <= MaxUtf8SizeHint / 3)
                RenderSingle(data);
            else
                RenderChunked(data);
        }

        public void RenderUtf8(ReadOnlySpan<byte> utf8)
        {
            if (utf8.IsEmpty)
                return;
            Complete();
            // Direct copy: compiler guarantees valid UTF-8, no validation needed.
            BuffersExtensions.Write(_writer, utf8);
        }

        internal void Complete()
        {
            if (_pendingHigh == 0)
                return;
            _pendingHigh = default;
            RenderSingle("\uFFFD".AsSpan());
        }

        private void RenderSingle(ReadOnlySpan<char> chars)
        {
            var span = _writer.GetSpan(chars.Length * 3);
#if NET8_0_OR_GREATER
            int bytesWritten = Encoding.UTF8.GetBytes(chars, span);
            _writer.Advance(bytesWritten);
#else
            unsafe
            {
                fixed (char* c = chars)
                fixed (byte* b = span)
                {
                    int bytesWritten = Encoding.UTF8.GetBytes(c, chars.Length, b, span.Length);
                    _writer.Advance(bytesWritten);
                }
            }
#endif
        }

        private void RenderChunked(ReadOnlySpan<char> chars)
        {
            // Keep each span within the writer hint. A trailing high surrogate belongs
            // to the next chunk so a valid scalar always reaches RenderSingle intact.
            const int chunk = MaxUtf8SizeHint / 3;
            while (chars.Length > chunk)
            {
                int count = char.IsHighSurrogate(chars[chunk - 1]) ? chunk - 1 : chunk;
                RenderSingle(chars.Slice(0, count));
                chars = chars.Slice(count);
            }
            RenderSingle(chars);
        }
    }
}
