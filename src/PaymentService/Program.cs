using System.Collections.Concurrent;
using Microsoft.AspNetCore.Mvc;
using PaymentService;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss.fff "; });
builder.Services.AddSingleton<ChaosState>();

var app = builder.Build();

// Processed payments, by Idempotency-Key. In memory only: a restart clears them.
var payments = new ConcurrentDictionary<string, Payment>();

app.MapPost("/payments", async (
    PaymentRequest request,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    ChaosState chaos,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    var (latencyMs, errorRate) = chaos.Current;

    // Injected failure, before anything is processed: a transient error, safe to retry.
    if (Random.Shared.NextDouble() < errorRate)
    {
        logger.LogWarning("Order {OrderId}: injected 503", request.OrderId);
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    // Permanent errors: retrying the same request can never succeed.
    if (string.IsNullOrWhiteSpace(idempotencyKey))
        return Results.BadRequest(new { error = "Idempotency-Key header is required" });
    if (request.Amount <= 0)
        return Results.BadRequest(new { error = "Amount must be positive" });
    if (request.CardNumber is not { Length: 16 } || !request.CardNumber.All(char.IsAsciiDigit))
        return Results.BadRequest(new { error = "Card number must have 16 digits" });

    // GetOrAdd is atomic: for a given key only one payment is ever stored, even if
    // the original request and its retry arrive at the same time.
    var candidate = new Payment(Guid.NewGuid(), request.OrderId, request.Amount);
    var payment = payments.GetOrAdd(idempotencyKey, candidate);
    var replayed = !ReferenceEquals(payment, candidate);

    if (replayed)
        logger.LogInformation("Order {OrderId}: duplicate request, returning existing payment {PaymentId}", payment.OrderId, payment.Id);
    else
        logger.LogInformation("Order {OrderId}: payment {PaymentId} authorized", payment.OrderId, payment.Id);

    // Injected latency, after processing: if the caller times out here, the payment went through
    // but the response was lost. This is why retries need the Idempotency-Key.
    await Task.Delay(latencyMs, ct);

    return Results.Ok(new PaymentResponse(payment.Id, "Authorized", replayed));
});

app.MapGet("/admin/chaos", (ChaosState chaos) => chaos.Current);

app.MapPost("/admin/chaos", (ChaosSettings settings, ChaosState chaos, ILogger<Program> logger) =>
{
    if (settings.LatencyMs is < 0 or > 60_000 || settings.ErrorRate is not (>= 0 and <= 1))
        return Results.BadRequest(new { error = "latencyMs must be 0-60000 and errorRate must be 0-1" });

    chaos.Current = settings;
    logger.LogWarning("CHAOS settings changed: latency {LatencyMs} ms, error rate {ErrorRate:P0}", settings.LatencyMs, settings.ErrorRate);
    return Results.Ok(settings);
});

app.Run();

record PaymentRequest(string OrderId, decimal Amount, string CardNumber);
record PaymentResponse(Guid PaymentId, string Status, bool Replayed);
record Payment(Guid Id, string OrderId, decimal Amount);
