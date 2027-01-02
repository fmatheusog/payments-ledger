// Keeps recognized PostgreSQL availability failures distinct from interruptions with an uncertain write outcome.
using Npgsql;

namespace PaymentsLedger.Api;

/// <summary>Recognizes infrastructure failures that reads can report without exposing database details.</summary>
internal static class DatabaseAvailability
{
    /// <summary>Recognizes unavailable server states and transient driver failures without swallowing unrelated PostgreSQL errors.</summary>
    internal static bool IsUnavailable(NpgsqlException error) =>
        error is PostgresException serverError
            ? serverError.SqlState is PostgresErrorCodes.AdminShutdown or PostgresErrorCodes.CrashShutdown
                or PostgresErrorCodes.CannotConnectNow or PostgresErrorCodes.TooManyConnections
            : error.IsTransient;

    /// <summary>Opens a connection before posting begins, so an unavailable database cannot leave a reservation.</summary>
    internal static async ValueTask<NpgsqlConnection?> TryOpenAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        try
        {
            return await dataSource.OpenConnectionAsync(cancellationToken);
        }
        catch (NpgsqlException error) when (IsUnavailable(error))
        {
            return null;
        }
    }

    /// <summary>Returns a stable problem and correlation ID without connection or server details.</summary>
    internal static IResult Problem(HttpContext context) =>
        SessionPolicy.Problem(context, StatusCodes.Status503ServiceUnavailable, "database_unavailable");
}
