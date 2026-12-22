using System.Globalization;
using System.Net;

namespace OrdersApi;

public sealed record NewOrder(int Quantity);

public enum Placed
{
    Paid,
    SoldOut,
    Declined,
    NoAnswer,
}

/// <summary>Takes the stock first, then the money, and puts the stock back when there's no money.</summary>
public sealed class OrderService(StockStore stock, PaymentsClient payments, IConfiguration configuration)
{
    public async Task<Placed> PlaceAsync(int quantity)
    {
        if (!await stock.TryTakeAsync(quantity))
        {
            return Placed.SoldOut;
        }

        Placed result;
        try
        {
            result = await payments.ChargeAsync(quantity) ? Placed.Paid : Placed.Declined;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            if (configuration["PlantedBug"] == "stock-lost-on-failure")
            {
                return Placed.NoAnswer;
            }

            result = Placed.NoAnswer;
        }

        if (result != Placed.Paid)
        {
            await stock.PutBackAsync(quantity);
        }

        return result;
    }
}

/// <summary>The stock level, in a file. The gate makes a read and the write after it one step.</summary>
public sealed class StockStore
{
    private readonly string _path;
    private readonly bool _ungated;
    private readonly SemaphoreSlim _gate = new(1);

    public StockStore(IConfiguration configuration)
    {
        _path = configuration["Stock:Path"]!;
        _ungated = configuration["PlantedBug"] == "oversell";
        if (!File.Exists(_path))
        {
            File.WriteAllText(_path, configuration["Stock:Initial"]);
        }
    }

    public async Task<int> ReadAsync() =>
        int.Parse(await File.ReadAllTextAsync(_path), CultureInfo.InvariantCulture);

    public Task<bool> TryTakeAsync(int quantity) => ChangeAsync(-quantity);

    public Task PutBackAsync(int quantity) => ChangeAsync(quantity);

    private async Task<bool> ChangeAsync(int by)
    {
        if (_ungated)
        {
            return await ReadThenWriteAsync(by);
        }

        await _gate.WaitAsync();
        try
        {
            return await ReadThenWriteAsync(by);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> ReadThenWriteAsync(int by)
    {
        var level = await ReadAsync() + by;
        if (level < 0)
        {
            return false;
        }

        await File.WriteAllTextAsync(_path, level.ToString(CultureInfo.InvariantCulture));
        return true;
    }
}

public sealed class PaymentsClient(HttpClient http, TimeProvider time, IConfiguration configuration)
{
    private readonly TimeSpan _timeout = TimeSpan.FromSeconds(configuration.GetValue<int>("Payments:TimeoutSeconds"));

    /// <summary>Whether the charge went through; throws when payments fails or takes too long.</summary>
    public async Task<bool> ChargeAsync(int quantity)
    {
        using var timeout = new CancellationTokenSource(_timeout, time);
        using var response = await http.PostAsJsonAsync("/charges", new { amount = quantity * 10 }, timeout.Token);
        if (response.StatusCode == HttpStatusCode.PaymentRequired)
        {
            return false;
        }

        response.EnsureSuccessStatusCode();
        return true;
    }
}
