// Reads older committed entries without a transaction spanning multiple page requests.
using System.Globalization;
using Npgsql;

namespace PaymentsLedger.Wallet;

/// <summary>Pages the customer's stored journal history using the entry ID as its exclusive cursor.</summary>
public sealed class WalletStatements(NpgsqlDataSource dataSource)
{
    private const int PageSize = 20;

    /// <summary>Returns up to one page and uses the last delivered row to resume when another page exists.</summary>
    public async Task<CustomerStatementPage> ListAsync(Guid accountId, long? before, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var rows = await CustomerTransactionRead.ListAsync(connection, accountId, before, PageSize + 1, cancellationToken);
        if (rows.Length <= PageSize) return new CustomerStatementPage(rows, null);

        var items = rows[..PageSize];
        return new CustomerStatementPage(items, items[^1].Entry.Id.ToString(CultureInfo.InvariantCulture));
    }
}

/// <summary>Returns an immutable slice of one customer's history with a decimal continuation token.</summary>
public sealed record CustomerStatementPage(CustomerTransaction[] Items, string? NextCursor);
