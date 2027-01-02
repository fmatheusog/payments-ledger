// Runs schema upgrades as the database owner before the application starts.
using PaymentsLedger.Database;

if (args is not ["migrate"])
{
    Console.Error.WriteLine("Usage: dotnet run --project src/Database -- migrate");
    return 2;
}

await Migrator.ApplyAsync(OwnerConnection.Settings().ConnectionString);
return 0;
