// Defines the exchange format between the real recorder and the static ledger demo.
using System.Text.Json;

namespace PaymentsLedger.Workloads;

/// <summary>Collects observed HTTP deliveries and committed entries from one isolated run.</summary>
public sealed record TransferRecording(
    int Version,
    string Commit,
    DateTimeOffset CapturedAtUtc,
    long GateReleaseStartedUs,
    int PostingWaiters,
    int DuplicateWaiters,
    RecordedAccount[] Accounts,
    RecordedDelivery[] Deliveries,
    RecordedEntry[] Entries)
{
    /// <summary>Identifies the schema that the validator and the demo understand.</summary>
    public const int CurrentVersion = 1;
}

/// <summary>Describes a fictional account and its observed opening and final balances in cents.</summary>
public sealed record RecordedAccount(string Code, string Name, long OpeningCents, long FinalCents);

/// <summary>Records the public response and relative timing for exactly one HTTP delivery.</summary>
public sealed record RecordedDelivery(
    int Number,
    string Actor,
    string Key,
    RecordingTransferBody Body,
    long StartedUs,
    long EndedUs,
    int Status,
    bool Replayed,
    string? Location,
    JsonElement Answer);

/// <summary>Carries a single committed ledger entry without reconstructing its post-entry balance.</summary>
public sealed record RecordedEntry(long Sequence, Guid TransactionId, string Account, long AmountCents, long BalanceAfterCents);
