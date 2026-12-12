using OrderService;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss.fff "; });

var paymentsUrl = new Uri(builder.Configuration["Services:Payments"]!);
var catalogUrl = new Uri(builder.Configuration["Services:Catalog"]!);
var poolSize = builder.Configuration.GetValue<int>("ConnectionPoolSize");

// Naive variant: plain HttpClients, no protection. Both take connections from the same pool.
var naivePool = new SharedConnectionPool(poolSize);
builder.Services.AddHttpClient("naive-payments", c => c.BaseAddress = paymentsUrl)
    .AddHttpMessageHandler(() => new SharedConnectionPoolHandler(naivePool));
builder.Services.AddHttpClient("naive-catalog", c => c.BaseAddress = catalogUrl)
    .AddHttpMessageHandler(() => new SharedConnectionPoolHandler(naivePool));

var app = builder.Build();

app.MapOrderEndpoints("naive");

app.Run();
