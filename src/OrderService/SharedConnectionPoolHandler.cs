namespace OrderService;

/// <summary>
/// Simulates a limited number of outbound connections shared by all dependencies,
/// like the ones of an egress proxy or the SNAT ports of a cloud load balancer.
///
/// Why simulate it: in async .NET a slow call does not block a thread, and SocketsHttpHandler keeps
/// a separate connection pool per host. Slow payments would therefore not slow the catalog down by
/// themselves. In real systems they do it through a shared, limited resource such as this one.
/// </summary>
public class SharedConnectionPool(int size)
{
    private readonly SemaphoreSlim _connections = new(size, size);

    public Task AcquireAsync(CancellationToken ct) => _connections.WaitAsync(ct);
    public void Release() => _connections.Release();
}

/// <summary>Holds one connection of the shared pool for as long as the HTTP call is in progress.</summary>
public class SharedConnectionPoolHandler(SharedConnectionPool pool) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        await pool.AcquireAsync(ct); // when all connections are busy, every caller waits here
        try
        {
            return await base.SendAsync(request, ct);
        }
        finally
        {
            pool.Release();
        }
    }
}
