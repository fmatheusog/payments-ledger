// Runs database preparation or checks with the permissions necessary for each command.
using PaymentsLedger.Database;

switch (args)
{
    case ["migrate"]:
        await Migrator.ApplyAsync(OwnerConnection.Settings().ConnectionString);
        return 0;
    case ["seed"]:
        var count = await DemoSeed.ApplyAsync(OwnerConnection.Settings().ConnectionString,
            AppConnection.Settings().ConnectionString, CancellationToken.None);
        Console.WriteLine($"Opening deposits posted: {count}.");
        return 0;
    case ["verify"]:
        var problems = await LedgerVerifier.FindProblemsAsync(AppConnection.Settings().ConnectionString, CancellationToken.None);
        if (problems.Length == 0)
        {
            Console.WriteLine("Ledger verification passed.");
            return 0;
        }

        foreach (var problem in problems) Console.Error.WriteLine(problem);
        return 1;
    default:
        Console.Error.WriteLine("Usage: dotnet run --project src/Database -- <migrate|seed|verify>");
        return 2;
}
