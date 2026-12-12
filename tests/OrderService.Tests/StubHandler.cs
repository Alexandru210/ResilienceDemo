using System.Collections.Concurrent;

namespace OrderService.Tests;

/// <summary>Replaces the network: answers the calls of an HttpClient and remembers them.</summary>
public class StubHandler(Func<int, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    private int _calls;

    public int Calls => _calls;
    public ConcurrentQueue<string> IdempotencyKeys { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Headers.TryGetValues("Idempotency-Key", out var values))
            IdempotencyKeys.Enqueue(values.Single());

        return respond(Interlocked.Increment(ref _calls), ct); // call number, starting from 1
    }
}
