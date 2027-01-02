using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.HttpResults;
using Npgsql;
using PaymentsLedger.Wallet;

namespace PaymentsLedger.Api;

/// <summary>Starts and ends a simulated session for the identities supplied by the local demo.</summary>
internal static class DemoSessionEndpoints
{
    internal const string AccountClaim = "wallet_account_id";

    /// <summary>Publishes the customer picker and the session lifecycle endpoints.</summary>
    internal static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api/v1");
        api.MapGet("/customers", ListAsync)
            .Produces<CustomerChoice[]>()
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        api.MapGet("/session", Current).RequireAuthorization()
            .WithDescription("Reads the current cookie session. Omit a stale Expected-Actor header to recover the current identity.")
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status409Conflict);
        api.MapPost("/session", EnterAsync)
            .WithDescription("Starts a demo session. The browser must send an allowed Origin.")
            .Produces<SessionView>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        api.MapDelete("/session", (Delegate)LeaveAsync)
            .WithDescription("Clears the demo session cookie. The browser must send an allowed Origin.")
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    /// <summary>Lists the fictional recipients without internal account details.</summary>
    private static async Task<IResult> ListAsync(HttpContext context, CustomerDirectory directory, CancellationToken cancellationToken)
    {
        try
        {
            return TypedResults.Ok(await directory.ListAsync(cancellationToken));
        }
        catch (NpgsqlException error) when (DatabaseAvailability.IsUnavailable(error))
        {
            return DatabaseAvailability.Problem(context);
        }
    }

    /// <summary>Recovers the current identity when the client omits an outdated Expected-Actor header.</summary>
    private static Ok<SessionView> Current(HttpContext context)
    {
        var view = ReadView(context.User);
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(view);
    }

    /// <summary>Chooses the role and account on the server and writes the protected session cookie.</summary>
    private static async Task<IResult> EnterAsync(SessionChoice choice, HttpContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(choice.Actor) || choice.Actor.Length > 64)
        {
            return SessionPolicy.Problem(context, 400, "invalid_actor");
        }

        var role = SessionPolicy.Operator;
        var name = "Operator";
        Guid? account = null;
        if (!string.Equals(choice.Actor, SessionPolicy.Operator, StringComparison.Ordinal))
        {
            // Resolve the directory only for a customer selection. The fixed operator needs no database lookup.
            var directory = context.RequestServices.GetRequiredService<CustomerDirectory>();
            CustomerIdentity? customer;
            try
            {
                customer = await directory.FindAsync(choice.Actor, cancellationToken);
            }
            catch (NpgsqlException error) when (DatabaseAvailability.IsUnavailable(error))
            {
                return DatabaseAvailability.Problem(context);
            }
            if (customer is null) return SessionPolicy.Problem(context, 404, "unknown_actor");

            role = SessionPolicy.Customer;
            name = customer.Name;
            account = customer.AccountId;
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, choice.Actor),
            new(ClaimTypes.Name, name),
            new(ClaimTypes.Role, role),
        };
        if (account is Guid accountId) claims.Add(new Claim(AccountClaim, accountId.ToString()));

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
        await context.SignInAsync(principal);
        return TypedResults.Ok(ReadView(principal));
    }

    /// <summary>Asks the cookie handler to clear the browser's session, including anonymous sign-outs.</summary>
    private static async Task<NoContent> LeaveAsync(HttpContext context)
    {
        await context.SignOutAsync();
        return TypedResults.NoContent();
    }

    /// <summary>Builds the public view from claims issued by this host, without the account identifier.</summary>
    private static SessionView ReadView(ClaimsPrincipal principal) => new(
        principal.FindFirstValue(ClaimTypes.NameIdentifier)!, principal.FindFirstValue(ClaimTypes.Name)!,
        principal.FindFirstValue(ClaimTypes.Role)!);

    /// <summary>Only the public actor code is supplied by the browser.</summary>
    private sealed record SessionChoice(string? Actor);

    /// <summary>The public session state needed by the browser.</summary>
    private sealed record SessionView(string Actor, string Name, string Role);
}
