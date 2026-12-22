# Tear.Host for .NET

tear's host helper for .NET: write a test in C#, and `tear test` drives your real code through it.

- **`Tear.Host`** hosts any .NET code. It has no dependencies beyond .NET.
- **`Tear.Host.AspNetCore`** hosts an ASP.NET Core API with its own `Program`, in memory.

To test an API, start with [ASP.NET Core APIs](../../web/book/src/content/docs/mbt/aspnetcore.mdx) in the book. [`examples/orders-dotnet`](../../examples/orders-dotnet) is a complete one.

## Build and test

```sh
dotnet test hosts/dotnet/TearHost.sln
```

The libraries build for .NET 8 and .NET 10. The tests run on both, so they need the .NET 10 SDK and the .NET 8 runtimes (`dotnet` and `aspnetcore`). An older SDK builds the libraries for .NET 8 only.

## Layout

| Path | What it is |
|---|---|
| `src/Tear.Host/Serve.cs`, `Trial.cs` | Answers tear's requests, one trial at a time |
| `src/Tear.Host/Schedule/ControlledTasks.cs` | Runs the app's `async` work one continuation at a time, in the order tear picks, until nothing is left to run |
| `src/Tear.Host/VirtualTimeProvider.cs` | The trial's clock, as a `TimeProvider` |
| `src/Tear.Host/Wire/` | The [host protocol](../../web/book/src/content/docs/reference/host-protocol.mdx), version 4. `WireTests` pins it to the lines `crates/tear-protocol` does. |
| `src/Tear.Host.AspNetCore/WebAppHost.cs` | Starts the API, sends its requests and reads what it looks like at rest |
