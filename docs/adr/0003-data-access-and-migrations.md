# 0003: SQL with Dapper, and migrations in SQL files

**Status:** Accepted

## Context

The important operations here are an ordered row lock, insertions and a commit. The guarantees use triggers, functions, grants and constraints. All of them are SQL, and a reviewer should be able to read exactly what runs.

## Decision

- **PostgreSQL 18**, supported until November 2030.
- **Npgsql** as the driver and **Dapper** to turn rows into records. SQL is written in C# raw strings, next to the method that uses it. Values are always parameters.
- Each operation receives the open transaction. No hidden connection is shared between calls.
- **DbUp** runs numbered `.sql` files, one database transaction per file, and records what was already applied. Its variable replacement is turned off, because it uses the same `$` as the functions of PostgreSQL.
- Migrations only go forward, and a file is never edited after the merge.
- Two roles, created by a script before the migrations: `ledger_owner` owns the schemas and runs migrations; `ledger_app` is the only role of the running system and cannot change the structure.

## Alternatives

- **EF Core for everything:** the usual choice in .NET, and a good one for editing entities. Here nothing is edited. The main benefit, following changes in objects to save them later, would have no use. Row locks are possible with `FromSql`, but [not in LINQ](https://github.com/dotnet/efcore/issues/26042), and the migrations would be mostly raw SQL inside C#.
- **EF Core for reading and SQL for posting:** two ways to reach the same data, and two models to keep equal, for a small number of queries.
- **Npgsql alone:** one dependency less, and many lines that copy columns to properties.
- **SQL Server:** the database of the author's professional experience. `UPDLOCK` would do the same as the row lock here. The difference is the zero sum: its triggers run after each statement, and there is no check at commit. The rule would depend on sending all the entries in one statement, or on a procedure as the only way to post. It also asks for more memory from whoever tries the project.
- **PostgreSQL 19:** released in November 2026. Nothing in it is needed here, and version 18 already has seven rounds of fixes.

## Consequences

- The compiler does not check the SQL. Every query has a test with the real database.
- Renaming a column means looking for it in text.
- DbUp was built for Npgsql 10. It was tried with Npgsql 11 and .NET 11 before this record, and worked. If a future version breaks, the SQL files stay and a runner of a few lines replaces it.
