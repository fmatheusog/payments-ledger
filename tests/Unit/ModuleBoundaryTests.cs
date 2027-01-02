using System.Xml.Linq;

namespace PaymentsLedger.Unit;

/// <summary>
/// Keeps the boundaries between the modules (ADR 0002).
///
/// The compiler refuses the use of a project that is not referenced. But adding the
/// reference takes one line, and then everything compiles. This test makes that line fail,
/// so that crossing a boundary is a decision, and not an accident.
/// </summary>
public sealed class ModuleBoundaryTests
{
    /// <summary>What each project may reference, from the diagram in docs/architecture.md.</summary>
    private static readonly Dictionary<string, string[]> Allowed = new()
    {
        ["Api"] = ["Ledger", "Reconciliation", "Wallet"],
        ["Database"] = ["Ledger"],
        ["Ledger"] = [],
        ["Reconciliation"] = ["Ledger"],
        ["Wallet"] = ["Ledger"],
    };

    // A project that is not in the list also fails: its boundary has to be decided first.
    [Fact]
    public void Projects_reference_only_what_the_architecture_allows()
    {
        var projects = Directory.GetFiles(Path.Combine(RepositoryRoot(), "src"), "*.csproj", SearchOption.AllDirectories);
        Assert.NotEmpty(projects);

        var forbidden =
            from project in projects
            let name = Path.GetFileNameWithoutExtension(project)
            from reference in XDocument.Load(project).Descendants("ProjectReference")
                // Visual Studio writes the path with the separator of Windows, and CI runs on Linux.
            let target = Path.GetFileNameWithoutExtension(((string)reference.Attribute("Include")!).Replace('\\', '/'))
            where !Allowed.GetValueOrDefault(name, []).Contains(target)
            select $"{name} -> {target}";

        Assert.Empty(forbidden);
        Assert.Empty(projects.Select(Path.GetFileNameWithoutExtension).Except(Allowed.Keys));
    }

    /// <summary>Finds the repository from the folder of the compiled test, which changes with the build.</summary>
    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "payments-ledger.slnx")))
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("The tests have to run from inside the repository.");
    }
}
