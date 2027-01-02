// Shared calendar rule for posting and the runtime image's verification command.
namespace PaymentsLedger.Ledger;

/// <summary>Resolves the posting date in the ledger's business timezone.</summary>
public static class BusinessCalendar
{
    private static readonly TimeZoneInfo BusinessZone = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");

    /// <summary>Converts an instant to its local business date using the installed timezone data.</summary>
    public static DateOnly DateAt(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, BusinessZone).DateTime);
}
