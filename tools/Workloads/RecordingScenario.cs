// Plans the simultaneous-transfer recording without assuming a particular order of database locks.
namespace PaymentsLedger.Workloads;

/// <summary>Describes a reproducible load to send to the real API for ADR 0011.</summary>
public sealed record RecordingScenario(
    IReadOnlyList<RecordingAccount> Accounts,
    IReadOnlyList<RecordingDelivery> Deliveries,
    RecordingExpectations Expectations)
{
    /// <summary>Creates 20 deliveries per account with funded, repeated, conflicting and oversized intents.</summary>
    public static RecordingScenario Create()
    {
        // The first eight accounts are provided by DemoSeed. The recorder provisions the last two only in its own database.
        RecordingAccount[] accounts =
        [
            new("alba", "Alba da Nuvem", 50_000),
            new("bento", "Bento Ipê", 42_000),
            new("cora", "Cora das Flores", 65_000),
            new("dante", "Dante do Vale", 30_000),
            new("eva", "Eva Estelar", 75_000),
            new("felix", "Félix do Lago", 28_000),
            new("gabi", "Gabi do Farol", 36_000),
            new("hugo", "Hugo da Lua", 54_000),
            new("iris", "Íris do Cedro", 31_000, RequiresSeed: true),
            new("juca", "Juca do Horizonte", 37_000, RequiresSeed: true),
        ];

        var deliveries = new List<RecordingDelivery>(accounts.Length * 20);

        // All customer funds remain within these ten accounts, so no schedule can fund the oversized requests.
        var overdraftCents = accounts.Sum(account => account.OpeningCents) + 1;
        for (var index = 0; index < accounts.Length; index++)
        {
            var actor = accounts[index].Code;
            for (var regular = 0; regular < 14; regular++)
            {
                var receiver = accounts[(index + 1 + regular % (accounts.Length - 1)) % accounts.Length].Code;
                var label = FormattableString.Invariant($"regular-{regular + 1:D2}");
                AddDelivery(deliveries, actor, label, new(receiver, 100 + 25L * regular, "Fictional concurrent transfer"),
                    RecordingIntent.Regular);
            }

            var neighbor = accounts[(index + 1) % accounts.Length].Code;
            var repeated = new RecordingTransferBody(neighbor, 1_100, "Fictional repeated transfer");
            AddDelivery(deliveries, actor, "repeat", repeated, RecordingIntent.Repeated);
            AddDelivery(deliveries, actor, "repeat", repeated, RecordingIntent.Repeated);

            // Only the amount differs. Either funded body may win without changing the expected counts.
            var conflicting = new RecordingTransferBody(neighbor, 1_750, "Fictional conflicting transfer");
            AddDelivery(deliveries, actor, "conflict", conflicting, RecordingIntent.Conflicting);
            AddDelivery(deliveries, actor, "conflict", conflicting with { AmountCents = 2_100 }, RecordingIntent.Conflicting);

            var overdraft = new RecordingTransferBody(neighbor, overdraftCents, "Fictional oversized transfer");
            AddDelivery(deliveries, actor, "overdraft-1", overdraft, RecordingIntent.Overdraft);
            AddDelivery(deliveries, actor, "overdraft-2", overdraft, RecordingIntent.Overdraft);
        }

        return new RecordingScenario(Array.AsReadOnly(accounts), deliveries.AsReadOnly(),
            new(PostedTransfers: 160, TransferEntries: 320, Replays: 10, KeyConflicts: 10, InsufficientFunds: 20));
    }

    /// <summary>Assigns a stable delivery number and an actor-scoped key for correlation with real observations.</summary>
    private static void AddDelivery(List<RecordingDelivery> deliveries, string actor, string label,
        RecordingTransferBody body, RecordingIntent intent) =>
        deliveries.Add(new(deliveries.Count + 1, actor, $"demo-{actor}-{label}", body, intent));
}

/// <summary>Identifies a fictional recording account and its opening balance in whole cents.</summary>
public sealed record RecordingAccount(string Code, string Name, long OpeningCents, bool RequiresSeed = false);

/// <summary>Identifies one planned HTTP delivery independently of retries, response times and commit order.</summary>
public sealed record RecordingDelivery(int Number, string Actor, string Key, RecordingTransferBody Body, RecordingIntent Intent);

/// <summary>Matches the public transfer payload so identities and idempotency keys stay outside the JSON body.</summary>
public sealed record RecordingTransferBody(string ReceiverCode, long AmountCents, string Description);

/// <summary>Explains why a request was included in the load without naming a winning delivery.</summary>
public enum RecordingIntent
{
    Regular,
    Repeated,
    Conflicting,
    Overdraft,
}

/// <summary>States invariant counts to validate after capture. The recorder must obtain all observations from the real system.</summary>
public sealed record RecordingExpectations(
    int PostedTransfers, int TransferEntries, int Replays, int KeyConflicts, int InsufficientFunds);
