// Uses in-memory synthetic observations to check that invalid artifacts are rejected.
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaymentsLedger.Workloads;

namespace PaymentsLedger.Unit;

/// <summary>Exercises artifact checks without creating a demo recording or calling the API.</summary>
public sealed class RecordingValidatorTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Accepts_a_well_formed_fixture_where_the_later_conflicting_delivery_wins()
    {
        var token = TestContext.Current.CancellationToken;
        using var stream = new MemoryStream();
        await RecordingValidator.WriteAsync(stream, SyntheticObservation(), token);
        stream.Position = 0;

        var read = await RecordingValidator.ReadAsync(stream, token);

        Assert.Equal(200, read.Deliveries.Length);
        Assert.Equal(320, read.Entries.Length);
        Assert.Equal(180, read.PostingWaiters);
        Assert.Equal(20, read.DuplicateWaiters);
    }

    [Fact]
    public void Rejects_overlapping_postings_that_share_a_locked_account()
    {
        var recording = SyntheticObservation();
        var firstCredit = recording.Entries[1];
        var nextDebit = recording.Entries[2];
        Assert.Equal(recording.Entries[0].Account, nextDebit.Account);
        recording.Entries[1] = nextDebit with { Sequence = firstCredit.Sequence };
        recording.Entries[2] = firstCredit with { Sequence = nextDebit.Sequence };
        // Keep the receipt and per-account histories valid so only the shared lock invariant fails.
        var deliveryIndex = Array.FindIndex(recording.Deliveries,
            delivery => delivery.Location == $"/api/v1/transactions/{nextDebit.TransactionId:D}");
        var delivery = recording.Deliveries[deliveryIndex];
        var answer = JsonNode.Parse(delivery.Answer.GetRawText())!.AsObject();
        answer["entry"]!["id"] = firstCredit.Sequence;
        recording.Deliveries[deliveryIndex] = delivery with { Answer = JsonSerializer.SerializeToElement(answer, WebJson) };

        var error = Assert.Throws<InvalidDataException>(() => RecordingValidator.Validate(recording));
        Assert.Contains("overlaps another posting", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rejects_extra_json_members_in_an_answer()
    {
        var recording = SyntheticObservation();
        var raw = JsonSerializer.Serialize(recording, WebJson);
        var changed = raw.Replace("\"kind\":\"transfer\"", "\"kind\":\"transfer\",\"cookie\":\"test-only\"", StringComparison.Ordinal);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(changed));
        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => RecordingValidator.ReadAsync(stream, TestContext.Current.CancellationToken));

        Assert.Contains("invalid public answer", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("waiters", "lock waits")]
    [InlineData("late request", "observed release")]
    [InlineData("duplicate entry", "by sequence")]
    [InlineData("wrong debit", "participants and amount")]
    [InlineData("wrong balance", "running balance")]
    [InlineData("wrong replay", "exact original response")]
    [InlineData("wrong final balance", "final balance")]
    public void Rejects_inconsistent_observations(string change, string reason)
    {
        var recording = SyntheticObservation();
        switch (change)
        {
            case "waiters":
                recording = recording with { PostingWaiters = 179 };
                break;
            case "late request":
                recording.Deliveries[0] = recording.Deliveries[0] with { StartedUs = recording.GateReleaseStartedUs + 1 };
                break;
            case "duplicate entry":
                recording.Entries[1] = recording.Entries[0];
                break;
            case "wrong debit":
                recording.Entries[0] = recording.Entries[0] with { AmountCents = -1 };
                break;
            case "wrong balance":
                recording.Entries[0] = recording.Entries[0] with { BalanceAfterCents = 1 };
                break;
            case "wrong replay":
                var index = Array.FindIndex(recording.Deliveries, delivery => delivery.Replayed);
                recording.Deliveries[index] = recording.Deliveries[index] with { Answer = JsonSerializer.SerializeToElement(new { wrong = true }) };
                break;
            case "wrong final balance":
                recording.Accounts[0] = recording.Accounts[0] with { FinalCents = 1 };
                break;
        }

        Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => RecordingValidator.Validate(recording)).Message, StringComparison.Ordinal);
    }

    /// <summary>Builds an in-memory test case with a deterministic traversal and arbitrary fixture identifiers.</summary>
    private static TransferRecording SyntheticObservation()
    {
        var plan = RecordingScenario.Create();
        var balances = plan.Accounts.ToDictionary(account => account.Code, account => account.OpeningCents, StringComparer.Ordinal);
        var labels = plan.Accounts.ToDictionary(account => account.Code, account => account.Name, StringComparer.Ordinal);
        var entries = new List<RecordedEntry>();
        var deliveries = new List<RecordedDelivery>();
        foreach (var group in plan.Deliveries.GroupBy(delivery => (delivery.Actor, delivery.Key)))
        {
            var intent = group.First().Intent;
            var winner = intent == RecordingIntent.Conflicting ? group.Last() : group.First();
            if (intent == RecordingIntent.Overdraft)
            {
                deliveries.Add(Refusal(winner, "insufficient_funds"));
                continue;
            }

            var transaction = Guid.NewGuid();
            balances[winner.Actor] -= winner.Body.AmountCents;
            balances[winner.Body.ReceiverCode] += winner.Body.AmountCents;
            var debit = new RecordedEntry(entries.Count + 1, transaction, winner.Actor, -winner.Body.AmountCents, balances[winner.Actor]);
            var credit = new RecordedEntry(entries.Count + 2, transaction, winner.Body.ReceiverCode, winner.Body.AmountCents,
                balances[winner.Body.ReceiverCode]);
            entries.Add(debit);
            entries.Add(credit);
            var answer = JsonSerializer.SerializeToElement(new
            {
                id = transaction,
                kind = "transfer",
                description = winner.Body.Description,
                businessDate = "2026-10-01",
                createdAt = "2026-10-01T00:00:00Z",
                counterpartyName = labels[winner.Body.ReceiverCode],
                entry = new { id = debit.Sequence, debit.AmountCents, debit.BalanceAfterCents },
            }, WebJson);
            var original = new RecordedDelivery(winner.Number, winner.Actor, winner.Key, winner.Body,
                winner.Number, 500 + winner.Number, 201, false, $"/api/v1/transactions/{transaction:D}", answer);
            deliveries.Add(original);
            foreach (var other in group.Where(delivery => delivery.Number != winner.Number))
            {
                deliveries.Add(intent == RecordingIntent.Repeated
                    ? original with { Number = other.Number, StartedUs = other.Number, EndedUs = 500 + other.Number, Replayed = true }
                    : Refusal(other, "idempotency_key_reused"));
            }
        }

        var accounts = plan.Accounts.Select(account =>
            new RecordedAccount(account.Code, account.Name, account.OpeningCents, balances[account.Code])).ToArray();
        return new TransferRecording(1, new string('a', 40), DateTimeOffset.UnixEpoch, 500, 180, 20,
            accounts, deliveries.ToArray(), entries.ToArray());
    }

    /// <summary>Creates the public problem shape for an in-memory refusal fixture.</summary>
    private static RecordedDelivery Refusal(RecordingDelivery delivery, string code) =>
        new(delivery.Number, delivery.Actor, delivery.Key, delivery.Body, delivery.Number, 500 + delivery.Number, 422, false, null,
            JsonSerializer.SerializeToElement(new { type = "about:blank", title = "Unprocessable Content", status = 422, code, requestId = "test" }));
}
