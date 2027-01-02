// Entry point of the API (docs/architecture.md).
//
// It only puts the parts together. The rules about money live in the modules and in the
// database, which do not know about HTTP.
using PaymentsLedger.Api;

var builder = WebApplication.CreateBuilder(args);
SessionPolicy.Add(builder);
builder.Services.AddSingleton(services => CustomerDirectory.CreateDataSource(services.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<CustomerDirectory>();
var app = builder.Build();
SessionPolicy.Use(app);
DemoSessionEndpoints.Map(app);

// Tells the page, Docker and CI that the process answers. It does not open a database connection.
app.MapGet("/api/v1/health", () => TypedResults.Ok(new Health("ok")));

app.Run();

/// <summary>
/// Answer of the health check. It is an object, and not plain text, so that it can gain
/// fields later without breaking who reads it.
/// </summary>
internal sealed record Health(string Status);
