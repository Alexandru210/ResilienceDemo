// Sends concurrent traffic to OrderService and compares the naive and the resilient variant.
//
// Every virtual user sends a request, waits for the answer, pauses one second and starts again.
// Order users place orders (catalog + payment); catalog users only read a product, so their
// latency shows whether slow payments affect calls that have nothing to do with payments.

using System.Diagnostics;
using System.Net.Http.Json;

const string Usage = """
    Usage: LoadGenerator [--variant naive|resilient|both] [--orders 200] [--catalog 20] [--seconds 20] [--url http://localhost:8080]
    """;

string variant = "both", url = "http://localhost:8080";
int orderUsers = 200, catalogUsers = 20, seconds = 20;

for (var i = 0; i < args.Length; i += 2)
{
    var value = i + 1 < args.Length ? args[i + 1] : "";
    var valid = args[i] switch
    {
        "--variant" => (variant = value) is "naive" or "resilient" or "both",
        "--orders" => int.TryParse(value, out orderUsers) && orderUsers >= 0,
        "--catalog" => int.TryParse(value, out catalogUsers) && catalogUsers >= 0,
        "--seconds" => int.TryParse(value, out seconds) && seconds > 0,
        "--url" => Uri.IsWellFormedUriString(url = value, UriKind.Absolute),
        _ => false
    };
    if (!valid)
    {
        Console.Error.WriteLine($"Invalid argument: {args[i]} {value}\n{Usage}");
        return 1;
    }
}

using var http = new HttpClient { BaseAddress = new Uri(url) };
var order = new { productId = 1, quantity = 1, cardNumber = "4111111111111111" };

string[] variants = variant == "both" ? ["naive", "resilient"] : [variant];
var report = new List<string>();

foreach (var name in variants)
{
    try
    {
        using var warmUp = await http.GetAsync($"/{name}/catalog/1");
    }
    catch (HttpRequestException ex)
    {
        Console.Error.WriteLine($"OrderService is not reachable at {url}: {ex.Message}");
        return 1;
    }

    Console.WriteLine($"Running /{name} for {seconds} s with {orderUsers} order users and {catalogUsers} catalog users...");
    var end = DateTime.UtcNow.AddSeconds(seconds);
    var orders = RunUsers(orderUsers, end, () => http.PostAsJsonAsync($"/{name}/orders", order));
    var catalog = RunUsers(catalogUsers, end, () => http.GetAsync($"/{name}/catalog/1"));

    report.Add(Row(name, "orders", await orders));
    report.Add(Row(name, "catalog", await catalog));
}

Console.WriteLine();
Console.WriteLine($"{"variant",-10} {"traffic",-8} {"requests",8} {"success",8} {"fallback",8} {"errors",8} {"p50 ms",8} {"p95 ms",8} {"max ms",8}");
Console.WriteLine(new string('-', 82));
report.ForEach(Console.WriteLine);
return 0;

static async Task<List<Result>> RunUsers(int count, DateTime end, Func<Task<HttpResponseMessage>> send)
{
    var users = Enumerable.Range(0, count).Select(_ => RunUser(end, send));
    return (await Task.WhenAll(users)).SelectMany(results => results).ToList();
}

static async Task<List<Result>> RunUser(DateTime end, Func<Task<HttpResponseMessage>> send)
{
    var results = new List<Result>();
    await Task.Delay(Random.Shared.Next(1000)); // users do not all start in the same instant

    while (DateTime.UtcNow < end)
    {
        var start = Stopwatch.GetTimestamp();
        var outcome = await Send(send);
        results.Add(new Result(outcome, Stopwatch.GetElapsedTime(start).TotalMilliseconds));
        await Task.Delay(1000);
    }
    return results;
}

static async Task<Outcome> Send(Func<Task<HttpResponseMessage>> send)
{
    try
    {
        using var response = await send();
        if (!response.IsSuccessStatusCode)
            return Outcome.Error;

        // Products have no isFallback property, so for them this is always false.
        var body = await response.Content.ReadFromJsonAsync<Body>();
        return body!.IsFallback ? Outcome.Fallback : Outcome.Success;
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        return Outcome.Error; // connection failure or HttpClient timeout
    }
}

static string Row(string variant, string traffic, List<Result> results)
{
    var latencies = results.Select(r => r.Milliseconds).Order().ToList();
    int Count(Outcome outcome) => results.Count(r => r.Outcome == outcome);
    double Percentile(double p) => latencies.Count == 0 ? 0 : latencies[(int)Math.Ceiling(p * latencies.Count) - 1];

    return $"{variant,-10} {traffic,-8} {results.Count,8} {Count(Outcome.Success),8} {Count(Outcome.Fallback),8} {Count(Outcome.Error),8} " +
           $"{Percentile(0.50),8:F0} {Percentile(0.95),8:F0} {Percentile(1),8:F0}";
}

enum Outcome { Success, Fallback, Error }
record Result(Outcome Outcome, double Milliseconds);
record Body(bool IsFallback);
