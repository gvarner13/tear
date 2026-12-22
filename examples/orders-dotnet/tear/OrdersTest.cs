using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Tear.Host;
using Tear.Host.AspNetCore;

namespace OrdersApi.Tear;

/// <summary>
/// Orders placed one after another and together, against a payments service that approves,
/// declines, dies or doesn't answer. Whatever happens, every unit is in stock, held or sold.
/// </summary>
public sealed class OrdersTest : StatelessTest
{
    private const int InitialStock = 3;

    private sealed record Stock(int Available);

    public override string Id => "orders";

    public override TestOptions Options { get; } = new()
    {
        Description = "the orders API never loses or oversells stock",
        MaxSteps = 12,
        Bug = "oversell",
        Services = ["payments"],
        Concurrency = 2,
        AllowPending = true,
    };

    public override IReadOnlyList<HostSpec> Hosts { get; } =
    [
        WebAppHost.For<OrderService>("api", options =>
        {
            options.ServiceUrls["payments"] = "Payments:BaseUrl";
            options.Settings["Stock:Initial"] = $"{InitialStock}";
            options.Configure = (trial, builder) =>
            {
                builder.UseSetting("Stock:Path", Path.Combine(trial.DataDirectory, "stock"));
                builder.UseSetting("PlantedBug", trial.Bug);
            };
            options.Snapshot = async services => new Stock(await services.GetRequiredService<StockStore>().ReadAsync());
        }),
    ];

    public override IEnumerable<Choice> Choices(World<NoState> w)
    {
        yield return Choice.Exact(Actions.Send("api", Http.Post("/orders", new NewOrder(1))), weight: 2);
        yield return Choice.Exact(Actions.Send("api", Http.Post("/orders", new NewOrder(2))));

        foreach (var call in w.Calls)
        {
            yield return Choice.Exact(Actions.Reply(call, ServiceReply.Json(200, new { charged = true })));
            yield return Choice.Exact(Actions.Reply(call, ServiceReply.Json(402, new { error = "declined" })));
            yield return Choice.Exact(Actions.Reply(call, ServiceReply.Cut()));
        }

        if (w.Calls.Count > 0)
        {
            yield return Choice.Exact(Actions.Advance(TimeSpan.FromSeconds(30)));
        }
    }

    public override void Check(World<NoState> w)
    {
        var api = w.Web("api");
        var sold = api.Answered.Where(order => order.Status == 201).Sum(order => order.BodyAs<NewOrder>()!.Quantity);
        var held = w.Calls.Sum(call => call.Body.GetProperty("amount").GetInt32() / 10);
        var available = api.StateAs<Stock>()!.Available;

        Expect.That(api.Answered.Count(order => order.Status >= 500 && order.Status != 504), "no request crashes").ToEqual(0);
        Expect.True(sold <= InitialStock, "never sells more than it has", $"sold {sold} of {InitialStock}");
        Expect.That(new { available, held, sold, total = available + held + sold }, "every unit is accounted for")
            .ToMatch(new { total = InitialStock });
    }
}
