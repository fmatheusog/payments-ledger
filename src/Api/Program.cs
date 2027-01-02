// Entry point of the API (docs/architecture.md).
//
// It only puts the parts together. The rules about money live in the modules and in the
// database, which do not know about HTTP.
using PaymentsLedger.Api;

var builder = WebApplication.CreateBuilder(args);
SessionPolicy.Add(builder);
var app = builder.Build();
SessionPolicy.Use(app);

// Tells the page, Docker and CI that the process answers. It says nothing about the
// database yet, because the API does not use it yet.
app.MapGet("/api/v1/health", () => TypedResults.Ok(new Health("ok")));

app.Run();

/// <summary>
/// Answer of the health check. It is an object, and not plain text, so that it can gain
/// fields later without breaking who reads it.
/// </summary>
internal sealed record Health(string Status);
