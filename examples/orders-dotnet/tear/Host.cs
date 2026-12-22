using OrdersApi.Tear;
using Tear.Host;

internal static class Host
{
    private static Task Main() => TearHost.ServeAsync(new OrdersTest());
}
