using System.Net;

namespace OrderService;

/// <summary>
/// The order flow. It is the same code for every variant: only the HttpClients differ, so any
/// difference seen in the demo comes from how those clients are configured in Program.cs.
/// </summary>
public static class OrderEndpoints
{
    public static void MapOrderEndpoints(this WebApplication app, string variant)
    {
        var group = app.MapGroup($"/{variant}").AddEndpointFilter(TurnFailuresInto502);

        group.MapPost("/orders", (OrderRequest order, IHttpClientFactory clients, CancellationToken ct) =>
            PlaceOrder(order, clients.CreateClient($"{variant}-catalog"), clients.CreateClient($"{variant}-payments"), ct));

        // Calls only the catalog. Slow payments should have no effect on it.
        group.MapGet("/catalog/{id:int}", async (int id, IHttpClientFactory clients, CancellationToken ct) =>
            await GetProduct(id, clients.CreateClient($"{variant}-catalog"), ct) is { } product
                ? Results.Ok(product)
                : Results.NotFound());
    }

    private static async Task<IResult> PlaceOrder(OrderRequest order, HttpClient catalog, HttpClient payments, CancellationToken ct)
    {
        if (order.Quantity <= 0)
            return Results.BadRequest(new { error = "Quantity must be positive" });

        var product = await GetProduct(order.ProductId, catalog, ct);
        if (product is null)
            return Results.NotFound(new { error = $"Product {order.ProductId} does not exist" });

        var orderId = Guid.NewGuid().ToString();
        var amount = product.Price * order.Quantity;

        using var request = new HttpRequestMessage(HttpMethod.Post, "/payments")
        {
            Content = JsonContent.Create(new PaymentRequest(orderId, amount, order.CardNumber)),
            Headers = { { "Idempotency-Key", orderId } } // one key per order, the same for every attempt
        };
        using var response = await payments.SendAsync(request, ct);

        // The payment was refused for good (e.g. invalid card), so the order is refused too.
        if (response.StatusCode == HttpStatusCode.BadRequest)
            return Results.BadRequest(new OrderResponse(orderId, "Rejected", amount, IsFallback: false));

        // Only the fallback of the resilient variant answers 202: the order is kept, the payment comes later.
        if (response.StatusCode == HttpStatusCode.Accepted)
            return Results.Ok(new OrderResponse(orderId, "PendingPayment", amount, IsFallback: true));

        response.EnsureSuccessStatusCode();
        return Results.Ok(new OrderResponse(orderId, "Confirmed", amount, IsFallback: false));
    }

    private static async Task<Product?> GetProduct(int id, HttpClient catalog, CancellationToken ct)
    {
        using var response = await catalog.GetAsync($"/products/{id}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Product>(ct);
    }

    // Not a protection, just a readable error: one log line instead of a stack trace per failed call.
    private static async ValueTask<object?> TurnFailuresInto502(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (Exception ex) when (!context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            var path = context.HttpContext.Request.Path;
            context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>()
                .LogError("{Path} failed: {Error}", path, ex.Message);
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
        }
    }
}

public record OrderRequest(int ProductId, int Quantity, string CardNumber);
public record OrderResponse(string OrderId, string Status, decimal Amount, bool IsFallback);
public record PaymentRequest(string OrderId, decimal Amount, string CardNumber);
public record Product(int Id, string Name, decimal Price);
