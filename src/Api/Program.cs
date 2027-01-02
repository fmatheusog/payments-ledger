// Entry point of the API (docs/architecture.md).
//
// It only puts the parts together. The rules about money live in the modules and in the
// database, which do not know about HTTP.
using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.OpenApi;
using Npgsql;
using PaymentsLedger.Api;
using PaymentsLedger.Ledger;
using PaymentsLedger.Wallet;

if (args is ["--check-ready"]) return await ContainerChecks.CheckReadyAsync();
if (args is ["--check-business-date"]) return ContainerChecks.CheckBusinessDate();

var builder = WebApplication.CreateBuilder(args);
// The wire contract uses JSON numbers for cents, including amounts returned in receipts.
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict);
// Register contract generation without exposing a documentation endpoint at runtime.
builder.Services.AddOpenApi(options => options.AddOperationTransformer((operation, context, _) =>
{
    // Middleware checks the header on authenticated routes, even when supplying it is optional.
    var metadata = context.Description.ActionDescriptor.EndpointMetadata;
    var requiresActor = metadata.OfType<RequireExpectedActorAttribute>().Any();
    if (requiresActor || metadata.OfType<IAuthorizeData>().Any())
    {
        operation.Parameters ??= [];
        operation.Parameters.Add(new OpenApiParameter
        {
            Name = SessionPolicy.ExpectedActor,
            In = ParameterLocation.Header,
            Required = requiresActor,
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
            Description = "The public actor code currently shown by the client.",
        });
    }

    if (metadata.OfType<RequireIdempotencyKeyAttribute>().Any())
    {
        operation.Parameters ??= [];
        operation.Parameters.Add(new OpenApiParameter
        {
            Name = IdempotencyKeys.Header,
            In = ParameterLocation.Header,
            Required = true,
            Schema = new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, MaxLength = IdempotencyKeys.MaxLength },
            Description = "One opaque key for this reviewed operation. Reuse it only for the same request.",
        });

        // Describe the headers that distinguish a replay from a wait or a stale session.
        foreach (var (status, value) in operation.Responses ?? [])
        {
            if (value is not OpenApiResponse response) continue;

            if (status is "201" or "404" or "422")
            {
                response.Headers ??= new Dictionary<string, IOpenApiHeader>();
                response.Headers[IdempotencyKeys.ReplayedHeader] = new OpenApiHeader
                {
                    Schema = new OpenApiSchema { Type = JsonSchemaType.Boolean },
                    Description = "Present with value true when this is the original saved response.",
                };
            }
            else if (status is "409" or "429" or "503")
            {
                response.Headers ??= new Dictionary<string, IOpenApiHeader>();
                response.Headers["Retry-After"] = new OpenApiHeader
                {
                    Schema = new OpenApiSchema { Type = JsonSchemaType.Integer },
                    Description = status switch
                    {
                        "409" => "Seconds before retrying request_in_progress. Absent when the session changed.",
                        "429" => "Seconds before retrying transfer_queue_full with the same key.",
                        _ => "Seconds before retrying a database_busy response with the same key.",
                    },
                };
            }
        }
    }

    return Task.CompletedTask;
}));
SessionPolicy.Add(builder);
builder.Services.AddSingleton<DatabaseCapacity>();
builder.Services.AddSingleton<TransferAdmission>();
builder.Services.AddSingleton(services => CreateDataSource(
    services.GetRequiredService<IConfiguration>(), services.GetRequiredService<DatabaseCapacity>()));
builder.Services.AddSingleton<CustomerDirectory>();
builder.Services.AddSingleton<WalletBalances>();
builder.Services.AddSingleton<WalletStatements>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<LedgerPosting>();
builder.Services.AddSingleton<WalletTransfers>();
builder.Services.AddSingleton<WalletProviderMovements>();
var app = builder.Build();
SessionPolicy.Use(app);

// API-only runs can start before the wallet has been built.
if (app.Environment.WebRootFileProvider.GetFileInfo("index.html").Exists)
{
    // Serve the build behind the same HTTP policy and reserve /api for API responses.
    app.UseWhen(context => !context.Request.Path.StartsWithSegments("/api"), web =>
    {
        web.UseDefaultFiles();
        web.UseStaticFiles();
    });
}

DemoSessionEndpoints.Map(app);
AccountEndpoints.Map(app);
StatementEndpoints.Map(app);
TransferEndpoints.Map(app);
ProviderEndpoints.Map(app);

// Tells the page, Docker and CI that the process answers. It does not open a database connection.
app.MapGet("/api/v1/health", () => TypedResults.Ok(new Health("ok")));

await app.RunAsync();
return 0;

// Build the application-role pool on first use, so health and operator sign-in need no database settings.
static NpgsqlDataSource CreateDataSource(IConfiguration configuration, DatabaseCapacity capacity)
{
    var password = configuration["LEDGER_APP_PASSWORD"];
    if (string.IsNullOrEmpty(password))
    {
        throw new InvalidOperationException("Set LEDGER_APP_PASSWORD before using wallet routes.");
    }

    var lockTimeout = configuration.GetValue("Database:LockTimeoutMilliseconds", 2000);
    var statementTimeout = configuration.GetValue("Database:StatementTimeoutMilliseconds", 5000);
    if (lockTimeout <= 0 || statementTimeout <= 0)
    {
        throw new InvalidOperationException("Database timeouts must be positive.");
    }

    return NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder
    {
        Host = configuration["LEDGER_DB_HOST"] ?? "127.0.0.1",
        Port = configuration["LEDGER_DB_PORT"] is { } port ? int.Parse(port, CultureInfo.InvariantCulture) : 4232,
        Database = configuration["LEDGER_DB_NAME"] ?? "payments_ledger",
        Username = "ledger_app",
        Password = password,
        MaxPoolSize = capacity.MaxPoolSize,
        // PostgreSQL cancels stalled work before the client command timeout (ADR 0005).
        Options = FormattableString.Invariant($"-c lock_timeout={lockTimeout} -c statement_timeout={statementTimeout}"),
    });
}

/// <summary>
/// Answer of the health check. It is an object, and not plain text, so that it can gain
/// fields later without breaking who reads it.
/// </summary>
internal sealed record Health(string Status);
