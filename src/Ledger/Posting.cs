namespace PaymentsLedger.Ledger;

/// <summary>One signed change in whole cents for an account in a posting.</summary>
public sealed record PostingEntry(Guid AccountId, long Amount);

/// <summary>The business fields and signed entries supplied by the module requesting a posting.</summary>
public sealed record Posting(string Kind, string Actor, string Description, IReadOnlyList<PostingEntry> Entries,
    string? ExternalReference = null);

/// <summary>The outcomes a caller can handle without treating a refusal as an infrastructure failure.</summary>
public union PostingResult(Posted, InsufficientFunds, UnknownAccount);

/// <summary>The transaction and entries are staged. Their caller still controls the commit.</summary>
public sealed record Posted(Guid TransactionId, DateOnly BusinessDate);

/// <summary>The identified customer account cannot cover its requested debit.</summary>
public sealed record InsufficientFunds(Guid AccountId);

/// <summary>The requested account was absent from the rows the ledger locked.</summary>
public sealed record UnknownAccount(Guid AccountId);
