// Rejects incomplete or inconsistent observations before the static demo can publish them.
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PaymentsLedger.Workloads;

/// <summary>Enforces the recording schema, HTTP contract and consistency of the observed history.</summary>
public static class RecordingValidator
{
    private const long MaxSafeJsonInteger = 9_007_199_254_740_991L;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    /// <summary>Loads a recording using the same strict schema as the published artifact.</summary>
    public static async Task<TransferRecording> ReadAsync(Stream source, CancellationToken cancellationToken = default)
    {
        TransferRecording? recording;
        try
        {
            recording = await JsonSerializer.DeserializeAsync<TransferRecording>(source, Json, cancellationToken);
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"Invalid recording JSON at {error.Path}.", error);
        }

        Require(recording is not null, "A recording must be a JSON object.");
        Validate(recording);
        return recording;
    }

    /// <summary>Checks the complete artifact before writing any bytes to the output.</summary>
    public static Task WriteAsync(Stream destination, TransferRecording recording, CancellationToken cancellationToken = default)
    {
        Validate(recording);
        return JsonSerializer.SerializeAsync(destination, recording, Json, cancellationToken);
    }

    /// <summary>Checks correspondence with the scenario without assuming who wins a competing key.</summary>
    public static void Validate(TransferRecording recording)
    {
        ArgumentNullException.ThrowIfNull(recording);
        var plan = RecordingScenario.Create();
        var duplicateWaiters = plan.Expectations.Replays + plan.Expectations.KeyConflicts;
        Require(recording.Version == TransferRecording.CurrentVersion, "Unsupported recording version.");
        Require(recording.Commit is { Length: 40 } && recording.Commit.All(Uri.IsHexDigit), "Expected a full Git commit SHA.");
        Require(recording.CapturedAtUtc != default && recording.CapturedAtUtc.Offset == TimeSpan.Zero, "Expected a UTC capture timestamp.");
        Require(recording.GateReleaseStartedUs is > 0 and <= MaxSafeJsonInteger &&
            recording.PostingWaiters == plan.Deliveries.Count - duplicateWaiters && recording.DuplicateWaiters == duplicateWaiters,
            "Expected simultaneous database lock waits for every planned delivery.");

        var accounts = ValidateAccounts(recording.Accounts, plan);
        var deliveries = ValidateDeliveries(recording.Deliveries, plan, recording.GateReleaseStartedUs);
        var postings = ValidateAnswers(plan, deliveries, accounts);
        ValidateEntries(recording.Entries, plan.Expectations.TransferEntries, postings, accounts);
    }

    /// <summary>Checks opening balances and identities against the fictional accounts in the scenario.</summary>
    private static Dictionary<string, RecordedAccount> ValidateAccounts(RecordedAccount[] accounts, RecordingScenario plan)
    {
        Require(accounts is not null && accounts.Length == plan.Accounts.Count, "Incorrect number of recorded accounts.");
        var planned = plan.Accounts.ToDictionary(account => account.Code, StringComparer.Ordinal);
        var recorded = new Dictionary<string, RecordedAccount>(StringComparer.Ordinal);
        foreach (var account in accounts)
        {
            Require(account is not null && account.Code is not null &&
                planned.TryGetValue(account.Code, out var expected) && account.Name == expected.Name &&
                account.OpeningCents == expected.OpeningCents && account.FinalCents >= 0 &&
                recorded.TryAdd(account.Code, account), "Invalid, repeated or unexpected recording account.");
        }

        return recorded;
    }

    /// <summary>Checks each observed request and its position relative to release of the database locks.</summary>
    private static Dictionary<int, RecordedDelivery> ValidateDeliveries(RecordedDelivery[] deliveries,
        RecordingScenario plan, long releaseUs)
    {
        Require(deliveries is not null && deliveries.Length == plan.Deliveries.Count, "Incorrect number of recorded deliveries.");
        var observed = new Dictionary<int, RecordedDelivery>();
        foreach (var delivery in deliveries)
        {
            Require(delivery is not null && delivery.Number > 0 && delivery.Number <= plan.Deliveries.Count,
                "Recorded delivery has an invalid number.");
            var expected = plan.Deliveries[delivery.Number - 1];
            Require(delivery.Actor == expected.Actor && delivery.Key == expected.Key && delivery.Body == expected.Body &&
                observed.TryAdd(delivery.Number, delivery), $"Delivery {delivery.Number} differs from the planned request or repeats a number.");
            Require(delivery.StartedUs >= 0 && delivery.StartedUs <= releaseUs && delivery.EndedUs > delivery.StartedUs &&
                delivery.EndedUs >= releaseUs && delivery.EndedUs <= MaxSafeJsonInteger,
                $"Delivery {delivery.Number} does not span the observed release.");
        }

        return observed;
    }

    /// <summary>Finds the winning committed response for each actor-scoped key and checks the other deliveries.</summary>
    private static Dictionary<Guid, Posting> ValidateAnswers(RecordingScenario plan,
        Dictionary<int, RecordedDelivery> deliveries, Dictionary<string, RecordedAccount> accounts)
    {
        var postings = new Dictionary<Guid, Posting>();
        foreach (var group in plan.Deliveries.GroupBy(delivery => (delivery.Actor, delivery.Key)))
        {
            var matches = group.Select(delivery => deliveries[delivery.Number]).ToArray();
            var intent = group.First().Intent;
            if (intent == RecordingIntent.Overdraft)
            {
                RequireProblem(matches.Single(), "insufficient_funds");
                continue;
            }

            var winners = matches.Where(delivery => delivery is { Status: 201, Replayed: false }).ToArray();
            Require(winners.Length == 1, $"Actor {group.Key.Actor} and key {group.Key.Key} must post exactly once.");
            var winner = winners[0];
            var receipt = ReadAnswer<Receipt>(winner);
            Require(receipt.Id != Guid.Empty && winner.Location == $"/api/v1/transactions/{receipt.Id:D}" &&
                receipt.Kind == "transfer" && receipt.Description == winner.Body.Description &&
                receipt.BusinessDate != default && receipt.CreatedAt != default &&
                receipt.CounterpartyName == accounts[winner.Body.ReceiverCode].Name && receipt.Entry is not null &&
                postings.TryAdd(receipt.Id, new Posting(winner, receipt)),
                $"Delivery {winner.Number} has an invalid or repeated transfer receipt.");

            foreach (var other in matches.Where(delivery => delivery.Number != winner.Number))
            {
                if (intent == RecordingIntent.Conflicting)
                {
                    RequireProblem(other, "idempotency_key_reused");
                }
                else
                {
                    Require(intent == RecordingIntent.Repeated && other.Status == 201 && other.Replayed &&
                        other.Location == winner.Location && other.Answer.ValueKind == JsonValueKind.Object &&
                        other.Answer.GetRawText() == winner.Answer.GetRawText(),
                        $"Delivery {other.Number} must replay the exact original response.");
                }
            }
        }

        Require(postings.Count == plan.Expectations.PostedTransfers, "Incorrect number of committed transfer receipts.");
        return postings;
    }

    /// <summary>Checks the public problem format and absence of a transaction URL on refusals.</summary>
    private static void RequireProblem(RecordedDelivery delivery, string code)
    {
        var problem = ReadAnswer<Problem>(delivery);
        Require(delivery.Status == 422 && !delivery.Replayed && delivery.Location is null &&
            problem.Status == delivery.Status && problem.Code == code && !string.IsNullOrWhiteSpace(problem.RequestId) &&
            !string.IsNullOrWhiteSpace(problem.Type) && !string.IsNullOrWhiteSpace(problem.Title),
            $"Delivery {delivery.Number} must carry the {code} refusal.");
    }

    /// <summary>Accepts only public API fields inside nested raw answers, with no arbitrary metadata.</summary>
    private static T ReadAnswer<T>(RecordedDelivery delivery) where T : class
    {
        Require(delivery.Answer.ValueKind == JsonValueKind.Object, $"Delivery {delivery.Number} is missing its answer.");
        try
        {
            return delivery.Answer.Deserialize<T>(Json) ??
                throw new InvalidDataException($"Delivery {delivery.Number} is missing its answer.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"Delivery {delivery.Number} has an invalid public answer at {error.Path}.", error);
        }
    }

    /// <summary>Checks each observed balance in entry order and ties both postings to the winning receipt.</summary>
    private static void ValidateEntries(RecordedEntry[] entries, int expectedCount, Dictionary<Guid, Posting> postings,
        Dictionary<string, RecordedAccount> accounts)
    {
        Require(entries is not null && entries.Length == expectedCount, "Incorrect number of recorded ledger entries.");
        var balances = accounts.ToDictionary(pair => pair.Key, pair => pair.Value.OpeningCents, StringComparer.Ordinal);
        var parties = new HashSet<(Guid Transaction, string Account)>();
        long previousSequence = 0;

        foreach (var entry in entries)
        {
            Require(entry is not null && entry.Sequence > previousSequence && entry.Sequence <= MaxSafeJsonInteger,
                "Ledger entries must be strictly increasing by sequence.");
            previousSequence = entry.Sequence;
            if (!postings.TryGetValue(entry.TransactionId, out var posting) || entry.Account is null ||
                !balances.TryGetValue(entry.Account, out var before) || !parties.Add((entry.TransactionId, entry.Account)))
            {
                throw new InvalidDataException($"Entry {entry.Sequence} has an unknown transfer or account, or repeats an account in the same transfer.");
            }

            var delivery = posting.Delivery;
            var debit = entry.Account == delivery.Actor;
            Require((debit || entry.Account == delivery.Body.ReceiverCode) &&
                entry.AmountCents == (debit ? -delivery.Body.AmountCents : delivery.Body.AmountCents),
                $"Entry {entry.Sequence} does not match the winning request's participants and amount.");
            Require(before + entry.AmountCents == entry.BalanceAfterCents && entry.BalanceAfterCents >= 0,
                $"Entry {entry.Sequence} does not continue the running balance of {entry.Account}.");
            balances[entry.Account] = entry.BalanceAfterCents;

            if (debit)
            {
                var receiptEntry = posting.Receipt.Entry;
                Require(receiptEntry.Id == entry.Sequence && receiptEntry.AmountCents == entry.AmountCents &&
                    receiptEntry.BalanceAfterCents == entry.BalanceAfterCents,
                    $"Entry {entry.Sequence} differs from the payer's receipt.");
            }
        }

        // Validated entries are limited to the two requested parties of each posting, with no repeated party.
        Require(parties.Count == postings.Count * 2, "Each transfer must have exactly one debit and one credit.");
        // GroupBy preserves first occurrence and source order. Account locks hold through commit, so a
        // later posting for either participant cannot start while the previous posting still has entries to write.
        var lastWriteByAccount = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var transaction in entries.GroupBy(entry => entry.TransactionId))
        {
            var first = transaction.First().Sequence;
            var last = transaction.Last().Sequence;
            foreach (var entry in transaction)
            {
                Require(lastWriteByAccount.GetValueOrDefault(entry.Account) < first,
                    $"Transfer {entry.TransactionId} overlaps another posting on {entry.Account}.");
                lastWriteByAccount[entry.Account] = last;
            }
        }

        foreach (var account in accounts.Values)
        {
            Require(balances[account.Code] == account.FinalCents, $"Incorrect final balance for {account.Code}.");
        }
    }

    /// <summary>Reports invalid evidence as a data error with the identifying context supplied by the caller.</summary>
    private static void Require([DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    /// <summary>Matches the successful transfer fields that the API exposes to the payer.</summary>
    private sealed record Receipt(Guid Id, string Kind, string Description, DateOnly BusinessDate, DateTimeOffset CreatedAt,
        ReceiptEntry Entry, string CounterpartyName);

    /// <summary>Matches the single entry exposed by the API to the current actor.</summary>
    private sealed record ReceiptEntry(long Id, long AmountCents, long BalanceAfterCents);

    /// <summary>Matches the generic public problem format without extension fields that could leak private data.</summary>
    private sealed record Problem(string Type, string Title, int Status, string Code, string RequestId);

    /// <summary>Connects one winning request and receipt to the authoritative ledger entries.</summary>
    private sealed record Posting(RecordedDelivery Delivery, Receipt Receipt);
}
