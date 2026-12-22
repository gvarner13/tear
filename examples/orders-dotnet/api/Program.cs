using OrdersApi;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<StockStore>();
builder.Services.AddScoped<OrderService>();
builder.Services.AddHttpClient<PaymentsClient>(client =>
    client.BaseAddress = new Uri(builder.Configuration["Payments:BaseUrl"]!));

var app = builder.Build();

app.MapGet("/stock", async (StockStore stock) => new { available = await stock.ReadAsync() });

app.MapPost("/orders", async (NewOrder order, OrderService orders) =>
{
    if (order.Quantity < 1)
    {
        return Results.BadRequest(new { error = "quantity is 1 or more" });
    }

    return await orders.PlaceAsync(order.Quantity) switch
    {
        Placed.Paid => Results.Json(new { order.Quantity }, statusCode: 201),
        Placed.SoldOut => Results.Conflict(new { error = "sold out" }),
        Placed.Declined => Results.Json(new { error = "payment declined" }, statusCode: 402),
        _ => Results.Json(new { error = "payments didn't answer" }, statusCode: 504),
    };
});

app.Run();
