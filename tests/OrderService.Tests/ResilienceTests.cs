using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace OrderService.Tests;

/// <summary>
/// Runs the real OrderService with its real pipeline settings; only PaymentService and CatalogService
/// are replaced. The delays are real too, so the whole class takes several seconds.
/// Every test starts its own OrderService, because the circuit breaker keeps state between calls.
/// </summary>
public class ResilienceTests
{
    private static readonly OrderRequest Order = new(ProductId: 1, Quantity: 1, CardNumber: "4111111111111111");

    [Fact]
    public async Task Retries_on_503_with_the_same_idempotency_key()
    {
        var payments = Payments(call => call <= 2 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
        await using var app = StartOrderService(payments);

        var order = await PlaceOrder(app.CreateClient());

        Assert.Equal("Confirmed", order.Status);
        Assert.False(order.IsFallback);
        Assert.Equal(3, payments.Calls);
        Assert.Equal(3, payments.IdempotencyKeys.Count);
        Assert.Single(payments.IdempotencyKeys.Distinct());
    }

    [Fact]
    public async Task Falls_back_to_PendingPayment_when_all_retries_fail()
    {
        var payments = Payments(_ => HttpStatusCode.ServiceUnavailable);
        await using var app = StartOrderService(payments);

        var order = await PlaceOrder(app.CreateClient());

        Assert.Equal("PendingPayment", order.Status);
        Assert.True(order.IsFallback);
        Assert.Equal(4, payments.Calls); // the first attempt + 3 retries
    }

    [Fact]
    public async Task Does_not_retry_or_fall_back_on_400()
    {
        var payments = Payments(_ => HttpStatusCode.BadRequest);
        await using var app = StartOrderService(payments);

        var response = await app.CreateClient().PostAsJsonAsync("/resilient/orders", Order);
        var order = await response.Content.ReadFromJsonAsync<OrderResponse>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Rejected", order!.Status);
        Assert.False(order.IsFallback);
        Assert.Equal(1, payments.Calls);
    }

    [Fact]
    public async Task Circuit_opens_after_10_failed_attempts_and_stops_calling_payments()
    {
        var payments = Payments(_ => HttpStatusCode.ServiceUnavailable);
        await using var app = StartOrderService(payments);
        var client = app.CreateClient();

        // 4 + 4 + 2 attempts: the circuit opens during the third order.
        for (var i = 0; i < 3; i++)
            await PlaceOrder(client);
        Assert.Equal(10, payments.Calls);

        var order = await PlaceOrder(client);

        Assert.True(order.IsFallback);
        Assert.Equal(10, payments.Calls); // the fourth order never reached PaymentService
    }

    [Fact]
    public async Task Bulkhead_rejects_extra_payments_and_keeps_the_catalog_available()
    {
        var payments = new StubHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct); // payments hang until the attempt timeout
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        await using var app = StartOrderService(payments);
        var client = app.CreateClient();

        await client.GetAsync("/resilient/catalog/1"); // warm up, so startup time does not count below

        // 50 run, 10 wait in the queue, the other 10 must be answered before any attempt timeout (2 s).
        var orders = Enumerable.Range(0, 70).Select(_ => PlaceOrder(client)).ToList();
        await Task.Delay(TimeSpan.FromSeconds(1));
        var rejected = orders.Where(order => order.IsCompleted).ToList();

        Assert.Equal(10, rejected.Count);
        Assert.All(rejected, order => Assert.True(order.Result.IsFallback));
        Assert.Equal(50, payments.Calls);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/resilient/catalog/1")).StatusCode);

        await Task.WhenAll(orders); // the rest end in a fallback too
    }

    private static WebApplicationFactory<Program> StartOrderService(StubHandler payments)
    {
        var catalog = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new Product(1, "Test product", 100m))
        }));

        return new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.AddHttpClient("resilient-payments").ConfigurePrimaryHttpMessageHandler(() => payments);
            services.AddHttpClient("resilient-catalog").ConfigurePrimaryHttpMessageHandler(() => catalog);
        }));
    }

    private static StubHandler Payments(Func<int, HttpStatusCode> statusForCall) =>
        new((call, _) => Task.FromResult(new HttpResponseMessage(statusForCall(call))));

    private static async Task<OrderResponse> PlaceOrder(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/resilient/orders", Order);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<OrderResponse>())!;
    }
}
