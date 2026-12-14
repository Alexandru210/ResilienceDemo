using System.Net;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Polly.Fallback;

namespace OrderService;

/// <summary>
/// The resilience pipelines. In Polly the first strategy added is the outermost one, so the code reads
/// in the same order a request goes through it:
///
///   Fallback -> Bulkhead -> Total timeout -> Retry -> Circuit breaker -> Attempt timeout -> HTTP call
/// </summary>
public static class ResiliencePipelines
{
    public static IHttpClientBuilder AddPaymentsResilience(this IHttpClientBuilder client)
    {
        client.AddResilienceHandler("payments", (pipeline, context) =>
        {
            var logger = CreateLogger(context, "payments");

            // 1. Fallback: the payment could not be made now, so accept the order without it.
            // Charging it later would be the job of a background process, which this demo does not have.
            pipeline.AddFallback(new FallbackStrategyOptions<HttpResponseMessage>
            {
                // Only technical failures. A 400 (invalid card) is a valid answer and must reach the caller.
                ShouldHandle = args => ValueTask.FromResult(
                    HttpClientResiliencePredicates.IsTransient(args.Outcome) ||
                    args.Outcome.Exception is ExecutionRejectedException), // timeout, open circuit, full bulkhead
                // 202 Accepted = "received, not processed yet". The order flow turns it into PendingPayment.
                FallbackAction = _ => Outcome.FromResultAsValueTask(new HttpResponseMessage(HttpStatusCode.Accepted)),
                OnFallback = args =>
                {
                    logger.LogWarning("FALLBACK: order accepted as PendingPayment (reason: {Reason})", Describe(args.Outcome));
                    return ValueTask.CompletedTask;
                }
            });

            AddCommonStrategies(pipeline, logger);
        });
        return client;
    }

    // No fallback here: there is no sensible replacement for a product that could not be read.
    public static IHttpClientBuilder AddCatalogResilience(this IHttpClientBuilder client)
    {
        client.AddResilienceHandler("catalog", (pipeline, context) =>
            AddCommonStrategies(pipeline, CreateLogger(context, "catalog")));
        return client;
    }

    // Called once per pipeline, so payments and catalog each get their own bulkhead and circuit.
    private static void AddCommonStrategies(ResiliencePipelineBuilder<HttpResponseMessage> pipeline, ILogger logger)
    {
        // 2. Bulkhead: at most 50 calls at a time plus 10 waiting. The rest are rejected immediately.
        pipeline.AddRateLimiter(new HttpRateLimiterStrategyOptions
        {
            DefaultRateLimiterOptions = new ConcurrencyLimiterOptions { PermitLimit = 50, QueueLimit = 10 },
            OnRejected = _ =>
            {
                logger.LogWarning("BULKHEAD: call rejected, 50 running and 10 queued");
                return ValueTask.CompletedTask;
            }
        });

        // 3. Total timeout: the limit for all attempts together, including the delays between them.
        pipeline.AddTimeout(new HttpTimeoutStrategyOptions
        {
            Timeout = TimeSpan.FromSeconds(10),
            OnTimeout = _ =>
            {
                logger.LogWarning("TIMEOUT: total limit of 10 s reached");
                return ValueTask.CompletedTask;
            }
        });

        // 4. Retry: by default only transient errors (5xx, 408, 429, network errors, attempt timeouts).
        // An open circuit is not transient, so it ends the retries at once.
        pipeline.AddRetry(new HttpRetryStrategyOptions
        {
            MaxRetryAttempts = 3,
            Delay = TimeSpan.FromMilliseconds(500),
            BackoffType = DelayBackoffType.Exponential,
            UseJitter = true,
            OnRetry = args =>
            {
                logger.LogWarning("RETRY {Attempt}/3 in {Delay:F0} ms (reason: {Reason})",
                    args.AttemptNumber + 1, args.RetryDelay.TotalMilliseconds, Describe(args.Outcome));
                return ValueTask.CompletedTask;
            }
        });

        // 5. Circuit breaker: opens when at least half of 10+ attempts failed in the last 30 s.
        // It is inside the retry, so it counts every attempt, not every order.
        pipeline.AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
        {
            FailureRatio = 0.5,
            MinimumThroughput = 10,
            SamplingDuration = TimeSpan.FromSeconds(30),
            BreakDuration = TimeSpan.FromSeconds(15),
            OnOpened = args =>
            {
                logger.LogError("CIRCUIT OPENED for {Seconds} s (reason: {Reason})", args.BreakDuration.TotalSeconds, Describe(args.Outcome));
                return ValueTask.CompletedTask;
            },
            OnHalfOpened = _ =>
            {
                logger.LogWarning("CIRCUIT HALF-OPENED: the next call is a probe");
                return ValueTask.CompletedTask;
            },
            OnClosed = _ =>
            {
                logger.LogInformation("CIRCUIT CLOSED: calls go through again");
                return ValueTask.CompletedTask;
            }
        });

        // 6. Attempt timeout: the limit for a single HTTP call.
        pipeline.AddTimeout(TimeSpan.FromSeconds(2));
    }

    private static ILogger CreateLogger(ResilienceHandlerContext context, string dependency) =>
        context.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger($"Resilience.{dependency}");

    private static string Describe(Outcome<HttpResponseMessage> outcome) =>
        outcome.Exception?.GetType().Name ?? $"HTTP {(int)outcome.Result!.StatusCode}";
}
