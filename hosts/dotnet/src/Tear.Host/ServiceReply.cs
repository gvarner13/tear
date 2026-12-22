using System.Text;
using System.Text.Json;

namespace Tear.Host;

/// <summary>What a stand-in service sends back: a whole response, or one part of a streamed one.</summary>
public sealed class ServiceReply
{
    private static readonly Dictionary<int, string> Reasons = new()
    {
        [200] = "OK",
        [201] = "Created",
        [202] = "Accepted",
        [204] = "No Content",
        [400] = "Bad Request",
        [401] = "Unauthorized",
        [402] = "Payment Required",
        [403] = "Forbidden",
        [404] = "Not Found",
        [409] = "Conflict",
        [422] = "Unprocessable Content",
        [429] = "Too Many Requests",
        [500] = "Internal Server Error",
        [502] = "Bad Gateway",
        [503] = "Service Unavailable",
        [504] = "Gateway Timeout",
    };

    private ServiceReply(string kind, string? text) =>
        Part = TearJson.From(text is null ? new Dictionary<string, string> { ["kind"] = kind } : new() { ["kind"] = kind, ["text"] = text });

    /// <summary>The part as tear carries it.</summary>
    internal JsonElement Part { get; }

    /// <summary>A whole response with a JSON body.</summary>
    public static ServiceReply Json(int status, object? body, params (string Name, string Value)[] headers) =>
        Whole(status, TearJson.From(body).GetRawText(), [("content-type", "application/json"), .. headers]);

    /// <summary>A whole response with a text body; no body when <paramref name="body"/> is empty.</summary>
    public static ServiceReply Text(int status, string body = "", params (string Name, string Value)[] headers) =>
        Whole(status, body, headers);

    /// <summary>Starts a streamed response. Send its body with <see cref="Chunk"/> and finish with <see cref="End"/>.</summary>
    public static ServiceReply StreamHead(int status, params (string Name, string Value)[] headers) =>
        new("send", Head(status, [.. headers, ("Transfer-Encoding", "chunked"), ("Connection", "close")]));

    /// <summary>One piece of a streamed response's body.</summary>
    public static ServiceReply Chunk(string text) =>
        text.Length == 0
            ? throw new ArgumentException("an empty chunk would end the stream; use End", nameof(text))
            : new("send", $"{Encoding.UTF8.GetByteCount(text):x}\r\n{text}\r\n");

    /// <summary>One Server-Sent Events message with a JSON payload.</summary>
    public static ServiceReply SseJson(object? data) => Chunk($"data: {TearJson.From(data).GetRawText()}\n\n");

    /// <summary>Ends a streamed response cleanly.</summary>
    public static ServiceReply End() => new("end", null);

    /// <summary>Cuts the connection, as a crashed service or a broken network does.</summary>
    public static ServiceReply Cut() => new("cut", null);

    private static ServiceReply Whole(int status, string body, (string Name, string Value)[] headers) =>
        new("respond", Head(status, [.. headers, ("Content-Length", $"{Encoding.UTF8.GetByteCount(body)}"), ("Connection", "close")]) + body);

    private static string Head(int status, IEnumerable<(string Name, string Value)> headers)
    {
        if (status is < 100 or > 599)
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "a status is from 100 to 599");
        }

        var head = new StringBuilder($"HTTP/1.1 {status} {Reasons.GetValueOrDefault(status, "Status")}\r\n");
        foreach (var (name, value) in headers)
        {
            if (name.AsSpan().IndexOfAny('\r', '\n') >= 0 || value.AsSpan().IndexOfAny('\r', '\n') >= 0)
            {
                throw new ArgumentException("a header can't contain a line break", nameof(headers));
            }

            head.Append(name).Append(": ").Append(value).Append("\r\n");
        }

        return head.Append("\r\n").ToString();
    }
}
