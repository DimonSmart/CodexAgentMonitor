using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodexAgentMonitor.Core;

namespace CodexAgentMonitor.Collector;

internal static class LargeJsonlRecord
{
    private enum Fields { Root, Payload, Item }

    internal static TelemetryEvent Parse(FileStream source, long offset, long length, string occurrence,
        CancellationToken token)
    {
        using var range = new RecordRange(source, offset, length, token);
        using var reader = new StreamReader(range, new UTF8Encoding(false, true),
            detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024, leaveOpen: true);
        var scanner = new Scanner(reader);
        try
        {
            var projection = scanner.Project(Fields.Root, 0);
            if (scanner.Next() != -1)
                throw new JsonException();
            return CodexJsonlParser.Parse(JsonSerializer.SerializeToUtf8Bytes(projection),
                $"{occurrence}:{range.Digest()}");
        }
        catch (DecoderFallbackException)
        {
            throw new JsonException();
        }
    }

    // Keep the fields used for indexing. Original data always comes from the source range.
    private static bool IsMetadata(Fields fields, string? name) => fields switch
    {
        Fields.Root => name is "timestamp" or "type" or "payload",
        Fields.Payload => name is "type" or "turn_id" or "thread_id" or "id" or "session_id" or "parent_thread_id"
            or "source" or "agent_nickname" or "agent_path" or "task_name" or "cwd" or "originator" or "cli_version" or "model"
            or "effort" or "started_at" or "completed_at" or "error" or "item" or "info" or "usage" or "response_id"
            or "call_id" or "name" or "namespace" or "arguments" or "output" or "author" or "recipient"
            or "other_recipients" or "content" or "started_at_ms" or "completed_at_ms",
        Fields.Item => name is "type" or "status" or "tool" or "kind" or "agent_thread_id" or "id" or "call_id"
            or "exit_code" or "server" or "changes" or "parsed_cmd" or "cwd" or "receiver_thread_ids"
            or "receiver_agents" or "agents_states" or "sender_thread_id" or "prompt",
        _ => false
    };

    private sealed class Scanner(StreamReader reader)
    {
        private const int MaxDepth = 64;
        private readonly Capture field = new();
        private readonly Capture key = new();

        internal JsonObject Project(Fields fields, int depth)
        {
            var projection = new JsonObject();
            if (Next() != '{')
            {
                Value(null, depth);
                return projection;
            }

            Open(depth);
            if (Take('}'))
                return projection;

            do
            {
                key.Clear();
                String(key);
                var name = key.Text is { } property ? JsonSerializer.Deserialize<string>(property) : null;
                Expect(':');
                if (!IsMetadata(fields, name))
                {
                    Value(null, depth + 1);
                    continue;
                }

                projection[name!] = (fields, name) switch
                {
                    (Fields.Root, "payload") => Project(Fields.Payload, depth + 1),
                    (Fields.Payload, "item") => Project(Fields.Item, depth + 1),
                    _ => ReadField(depth + 1, preservePresence: name == "error")
                };
            } while (Take(','));

            Expect('}');
            return projection;
        }

        private JsonNode? ReadField(int depth, bool preservePresence)
        {
            field.Clear();
            Value(field, depth);
            var text = field.Text;
            if (text is not null)
                return JsonNode.Parse(text);
            return preservePresence ? JsonValue.Create(true) : null;
        }

        private void Value(Capture? capture, int depth, bool nested = false)
        {
            switch (Next())
            {
                case '{':
                    Container(capture, depth, isObject: true);
                    break;
                case '[':
                    Container(capture, depth, isObject: false);
                    break;
                case '"':
                    String(capture, elideLargeValue: nested);
                    break;
                case 't':
                    Literal("true", capture);
                    break;
                case 'f':
                    Literal("false", capture);
                    break;
                case 'n':
                    Literal("null", capture);
                    break;
                default:
                    Number(capture);
                    break;
            }
        }

        private void Container(Capture? capture, int depth, bool isObject)
        {
            Open(depth, capture);
            var end = isObject ? '}' : ']';
            if (Take(end, capture))
                return;
            do
            {
                if (isObject)
                {
                    String(capture);
                    Expect(':', capture);
                }
                Value(capture, depth + 1, nested: true);
            } while (Take(',', capture));
            Expect(end, capture);
        }

        internal int Next()
        {
            while (reader.Peek() is ' ' or '\t' or '\r' or '\n')
                reader.Read();
            return reader.Peek();
        }

        private void Open(int depth, Capture? capture = null)
        {
            if (depth >= MaxDepth)
                throw new JsonException();
            Read(capture);
        }

        private void String(Capture? capture, bool elideLargeValue = false)
        {
            var start = elideLargeValue ? capture?.StringStart : null;
            Expect('"', capture);
            while (true)
            {
                var character = Read(capture);
                if (character == '"')
                    break;
                if (character < 0x20)
                    throw new JsonException();
                if (character != '\\')
                    continue;

                var escape = Read(capture);
                if (escape == 'u')
                {
                    for (var digit = 0; digit < 4; digit++)
                        if (!char.IsAsciiHexDigit((char)Read(capture)))
                            throw new JsonException();
                }
                else if (escape is not ('"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't'))
                {
                    throw new JsonException();
                }
            }
            if (start is { } position)
                capture!.ElideLargeString(position);
        }

        private void Number(Capture? capture)
        {
            if (reader.Peek() == '-')
                Read(capture);
            if (reader.Peek() == '0')
                Read(capture);
            else
                Digits(capture);
            if (reader.Peek() == '.')
            {
                Read(capture);
                Digits(capture);
            }
            if (reader.Peek() is 'e' or 'E')
            {
                Read(capture);
                if (reader.Peek() is '+' or '-')
                    Read(capture);
                Digits(capture);
            }
        }

        private void Digits(Capture? capture)
        {
            if (reader.Peek() is not (>= '0' and <= '9'))
                throw new JsonException();
            do
                Read(capture);
            while (reader.Peek() is >= '0' and <= '9');
        }

        private void Literal(string value, Capture? capture)
        {
            foreach (var character in value)
                if (Read(capture) != character)
                    throw new JsonException();
        }

        private void Expect(char expected, Capture? capture = null)
        {
            if (!Take(expected, capture))
                throw new JsonException();
        }

        private bool Take(char expected, Capture? capture = null)
        {
            if (Next() != expected)
                return false;
            Read(capture);
            return true;
        }

        private int Read(Capture? capture)
        {
            var character = reader.Read();
            if (character < 0)
                throw new JsonException();
            capture?.Append((char)character);
            return character;
        }
    }

    private sealed class Capture
    {
        private const int MaxCharacters = 16 * 1024;
        private readonly StringBuilder text = new();
        private bool overflowed;

        internal string? Text => overflowed ? null : text.ToString();
        internal int? StringStart => !overflowed && text.Length <= MaxCharacters - 2 ? text.Length : null;

        internal void ElideLargeString(int start)
        {
            if (!overflowed)
                return;
            // Indexing can use a value's string type without reading the full diff or body.
            text.Length = start;
            text.Append("\"\"");
            overflowed = false;
        }

        internal void Clear()
        {
            text.Clear();
            overflowed = false;
        }

        internal void Append(char character)
        {
            if (text.Length < MaxCharacters)
                text.Append(character);
            else
                overflowed = true;
        }
    }

    private sealed class RecordRange(FileStream source, long offset, long length, CancellationToken token) : Stream
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long consumed;

        internal string Digest() => Convert.ToHexString(hash.GetHashAndReset());

        public override int Read(byte[] buffer, int start, int count) => Read(buffer.AsSpan(start, count));

        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            if (consumed == length || buffer.IsEmpty)
                return 0;
            var count = RandomAccess.Read(source.SafeFileHandle, buffer[..(int)Math.Min(buffer.Length, length - consumed)],
                offset + consumed);
            if (count == 0)
                throw new EndOfStreamException();
            hash.AppendData(buffer[..count]);
            consumed += count;
            return count;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => consumed; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long position, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int start, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                hash.Dispose();
            base.Dispose(disposing);
        }
    }
}
