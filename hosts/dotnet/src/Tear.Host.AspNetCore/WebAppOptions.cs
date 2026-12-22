using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Tear.Host.AspNetCore;

/// <summary>How a <see cref="WebAppHost"/> starts the app for each trial.</summary>
public sealed class WebAppOptions
{
    /// <summary>
    /// Where the app reads each stand-in service's address: the service's name to the
    /// configuration key, such as <c>["payments"] = "Payments:BaseUrl"</c>.
    /// </summary>
    public IDictionary<string, string> ServiceUrls { get; } = new Dictionary<string, string>();

    /// <summary>Configuration the app sees in place of its own, by key.</summary>
    public IDictionary<string, string?> Settings { get; } = new Dictionary<string, string?>();

    /// <summary>Changes the app's services after its own registrations, for example to use a trial's own database file.</summary>
    public Action<HostContext, IServiceCollection>? ConfigureServices { get; set; }

    /// <summary>Changes anything else about how the app is hosted.</summary>
    public Action<HostContext, IWebHostBuilder>? Configure { get; set; }

    /// <summary>Runs once the app has started, before the first check: create a schema or seed data here.</summary>
    public Func<HostContext, IServiceProvider, Task>? Started { get; set; }

    /// <summary>
    /// The app's own state for checks, read from a fresh service scope at every rest. It must only
    /// read.
    /// </summary>
    public Func<IServiceProvider, Task<object?>>? Snapshot { get; set; }

    /// <summary>The hosting environment. Development, as <c>WebApplicationFactory</c> has it.</summary>
    public string Environment { get; set; } = "Development";

    /// <summary>The app's content root; the folder the host program runs from when null.</summary>
    public string? ContentRoot { get; set; }

    /// <summary>Keeps the app's own logging. Off by default, since a run is thousands of requests.</summary>
    public bool KeepLogging { get; set; }

    /// <summary>Response headers to show in replies and snapshots, such as <c>location</c>.</summary>
    public IList<string> ReplyHeaders { get; } = [];
}
