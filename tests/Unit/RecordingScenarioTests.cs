// Ensures the recording plan produces a repeatable workload and leaves the order of commits to PostgreSQL.
using PaymentsLedger.Workloads;

namespace PaymentsLedger.Unit;

/// <summary>Checks only the proposed requests and their invariants, without claiming observed outcomes.</summary>
public sealed class RecordingScenarioTests
{
    [Fact]
    public void The_scenario_has_two_hundred_deterministic_deliveries_for_ten_fictional_accounts()
    {
        var plan = RecordingScenario.Create();
        var repeatedCreation = RecordingScenario.Create();

        Assert.Equal(plan.Accounts.ToArray(), repeatedCreation.Accounts.ToArray());
        Assert.Equal(plan.Deliveries.ToArray(), repeatedCreation.Deliveries.ToArray());
        Assert.Equal(10, plan.Accounts.Count);
        var codes = plan.Accounts.Select(account => account.Code).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(10, codes.Count);
        Assert.Equal(2, plan.Accounts.Count(account => account.RequiresSeed));
        Assert.Equal(Enumerable.Range(1, 200), plan.Deliveries.Select(delivery => delivery.Number));
        Assert.All(plan.Accounts, account => Assert.Equal(20, plan.Deliveries.Count(delivery => delivery.Actor == account.Code)));

        // Invalid requests would test payload validation instead of concurrency or insufficient funds.
        Assert.All(plan.Deliveries, delivery =>
        {
            Assert.Contains(delivery.Actor, codes);
            Assert.Contains(delivery.Body.ReceiverCode, codes);
            Assert.NotEqual(delivery.Actor, delivery.Body.ReceiverCode);
            Assert.InRange(delivery.Body.ReceiverCode.Length, 1, 64);
            Assert.InRange(delivery.Key.Length, 1, 64);
            Assert.Matches("^[a-z0-9-]+$", delivery.Key);
            Assert.InRange(delivery.Body.Description.Length, 1, 200);
            Assert.DoesNotContain('\0', delivery.Body.Description);
            Assert.InRange(delivery.Body.AmountCents, 1L, 100_000_000L);
        });
    }

    [Fact]
    public void Each_account_repeats_one_body_and_disputes_another_key()
    {
        var plan = RecordingScenario.Create();

        foreach (var actor in plan.Accounts)
        {
            var deliveries = plan.Deliveries.Where(delivery => delivery.Actor == actor.Code).ToArray();
            var keys = deliveries.GroupBy(delivery => delivery.Key, StringComparer.Ordinal).ToArray();
            Assert.Equal(18, keys.Length);

            var repeated = Assert.Single(keys, group => group.First().Intent == RecordingIntent.Repeated).ToArray();
            Assert.Equal(2, repeated.Length);
            Assert.All(repeated, delivery => Assert.Equal(RecordingIntent.Repeated, delivery.Intent));
            Assert.Equal(repeated[0].Body, repeated[1].Body);

            var conflicting = Assert.Single(keys, group => group.First().Intent == RecordingIntent.Conflicting).ToArray();
            Assert.Equal(2, conflicting.Length);
            Assert.All(conflicting, delivery => Assert.Equal(RecordingIntent.Conflicting, delivery.Intent));
            Assert.NotEqual(conflicting[0].Body.AmountCents, conflicting[1].Body.AmountCents);
            Assert.Equal(conflicting[0].Body with { AmountCents = conflicting[1].Body.AmountCents }, conflicting[1].Body);

            Assert.Equal(14, keys.Count(group => group.Count() == 1 && group.Single().Intent == RecordingIntent.Regular));
            Assert.Equal(2, keys.Count(group => group.Count() == 1 && group.Single().Intent == RecordingIntent.Overdraft));
        }
    }

    [Fact]
    public void Posting_expectations_do_not_depend_on_winners_or_arrival_order()
    {
        var plan = RecordingScenario.Create();
        var totalOpeningCents = plan.Accounts.Sum(account => account.OpeningCents);

        foreach (var actor in plan.Accounts)
        {
            // Budget every funded key at its largest possible debit, ignoring any incoming credits.
            var worstDebit = plan.Deliveries
                .Where(delivery => delivery.Actor == actor.Code && delivery.Intent != RecordingIntent.Overdraft)
                .GroupBy(delivery => delivery.Key, StringComparer.Ordinal)
                .Sum(group => group.Max(delivery => delivery.Body.AmountCents));
            Assert.True(worstDebit <= actor.OpeningCents, $"{actor.Code} must fund every possible winning request.");
        }

        var overdrafts = plan.Deliveries.Where(delivery => delivery.Intent == RecordingIntent.Overdraft).ToArray();
        Assert.All(overdrafts, delivery => Assert.True(delivery.Body.AmountCents > totalOpeningCents));
        var fundedKeys = plan.Deliveries
            .Where(delivery => delivery.Intent != RecordingIntent.Overdraft)
            .GroupBy(delivery => (delivery.Actor, delivery.Key))
            .ToArray();
        Assert.Equal(160, plan.Expectations.PostedTransfers);
        Assert.Equal(fundedKeys.Length, plan.Expectations.PostedTransfers);
        Assert.Equal(320, plan.Expectations.TransferEntries);
        Assert.Equal(2 * fundedKeys.Length, plan.Expectations.TransferEntries);
        Assert.Equal(10, plan.Expectations.Replays);
        Assert.Equal(fundedKeys.Count(group => group.First().Intent == RecordingIntent.Repeated), plan.Expectations.Replays);
        Assert.Equal(10, plan.Expectations.KeyConflicts);
        Assert.Equal(fundedKeys.Count(group => group.First().Intent == RecordingIntent.Conflicting), plan.Expectations.KeyConflicts);
        Assert.Equal(20, plan.Expectations.InsufficientFunds);
        Assert.Equal(overdrafts.Length, plan.Expectations.InsufficientFunds);
    }
}
