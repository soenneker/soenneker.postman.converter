using System;
using System.Text.Json.Nodes;

namespace Soenneker.Postman.Converter.Internal;

internal sealed partial class CollectionConverter
{
    private struct HeaderEnumerator(JsonNode? node)
    {
        private readonly JsonArray? _array = node as JsonArray;
        private readonly string? _raw = Text(node);
        private int _position;

        public readonly HeaderEnumerator GetEnumerator() => this;

        public (string? Key, string? RawValue, JsonObject? Header) Current { get; private set; }

        public bool MoveNext()
        {
            if (_array != null)
            {
                while (_position < _array.Count)
                {
                    if (_array[_position++] is not JsonObject header || Disabled(header)) continue;
                    Current = (Text(header["key"]), null, header);
                    return true;
                }
            }
            else if (_raw != null)
            {
                while (_position < _raw.Length)
                {
                    int start = _position;
                    int end = _raw.IndexOf('\n', start);
                    if (end < 0) end = _raw.Length;
                    _position = end + 1;
                    ReadOnlySpan<char> line = _raw.AsSpan(start, end - start);
                    int colon = line.IndexOf(':');
                    if (colon < 0) continue;
                    Current = (line[..colon].Trim().ToString(), line[(colon + 1)..].Trim().ToString(), null);
                    return true;
                }
            }
            return false;
        }
    }
}
