# Contributing to SqlMigrationGuard

Contributions are very welcome, especially new SQL Server, PostgreSQL and EF Core safety rules (`SMG029+`) and edge-case tests!

## Adding a New Safety Rule

1. Implement `IMigrationRule` in `src/SqlMigrationGuard.Core/Rules/RuleCatalog.cs` (or a dedicated class under `Rules/`).
2. Register your rule in `RuleCatalog.All`.
3. Add a catching case and a safe case to `RuleCoverageTests`, plus positive (hazard detected) and negative (safe pattern + `Down()` + `sqlguard-ignore`) unit tests in `tests/SqlMigrationGuard.Tests/`.
4. Run `dotnet test --configuration Release` to verify all tests pass.

## Good First Rule Ideas
- Detect `NVARCHAR(MAX)` key columns in index definitions
- Resolve table aliases, so `UPDATE b ... FROM #Batch b` is recognised as a temp table
- Detect PostgreSQL inline foreign keys (`ADD COLUMN customer_id int REFERENCES customers (id)`) without an index
- Detect `CREATE INDEX CONCURRENTLY` inside a transaction, which PostgreSQL rejects
