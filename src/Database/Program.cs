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
    default:
        Console.Error.WriteLine("Usage: dotnet run --project src/Database -- <migrate|seed>");
        return 2;
}
