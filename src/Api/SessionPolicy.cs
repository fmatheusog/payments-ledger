using System.Collections.Concurrent;
using System.Security.Claims;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.HttpResults;

namespace PaymentsLedger.Api;

/// <summary>Applies the HTTP trust boundary and session rules before application handlers run.</summary>
internal static partial class SessionPolicy
{
    internal const string Customer = "customer";
    internal const string Operator = "operator";
    internal const string ExpectedActor = "Expected-Actor";
    internal const string CookieName = "PaymentsLedger.Session";

    /// <summary>Sets up the protected cookie and keeps authorization separate from the selected identity.</summary>
    internal static void Add(WebApplicationBuilder builder)
    {
        builder.Services.AddDataProtection();
        // The framework's hosted key manager also uses the in-memory store, so startup never writes keys to disk.
        builder.Services.Configure<KeyManagementOptions>(options => options.XmlRepository = new VolatileKeys());
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
        {
            options.Cookie.Name = CookieName;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            // Local loopback uses HTTP; HTTPS responses also mark the cookie Secure.
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.Events.OnRedirectToLogin = context => WriteProblemAsync(context.HttpContext, 401, "session_required");
            options.Events.OnRedirectToAccessDenied = context => WriteProblemAsync(context.HttpContext, 403, "role_required");
        });
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(Customer, policy => policy.RequireRole(Customer))
            .AddPolicy(Operator, policy => policy.RequireRole(Operator));

        // Send binding errors through the same status-code pages in development and production.
        builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);

        // Hosting diagnostics include the query string. Keep request logs to the explicit fields below.
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
    }

    /// <summary>Checks the public address before authentication and the expected actor before the endpoint.</summary>
    internal static void Use(WebApplication app)
    {
        var authorities = Allowed(app, "Authorities", "127.0.0.1:4231", "localhost:4231",
            "127.0.0.1:4230", "localhost:4230");
        var origins = Allowed(app, "Origins", "http://127.0.0.1:4231", "http://localhost:4231",
            "http://127.0.0.1:4230", "http://localhost:4230");

        app.Use(async (context, next) =>
        {
            await next(context);
            RequestFinished(app.Logger, context.TraceIdentifier, context.Response.StatusCode);
        });
        app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            SuppressDiagnosticsCallback = _ => true,
            ExceptionHandler = context =>
            {
                var error = context.Features.Get<IExceptionHandlerFeature>()?.Error;
                RequestFailed(app.Logger, context.TraceIdentifier, error?.GetType().Name);
                return WriteProblemAsync(context, 500, "internal_error");
            },
        });
        app.UseStatusCodePages(context => WriteProblemAsync(context.HttpContext,
            context.HttpContext.Response.StatusCode, CodeFor(context.HttpContext.Response.StatusCode)));
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if (!authorities.Contains(request.Host.Value ?? string.Empty))
            {
                await WriteProblemAsync(context, 400, "invalid_host");
                return;
            }

            if (ChangesState(request.Method) && (request.Headers.Origin.Count != 1 ||
                !origins.Contains(request.Headers.Origin[0] ?? string.Empty)))
            {
                await WriteProblemAsync(context, 403, "invalid_origin");
                return;
            }

            await next(context);
        });
        app.UseAuthentication();
        // An outdated tab must refresh its session even if the new actor has a different role.
        app.Use(async (context, next) =>
        {
            var expected = context.Request.Headers[ExpectedActor];
            if (context.User.Identity?.IsAuthenticated == true && expected.Count != 0)
            {
                var actor = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (actor is null || expected.Count != 1 || !string.Equals(expected[0], actor, StringComparison.Ordinal))
                {
                    await WriteProblemAsync(context, 409, "session_changed");
                    return;
                }
            }

            await next(context);
        });
        app.UseAuthorization();
        app.Use(async (context, next) =>
        {
            var required = context.GetEndpoint()?.Metadata.GetMetadata<RequireExpectedActorAttribute>() is not null;
            if (required && context.User.Identity?.IsAuthenticated != true)
            {
                await WriteProblemAsync(context, 401, "session_required");
                return;
            }

            if (required && !context.Request.Headers.ContainsKey(ExpectedActor))
            {
                await WriteProblemAsync(context, 400, "expected_actor_required");
                return;
            }

            await next(context);
        });
    }

    /// <summary>Builds exact allowlists from configuration or the two local entry points.</summary>
    private static HashSet<string> Allowed(WebApplication app, string key, string loopback, string localhost,
        string developmentLoopback, string developmentLocalhost)
    {
        var configured = app.Configuration.GetSection($"SessionHttp:{key}").Get<string[]>();
        var allowed = new HashSet<string>(configured ?? [loopback, localhost], StringComparer.OrdinalIgnoreCase);
        if (app.Environment.IsDevelopment())
        {
            allowed.Add(developmentLoopback);
            allowed.Add(developmentLocalhost);
        }

        return allowed;
    }

    /// <summary>Requires a browser origin on every method other than safe reads and OPTIONS.</summary>
    private static bool ChangesState(string method) =>
        !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsOptions(method);

    /// <summary>Maps framework errors that have no application-specific code.</summary>
    private static string CodeFor(int status) => status switch
    {
        400 => "invalid_request",
        404 => "not_found",
        405 => "method_not_allowed",
        _ => "http_error",
    };

    /// <summary>Returns the same identifier the server logs without echoing request content.</summary>
    private static Task WriteProblemAsync(HttpContext context, int status, string code) => Problem(context, status, code).ExecuteAsync(context);

    /// <summary>Reads the account claim issued by the server for an authorized customer.</summary>
    internal static Guid CustomerAccount(HttpContext context) =>
        Guid.Parse(context.User.FindFirstValue(DemoSessionEndpoints.AccountClaim)!);

    /// <summary>Gives application handlers the same error format and request ID as the policy.</summary>
    internal static ProblemHttpResult Problem(HttpContext context, int status, string code) => TypedResults.Problem(
        statusCode: status, extensions: new Dictionary<string, object?>
        {
            ["code"] = code,
            ["requestId"] = context.TraceIdentifier,
        });

    [LoggerMessage(Level = LogLevel.Information, Message = "Request {RequestId} finished with status {StatusCode}")]
    private static partial void RequestFinished(ILogger logger, string requestId, int statusCode);

    [LoggerMessage(Level = LogLevel.Error, Message = "Request {RequestId} failed with exception type {ExceptionType}")]
    private static partial void RequestFailed(ILogger logger, string requestId, string? exceptionType);

    /// <summary>Stores framework-generated key records only for the lifetime of this API host.</summary>
    private sealed class VolatileKeys : IXmlRepository
    {
        private readonly ConcurrentQueue<XElement> _elements = new();

        /// <summary>Returns a snapshot without sharing mutable XML with the framework's readers.</summary>
        public IReadOnlyCollection<XElement> GetAllElements() => _elements.Select(element => new XElement(element)).ToArray();

        /// <summary>Stores a copy of the record without persisting it.</summary>
        public void StoreElement(XElement element, string friendlyName) => _elements.Enqueue(new XElement(element));
    }
}

/// <summary>Requires an expected actor on endpoints that must detect an outdated authenticated page.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class RequireExpectedActorAttribute : Attribute;
