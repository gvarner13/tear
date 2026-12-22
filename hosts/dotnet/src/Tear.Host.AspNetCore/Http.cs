using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tear.Host.AspNetCore;

/// <summary>Actions for a <see cref="WebAppHost"/>: the requests a test sends to the app.</summary>
public static class Http
{
    /// <summary>A GET request.</summary>
    public static object Get(string path, IReadOnlyDictionary<string, string>? headers = null) => Send("GET", path, null, headers);

    /// <summary>A POST request with a JSON body.</summary>
    public static object Post(string path, object? body = null, IReadOnlyDictionary<string, string>? headers = null) => Send("POST", path, body, headers);

    /// <summary>A PUT request with a JSON body.</summary>
    public static object Put(string path, object? body = null, IReadOnlyDictionary<string, string>? headers = null) => Send("PUT", path, body, headers);

    /// <summary>A PATCH request with a JSON body.</summary>
    public static object Patch(string path, object? body = null, IReadOnlyDictionary<string, string>? headers = null) => Send("PATCH", path, body, headers);

    /// <summary>A DELETE request.</summary>
    public static object Delete(string path, IReadOnlyDictionary<string, string>? headers = null) => Send("DELETE", path, null, headers);

    /// <summary>Any request. A null body sends none.</summary>
    public static object Send(string method, string path, object? body = null, IReadOnlyDictionary<string, string>? headers = null)
    {
        var action = new Dictionary<string, object?> { ["method"] = method, ["path"] = path };
        if (headers is { Count: > 0 })
        {
            action["headers"] = headers;
        }

        if (body is not null)
        {
            action["body"] = body;
        }

        return action;
    }

    /// <summary>Drops the client's connection of a request that's still pending, as a caller that gave up does.</summary>
    public static object Abort(string request) => new { abort = request };
}

/// <summary>A request a test sent, and what came back so far.</summary>
/// <param name="Request">The request's id in the trial: <c>r1</c> for the first.</param>
/// <param name="Method">The HTTP method.</param>
/// <param name="Path">The path and query.</param>
public sealed record HttpExchange(string Request, string Method, string Path)
{
    /// <summary>True while the app hasn't answered: it's waiting for a stand-in service, time or another request.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Pending { get; init; }

    /// <summary>The response's status; null when there's no response.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Status { get; init; }

    /// <summary>The response's body: JSON when it was JSON, else text; null when it was empty.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Body { get; init; }

    /// <summary>The response headers named in <see cref="WebAppOptions.ReplyHeaders"/>, by lowercase name.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    /// <summary>The exception the app didn't handle, when that's why the status is 500.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }

    /// <summary>True when the test dropped the connection first.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Aborted { get; init; }

    /// <summary>The body as <typeparamref name="T"/>.</summary>
    public T? BodyAs<T>() => Body is { } body ? body.As<T>() : default;
}

/// <summary>What a <see cref="WebAppHost"/> shows at rest.</summary>
public sealed record WebSnapshot
{
    /// <summary>Every request of the trial, oldest first.</summary>
    public IReadOnlyList<HttpExchange> Requests { get; init; } = [];

    /// <summary>What <see cref="WebAppOptions.Snapshot"/> returned.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? State { get; init; }

    /// <summary>The requests the app hasn't answered yet.</summary>
    [JsonIgnore]
    public IEnumerable<HttpExchange> Pending => Requests.Where(request => request.Pending);

    /// <summary>The requests the app has answered.</summary>
    [JsonIgnore]
    public IEnumerable<HttpExchange> Answered => Requests.Where(request => request.Status is not null);

    /// <summary>The app's own state as <typeparamref name="T"/>.</summary>
    public T? StateAs<T>() => State is { } state ? state.As<T>() : default;
}

/// <summary>Typed reads of a <see cref="WebAppHost"/> for a test's hooks.</summary>
public static class WebWorldExtensions
{
    /// <summary>The web host's snapshot from the last time the apps were at rest.</summary>
    public static WebSnapshot Web<TState>(this World<TState> w, string host) =>
        w.Snapshot(host) is { ValueKind: JsonValueKind.Object } snapshot ? snapshot.As<WebSnapshot>()! : new WebSnapshot();

    /// <summary>A send's reply, or a request in a snapshot, as an <see cref="HttpExchange"/>.</summary>
    public static HttpExchange AsHttp(this JsonElement reply) => reply.As<HttpExchange>()!;
}
