using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tear.Host.AspNetCore;

/// <summary>
/// Runs a real ASP.NET Core app as a tear host: its own <c>Program</c>, middleware, routing and
/// services, on an in-memory server. Each request is a flow whose <c>await</c>s tear orders, and
/// the app's <see cref="TimeProvider"/> is the trial's clock.
/// </summary>
/// <remarks>
/// Actions are requests (<see cref="Http"/>). A send's reply is an <see cref="HttpExchange"/>, and
/// the snapshot is a <see cref="WebSnapshot"/>.
/// </remarks>
public sealed class WebAppHost : ITearHost
{
    private static readonly TimeSpan ShutdownLimit = TimeSpan.FromSeconds(2);
    private static readonly object FlowKey = new();
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly HostContext _context;
    private readonly WebAppOptions _options;
    private readonly IAsyncDisposable _factory;
    private readonly TestServer _server;
    private readonly List<Exchange> _exchanges = [];

    private WebAppHost(HostContext context, WebAppOptions options, IAsyncDisposable factory, TestServer server, IServiceProvider services) =>
        (_context, _options, _factory, _server, Services) = (context, options, factory, server, services);

    /// <summary>The running app's services.</summary>
    public IServiceProvider Services { get; }

    /// <summary>
    /// Names an app as one of a test's hosts. <typeparamref name="TEntryPoint"/> is any public type
    /// in the app's assembly; its <c>Program</c> runs from there.
    /// </summary>
    public static HostSpec For<TEntryPoint>(string name, Action<WebAppOptions>? configure = null)
        where TEntryPoint : class
    {
        var options = new WebAppOptions();
        configure?.Invoke(options);
        return new HostSpec(name, context => OpenAsync<TEntryPoint>(context, options));
    }

    /// <inheritdoc/>
    public Task<object?> ActAsync(JsonElement action)
    {
        var exchange = Begin(action);
        _context.Tasks.RunToQuiet();
        return Task.FromResult<object?>(exchange.View());
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<object?>> RoundAsync(IReadOnlyList<JsonElement> actions)
    {
        var exchanges = actions.Select(Begin).ToArray();
        _context.Tasks.RunToQuiet();
        return Task.FromResult<IReadOnlyList<object?>>(exchanges.Select(exchange => (object?)exchange.View()).ToArray());
    }

    /// <inheritdoc/>
    public async Task<object?> ObserveAsync()
    {
        JsonElement? state = null;
        if (_options.Snapshot is { } read)
        {
            var scope = Services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                state = TearJson.From(await read(scope.ServiceProvider).ConfigureAwait(false));
            }
        }

        return new WebSnapshot { Requests = _exchanges.Select(exchange => exchange.View()).ToArray(), State = state };
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        foreach (var exchange in _exchanges)
        {
            exchange.Drop();
        }

        // The requests' own code may still be cleaning up, and it needs the app's services to do it.
        await Task.WhenAny(Task.WhenAll(_exchanges.Select(exchange => exchange.Ended)), Task.Delay(ShutdownLimit)).ConfigureAwait(false);
        await _factory.DisposeAsync().AsTask().WaitAsync(ShutdownLimit * 2).ConfigureAwait(false);
    }

    private static async Task<ITearHost> OpenAsync<TEntryPoint>(HostContext context, WebAppOptions options)
        where TEntryPoint : class
    {
        // Outside a test project the factory looks for a solution file and fails without one,
        // unless this variable names the content root.
        var assembly = typeof(TEntryPoint).Assembly.GetName().Name!.ToUpperInvariant().Replace('.', '_');
        Environment.SetEnvironmentVariable($"ASPNETCORE_TEST_CONTENTROOT_{assembly}", options.ContentRoot ?? AppContext.BaseDirectory);

        var factory = new Factory<TEntryPoint>(context, options);
        try
        {
            var server = factory.Server;
            if (options.Started is { } started)
            {
                var scope = factory.Services.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    await started(context, scope.ServiceProvider).ConfigureAwait(false);
                }
            }

            return new WebAppHost(context, options, factory, server, factory.Services);
        }
        catch
        {
            await factory.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private Exchange Begin(JsonElement action)
    {
        if (action.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("a web host's action is a request ({ method, path, headers?, body? or text? }) or { abort }");
        }

        if (action.TryGetProperty("abort", out var abort))
        {
            var dropped = _exchanges.FirstOrDefault(exchange => exchange.Id == abort.GetString())
                ?? throw new InvalidOperationException($"there's no request {abort} to abort");
            dropped.Drop();
            return dropped;
        }

        var exchange = new Exchange($"r{_exchanges.Count + 1}", Field(action, "method"), Field(action, "path"));
        var request = Message(exchange, action);
        _exchanges.Add(exchange);
        exchange.Ended = _context.Tasks.Start($"{exchange.Method} {exchange.Path.Split('?')[0]}", flow => SendAsync(exchange, request, flow));
        return exchange;
    }

    private async Task SendAsync(Exchange exchange, HttpRequestMessage message, TaskScheduler flow)
    {
        var pipeline = new Pipeline(flow);
        try
        {
            using var client = new HttpMessageInvoker(_server.CreateHandler(context => context.Items[FlowKey] = pipeline));
            using var response = await client.SendAsync(message, exchange.Dropped).ConfigureAwait(false);
            var body = await response.Content.ReadAsByteArrayAsync(exchange.Dropped).ConfigureAwait(false);
            exchange.Answer(new HttpExchange(exchange.Id, exchange.Method, exchange.Path)
            {
                Status = (int)response.StatusCode,
                Body = Body(body, response.Content.Headers.ContentType?.MediaType),
                Headers = Headers(response),
                Error = pipeline.Error is { } error ? $"{error.GetType().Name}: {error.Message}" : null,
            });
        }
        catch (Exception error)
        {
            exchange.Fail(pipeline.Error ?? error);
        }

        // An abandoned request's code runs on after its caller has gone.
        await pipeline.Finished.ConfigureAwait(false);
    }

    private static HttpRequestMessage Message(Exchange exchange, JsonElement action)
    {
        if (!exchange.Path.StartsWith('/'))
        {
            throw new InvalidOperationException($"a request's path starts with / (got \"{exchange.Path}\")");
        }

        var message = new HttpRequestMessage(new HttpMethod(exchange.Method), new Uri("http://localhost" + exchange.Path));
        if (action.TryGetProperty("body", out var body))
        {
            message.Content = new StringContent(TearJson.Write(body), Encoding.UTF8, "application/json");
        }
        else if (action.TryGetProperty("text", out var text))
        {
            message.Content = new StringContent(text.GetString() ?? "", Encoding.UTF8, "text/plain");
        }

        if (action.TryGetProperty("headers", out var headers))
        {
            foreach (var header in headers.EnumerateObject())
            {
                var value = header.Value.GetString();
                if (header.NameEquals("content-type") || header.Name.Equals("content-type", StringComparison.OrdinalIgnoreCase))
                {
                    message.Content ??= new ByteArrayContent([]);
                    message.Content.Headers.Remove("content-type");
                    message.Content.Headers.TryAddWithoutValidation("content-type", value);
                }
                else if (!message.Headers.TryAddWithoutValidation(header.Name, value))
                {
                    (message.Content ??= new ByteArrayContent([])).Headers.TryAddWithoutValidation(header.Name, value);
                }
            }
        }

        return message;
    }

    private static string Field(JsonElement action, string name) =>
        action.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : throw new InvalidOperationException($"a request needs a \"{name}\"");

    private static JsonElement? Body(byte[] bytes, string? mediaType)
    {
        if (bytes.Length == 0)
        {
            return null;
        }

        if (mediaType is not null && (mediaType.EndsWith("/json", StringComparison.OrdinalIgnoreCase) || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                return TearJson.Parse(bytes);
            }
            catch (JsonException)
            {
                // Shown as the text it is.
            }
        }

        try
        {
            return TearJson.From(StrictUtf8.GetString(bytes));
        }
        catch (DecoderFallbackException)
        {
            return TearJson.From(new { base64 = Convert.ToBase64String(bytes) });
        }
    }

    private Dictionary<string, string>? Headers(HttpResponseMessage response)
    {
        var headers = new Dictionary<string, string>();
        foreach (var name in _options.ReplyHeaders)
        {
            if (response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values))
            {
                headers[name.ToLowerInvariant()] = string.Join(", ", values);
            }
        }

        return headers.Count > 0 ? headers : null;
    }

    /// <summary>One request's trip through the app: the flow its code runs on, and how it ended.</summary>
    private sealed class Pipeline(TaskScheduler flow)
    {
        private Task _finished = Task.CompletedTask;

        public Exception? Error { get; set; }

        public Task Finished => _finished;

        public Task Run(RequestDelegate next, HttpContext context) =>
            _finished = Task.Factory.StartNew(
                async () =>
                {
                    try
                    {
                        await next(context);
                    }
                    catch (Exception error)
                    {
                        // What a real server answers when an exception reaches it.
                        Error = error;
                        if (!context.Response.HasStarted)
                        {
                            context.Response.Clear();
                            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        }
                        else
                        {
                            context.Abort();
                        }
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach,
                flow).Unwrap();
    }

    private sealed class Exchange(string id, string method, string path)
    {
        private readonly CancellationTokenSource _drop = new();
        private volatile HttpExchange? _answer;

        public string Id => id;

        public string Method => method;

        public string Path => path;

        /// <summary>Done when the app's code for the request is, even after its caller has gone.</summary>
        public Task Ended { get; set; } = Task.CompletedTask;

        public CancellationToken Dropped => _drop.Token;

        public void Answer(HttpExchange answer) => _answer = answer;

        public void Fail(Exception error) => _answer = new HttpExchange(id, method, path)
        {
            Aborted = _drop.IsCancellationRequested,
            Error = _drop.IsCancellationRequested ? null : $"{error.GetType().Name}: {error.Message}",
        };

        public void Drop()
        {
            if (_answer is null)
            {
                _drop.Cancel();
            }
        }

        public HttpExchange View() => _answer ?? new HttpExchange(id, method, path) { Pending = true };
    }

    private sealed class Factory<TEntryPoint>(HostContext context, WebAppOptions options) : WebApplicationFactory<TEntryPoint>
        where TEntryPoint : class
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(options.Environment);
            foreach (var (key, value) in options.Settings)
            {
                builder.UseSetting(key, value);
            }

            foreach (var (service, key) in options.ServiceUrls)
            {
                builder.UseSetting(key, context.Urls.TryGetValue(service, out var url)
                    ? url
                    : throw new InvalidOperationException($"ServiceUrls names \"{service}\", which isn't in the test's TestOptions.Services"));
            }

            if (!options.KeepLogging)
            {
                builder.ConfigureLogging(logging => logging.ClearProviders());
            }

            options.Configure?.Invoke(context, builder);
            builder.ConfigureTestServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(context.Clock));
                services.Configure<HostOptions>(host => host.ShutdownTimeout = ShutdownLimit);
                options.ConfigureServices?.Invoke(context, services);
                // First, so every other middleware already runs on the request's flow.
                services.Insert(0, ServiceDescriptor.Singleton<IStartupFilter, FlowFilter>());
                services.Insert(0, ServiceDescriptor.Singleton<IDeveloperPageExceptionFilter, ErrorFilter>());
            });
        }
    }

    private sealed class FlowFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(following => context => context.Items[FlowKey] is Pipeline pipeline
                ? pipeline.Run(following, context)
                : following(context));
            next(app);
        };
    }

    /// <summary>
    /// Development's exception page would put a stack trace in the response. This keeps the plain
    /// 500 a production server sends, and the exception for the reply.
    /// </summary>
    private sealed class ErrorFilter : IDeveloperPageExceptionFilter
    {
        public Task HandleExceptionAsync(ErrorContext errorContext, Func<ErrorContext, Task> next)
        {
            if (errorContext.HttpContext.Items[FlowKey] is not Pipeline pipeline)
            {
                return next(errorContext);
            }

            pipeline.Error = errorContext.Exception;
            return Task.CompletedTask;
        }
    }
}
