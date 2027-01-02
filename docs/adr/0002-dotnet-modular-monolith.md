# 0002: .NET 11 and a modular monolith

**Status:** Proposed

## Context

The project needs a .NET version and a structure. On January 2, 2027, Microsoft supports two versions:

| Version | Type | Released | End of support |
|---|---|---|---|
| .NET 10 | Long term (LTS) | November 11, 2025 | November 14, 2028 |
| .NET 11 | Standard term (STS) | November 10, 2026 | November 14, 2028 |

The type has a different name, but the support ends on the same day.

The system moves money in one database transaction. Any split into services would put the two sides of a transfer, or the key and the money, in different transactions.

## Decision

**Version.** .NET 11 with C# 15. The equal support is the reason: the older version would not last longer. Union types are a bonus. They describe the result of an operation exactly, such as "posted or insufficient funds", and the build fails when a result is not handled.

**Structure.** One process with three modules, each one a project: Ledger, Wallet and Reconciliation. Api puts them together, and Database has the migrations. Project references are the boundary, because the compiler enforces them ([diagram](../architecture.md#boundaries-between-modules)).

**API.** Minimal APIs, without controllers and without a mediator. An endpoint validates, calls one method of a module and turns the result into a response.

**Interfaces.** Only where a module has to call something it cannot reference. Today there is one case: the Ledger delivers events to a consumer that lives in the Wallet.

**Web.** React, TypeScript, Vite and Tailwind CSS. In the local system, ASP.NET Core serves the built files. The TypeScript types are generated from the OpenAPI document of the build, and CI fails if the committed file is outdated.

**Tests.** xUnit v3 with its own assertions, no mocks of the database, and the PostgreSQL of Docker Compose. Each group of tests copies a migrated template database, so the groups do not affect each other. The concurrency group runs alone, because its 50 clients together with the other groups could pass the limit of 100 connections of PostgreSQL.

**Dependencies.** Versions are in one file, with lock files for NuGet and pnpm. Packages with known vulnerabilities fail the build.

## Alternatives

- **.NET 10:** the usual choice of companies because of the LTS name, and one year more mature. Going back has a known cost: change the target, use the packages of version 10 and replace the unions with a small class hierarchy.
- **Microservices:** would show distributed transactions, but would create the problem in order to solve it. This domain has one database and one team.
- **Layers such as Domain, Application and Infrastructure:** common in .NET. Here the rules live in a few SQL statements and the database, so the layers would be mostly interfaces with one implementation.
- **One project with folders:** simpler, but nothing stops Reconciliation from writing entries by itself.
- **Testcontainers:** starts the database from the test itself, with no previous command. It would be a second definition of the same container, and needs the Docker API exposed when Docker runs on WSL and the tests on Windows.
- **Blazor:** one language for everything. React was chosen because it is the front-end stack of the author.

## Consequences

- Whoever runs the tests starts the database first. The command is in the README and in CI.
- The project will have to move to another version before November 2028.
- If a module ever had to become a service, the Ledger has one entry point, but the shared transaction would have to be redesigned.

## References

- [.NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)
- [Union types in C# 15](https://learn.microsoft.com/dotnet/csharp/language-reference/builtin-types/union)
- [OpenAPI document at build time](https://learn.microsoft.com/aspnet/core/fundamentals/openapi/aspnetcore-openapi)
