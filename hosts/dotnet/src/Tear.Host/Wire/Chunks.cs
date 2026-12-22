using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Tear.Host;

/// <summary>Splits a frame longer than one line may be into chunk lines.</summary>
internal static class Chunks
{
    private const int Overhead = 128;

    public static IEnumerable<byte[]> Split(string frame, ulong stream, int limit = Protocol.MaxFrameBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(frame);
        if (bytes.Length <= limit)
        {
            yield return bytes;
            yield break;
        }

        if (bytes.Length > Protocol.MaxReassembledBytes)
        {
            throw new ProtocolException($"frame too large: {bytes.Length} bytes exceeds limit {Protocol.MaxReassembledBytes}");
        }

        var size = (limit - Overhead) / 4 * 3;
        var total = (bytes.Length + size - 1) / size;
        for (var seq = 0; seq < total; seq++)
        {
            var start = seq * size;
            var data = Convert.ToBase64String(bytes, start, Math.Min(size, bytes.Length - start));
            yield return Encoding.ASCII.GetBytes(
                $"{{\"v\":{Protocol.Version},\"chunk\":{{\"id\":\"{stream}\",\"seq\":{seq},\"total\":{total},\"data\":\"{data}\"}}}}\n");
        }
    }
}

/// <summary>Puts chunked frames back together; other lines pass straight through.</summary>
internal sealed class Reassembler(int maxBytes = Protocol.MaxReassembledBytes)
{
    private static readonly SearchValues<char> Base64 =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/=");

    private readonly Dictionary<ulong, byte[]?[]> _streams = [];
    private long _held;

    /// <summary>Takes one line and returns the frame it completes, or null when more chunks are due.</summary>
    public byte[]? Push(byte[] line)
    {
        if (!line.AsSpan().StartsWith("{\"v\":"u8) || line.AsSpan().IndexOf("\"chunk\""u8) < 0 || Envelope(line) is not { } chunk)
        {
            return line;
        }

        var (id, seq, total, text) = chunk;
        if (id > Protocol.MaxId || total < 1 || total > Protocol.MaxChunksPerFrame || seq >= total)
        {
            throw new ProtocolException($"chunk: stream {id} has a bad 'id', 'seq' {seq} or 'total' {total}");
        }

        byte[] data;
        try
        {
            data = text.AsSpan().IndexOfAnyExcept(Base64) < 0 ? Convert.FromBase64String(text) : throw new FormatException();
        }
        catch (FormatException)
        {
            throw new ProtocolException("chunk: 'data' isn't base64");
        }

        if (total > 1 && data.Length == 0)
        {
            throw new ProtocolException("chunk: an empty chunk in a longer frame");
        }

        if (!_streams.TryGetValue(id, out var parts))
        {
            if (_streams.Count >= Protocol.MaxStreams)
            {
                throw new ProtocolException($"chunk: more than {Protocol.MaxStreams} frames in flight");
            }

            _streams[id] = parts = new byte[]?[total];
        }

        if (parts.Length != total || parts[seq] is not null)
        {
            throw new ProtocolException($"chunk: stream {id} changed its 'total' or repeated 'seq' {seq}");
        }

        _held += data.Length;
        if (_held > maxBytes)
        {
            throw new ProtocolException($"frame too large: {_held} bytes exceeds limit {maxBytes}");
        }

        parts[seq] = data;
        if (parts.Any(part => part is null))
        {
            return null;
        }

        _streams.Remove(id);
        var frame = parts.SelectMany(part => part!).ToArray();
        _held -= frame.Length;
        return frame;
    }

    /// <summary>Fails when the input ended inside a chunked frame.</summary>
    public void Finish()
    {
        if (_streams.Count > 0)
        {
            throw new ProtocolException($"the input ended inside {_streams.Count} chunked frame(s)");
        }
    }

    private static (ulong Id, uint Seq, uint Total, string Data)? Envelope(byte[] line)
    {
        JsonElement root;
        try
        {
            root = TearJson.Parse(line);
        }
        catch (JsonException error)
        {
            throw new ProtocolException("invalid frame: " + error.Message);
        }

        if (root.ValueKind != JsonValueKind.Object
            || root.EnumerateObject().Count() != 2
            || !root.TryGetProperty("chunk", out var chunk))
        {
            return null;
        }

        if (chunk.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("v", out var v) && v.GetRawText() == "4"
            && chunk.EnumerateObject().Count() == 4
            && chunk.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            && RequestCodec.ParseU64(id.GetString()!) is { } stream
            && chunk.TryGetProperty("seq", out var seq) && seq.ValueKind == JsonValueKind.Number && seq.TryGetUInt32(out var at)
            && chunk.TryGetProperty("total", out var total) && total.ValueKind == JsonValueKind.Number && total.TryGetUInt32(out var count)
            && chunk.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String)
        {
            return (stream, at, count, data.GetString()!);
        }

        throw new ProtocolException("chunk: not a protocol v4 chunk");
    }
}
