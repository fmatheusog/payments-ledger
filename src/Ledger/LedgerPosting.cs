using System.Data;
using Dapper;
using Npgsql;

namespace PaymentsLedger.Ledger;

/// <summary>Stages ledger transactions and their entries inside a database transaction owned by the caller.</summary>
public sealed class LedgerPosting(TimeProvider clock)
{
    // These are the exact cents limits used by the database and by the browser's numeric representation.
    private const long MaxCents = 9_007_199_254_740_991;
    private static readonly TimeZoneInfo BusinessZone = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");

    /// <summary>Locks every account, checks the debit and stages a balanced posting without committing.</summary>
    /// <remarks>
    /// The caller must start the transaction at Read Committed, so an account lock that waits
    /// returns the current balance (ADR 0005). A database error is returned to the caller as an
    /// exception, and the caller must roll back the failed transaction.
    /// </remarks>
    public async Task<PostingResult> PostAsync(NpgsqlTransaction transaction, Posting posting, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(posting);
        if (transaction.Connection is not { State: ConnectionState.Open } connection)
        {
            throw new InvalidOperationException("A posting needs an open PostgreSQL transaction.");
        }

        // Work from one snapshot so the caller cannot change the entries between locking and writing.
        var entries = posting.Entries.ToArray();
        var ids = ValidateEntries(entries);
        var locked = await connection.QueryAsync<LockedAccount>(new CommandDefinition("""
            SELECT id, kind, balance FROM ledger.lock_accounts(@Ids)
            """, new { Ids = ids }, transaction, cancellationToken: cancellationToken));
        var accounts = locked.ToDictionary(account => account.Id);

        // Incomplete locking is a refusal even if another requested account also lacks funds.
        foreach (var id in ids)
        {
            if (!accounts.ContainsKey(id)) return new UnknownAccount(id);
        }

        foreach (var entry in entries)
        {
            var account = accounts[entry.AccountId];
            if (account.Kind == "customer" && account.Balance < -entry.Amount)
            {
                return new InsufficientFunds(entry.AccountId);
            }
        }

        // A posting delayed by a lock until after local midnight belongs to the new business day.
        var businessDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), BusinessZone).DateTime);
        var idOfPosting = await connection.QuerySingleAsync<Guid>(new CommandDefinition("""
            INSERT INTO ledger.transactions (kind, entry_count, business_date, external_reference, actor, description)
            VALUES (@Kind, @EntryCount, CAST(@BusinessDate AS date), @ExternalReference, @Actor, @Description)
            RETURNING id
            """, new
        {
            posting.Kind,
            EntryCount = (short)entries.Length,
            BusinessDate = businessDate.ToDateTime(TimeOnly.MinValue),
            posting.ExternalReference,
            posting.Actor,
            posting.Description,
        }, transaction, cancellationToken: cancellationToken));

        // The arrays are paired by position. They contain at most one row per account in this command.
        // PostgreSQL allocates the entry identifiers and applies the balances through the triggers.
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ledger.entries (transaction_id, account_id, amount)
            SELECT @TransactionId, entry.account_id, entry.amount
            FROM unnest(@AccountIds, @Amounts) AS entry(account_id, amount)
            """, new
        {
            TransactionId = idOfPosting,
            AccountIds = ids,
            Amounts = entries.Select(entry => entry.Amount).ToArray(),
        }, transaction, cancellationToken: cancellationToken));

        return new Posted(idOfPosting, businessDate);
    }

    /// <summary>Rejects malformed internal postings before opening any rows for writing.</summary>
    private static Guid[] ValidateEntries(PostingEntry[] entries)
    {
        if (entries.Length is < 2 or > short.MaxValue)
        {
            throw new ArgumentException("A posting needs at least two entries and must fit the database entry count.", nameof(entries));
        }

        var ids = new HashSet<Guid>();
        // Even an intermediate total for thousands of legal entries can exceed a signed 64-bit integer.
        Int128 total = 0;
        foreach (var entry in entries)
        {
            if (!ids.Add(entry.AccountId) || entry.Amount is 0 or < -MaxCents or > MaxCents)
            {
                throw new ArgumentException("A posting needs one nonzero entry per account within the cents range.", nameof(entries));
            }
            total += entry.Amount;
        }

        if (total != 0)
        {
            throw new ArgumentException("A posting must sum to zero.", nameof(entries));
        }

        // Preserve caller order for the paired amount array; PostgreSQL sorts independently for locking.
        return entries.Select(entry => entry.AccountId).ToArray();
    }

    /// <summary>The account fields returned by the database's ordered lock function.</summary>
    private sealed record LockedAccount(Guid Id, string Kind, long Balance);
}
