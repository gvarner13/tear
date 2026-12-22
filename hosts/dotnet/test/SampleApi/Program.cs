using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;

namespace SampleApi;

/// <summary>What the app keeps in memory, and what its tests look at.</summary>
public sealed class Counter
{
    public int Value { get; set; }

    public int Ticks { get; set; }

    public int Cancelled { get; set; }

    public bool Seeded { get; set; }
}

/// <summary>Counts minutes on the injected clock.</summary>
public sealed class Ticker(TimeProvider time, Counter counter) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            counter.Ticks++;
        }
    }
}

[ApiController]
[Route("things")]
public sealed class ThingsController(TimeProvider time) : ControllerBase
{
    public sealed record Thing(int Id, DateTimeOffset At);

    [HttpGet("{id:int}")]
    public async Task<ActionResult<Thing>> Get(int id)
    {
        await Task.Yield();
        return id == 0 ? NotFound() : new Thing(id, time.GetUtcNow());
    }
}

internal static class Program
{
    private static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddControllers();
        builder.Services.AddSingleton<Counter>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddHostedService<Ticker>();

        var app = builder.Build();
        app.MapControllers();
        app.MapPost("/increments", async (Counter counter) =>
        {
            var read = counter.Value;
            await Task.Yield();
            counter.Value = read + 1;
            return Results.Created($"/increments/{counter.Value}", new { value = counter.Value });
        });
        app.MapGet("/wait", async (Counter counter, TimeProvider time, CancellationToken gone) =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(5), time, gone);
                return Results.Ok(new { waited = true });
            }
            catch (OperationCanceledException)
            {
                counter.Cancelled++;
                throw;
            }
        });
        app.MapGet("/crash", IResult () => throw new InvalidOperationException("the endpoint broke"));
        app.MapGet("/crash-late", async (HttpContext context) =>
        {
            await context.Response.WriteAsync("half");
            await context.Response.Body.FlushAsync();
            throw new InvalidOperationException("the endpoint broke halfway");
        });
        app.MapGet("/setting", (string key, IConfiguration configuration) => Results.Text(configuration[key] ?? "none"));
        app.MapGet("/bytes", () => Results.Bytes([0xff, 0x00], MediaTypeNames.Application.Octet));
        app.MapGet("/not-json", () => Results.Text("{oops", MediaTypeNames.Application.Json));
        app.MapDelete("/increments", (Counter counter) =>
        {
            counter.Value = 0;
            return Results.NoContent();
        });
        app.MapMethods("/echo", ["PUT", "PATCH", "POST"], async (HttpRequest request) =>
        {
            using var reader = new StreamReader(request.Body);
            return Results.Json(new
            {
                method = request.Method,
                type = request.ContentType,
                body = await reader.ReadToEndAsync(),
                user = request.Headers["x-user"].ToString(),
            });
        });
        app.Run();
    }
}
