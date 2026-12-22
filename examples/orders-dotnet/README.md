# orders-dotnet: a real ASP.NET Core API under tear

An orders API that holds stock, charges a payments service, and puts the stock back when the
charge doesn't go through. tear runs the API as it is, with its own `Program`, middleware,
services and configuration, and stands in only for the payments service.

## The API

`api/` knows nothing about tear. `POST /orders {"quantity": n}` answers:

- **201** once payments accepts the charge;
- **402** when payments declines it, and the stock goes back;
- **409** when there isn't enough stock;
- **504** when payments dies or doesn't answer within 30 seconds, and the stock goes back.

`PlantedBug` in its configuration turns on one of two bugs:

- **`oversell`** reads the stock and writes it in two steps with an `await` between them, so two
  orders together can take the same unit;
- **`stock-lost-on-failure`** forgets the held stock when payments dies.

## The test

`tear/OrdersTest.cs` composes the API with `WebAppHost.For<OrderService>("api", …)`, which points
its payments address at tear's stand-in and its stock file at the trial's own directory.

- `Choices` offers orders for one and two units, three answers to each open charge (accepted,
  declined, cut), and 30 seconds passing.
- `Check` holds at every rest: no request crashes, the API never sells more than it has, and every
  unit is in stock, held by an open charge, or sold.

It needs no record of its own, so it's a `StatelessTest`.

## Running

Needs the .NET 10 SDK. From the repository root:

```sh
dotnet build examples/orders-dotnet/tear
HOST='dotnet examples/orders-dotnet/tear/bin/Debug/net10.0/OrdersApi.Tear.dll'
tear test --host "$HOST" --schedule pct
tear test --host "$HOST" --schedule pct --plant-bug
tear test --host "$HOST" --bug-name stock-lost-on-failure
```

`oversell` shrinks to one step of two concurrent orders. It only shows when tear chooses the order
of the API's `await`s, which is what `--schedule` asks for; without it each request runs as far as
it can before the next one starts. `stock-lost-on-failure` shrinks to an order and a dropped
charge, and needs no schedule.

`cargo test -p tear-cli --test dotnet_examples` runs all of this and replays both bugs.
