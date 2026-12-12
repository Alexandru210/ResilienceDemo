// CatalogService: simple and always healthy. Its only role in the demo is to show
// whether problems in PaymentService leak into calls that have nothing to do with payments.

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss.fff "; });

var app = builder.Build();

var products = new[]
{
    new Product(1, "Mechanical keyboard", 349.99m),
    new Product(2, "Wireless mouse", 129.50m),
    new Product(3, "27-inch monitor", 1199.00m)
}.ToDictionary(p => p.Id);

app.MapGet("/products/{id:int}", async (int id, CancellationToken ct) =>
{
    await Task.Delay(10, ct); // a realistic, small and constant response time
    return products.TryGetValue(id, out var product) ? Results.Ok(product) : Results.NotFound();
});

app.Run();

record Product(int Id, string Name, decimal Price);
