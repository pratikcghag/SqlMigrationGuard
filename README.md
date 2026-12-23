<!-- mcp-name: io.github.pratikcghag/sqlmigrationguard -->
# SqlMigrationGuard

[![CI](https://github.com/pratikcghag/SqlMigrationGuard/actions/workflows/ci.yml/badge.svg)](https://github.com/pratikcghag/SqlMigrationGuard/actions/workflows/ci.yml)
[![NuGet CLI](https://img.shields.io/nuget/v/SqlMigrationGuard.svg?label=NuGet%20CLI)](https://www.nuget.org/packages/SqlMigrationGuard)
[![NuGet Analyzer](https://img.shields.io/nuget/v/SqlMigrationGuard.Analyzers.svg?label=Roslyn%20Analyzer)](https://www.nuget.org/packages/SqlMigrationGuard.Analyzers)
[![NuGet Core SDK](https://img.shields.io/nuget/v/SqlMigrationGuard.Core.svg?label=Core%20SDK)](https://www.nuget.org/packages/SqlMigrationGuard.Core)
[![NuGet Downloads](https://img.shields.io/nuget/dt/SqlMigrationGuard.svg)](https://www.nuget.org/packages/SqlMigrationGuard)
[![.NET 8 | 9 | 10+](https://img.shields.io/badge/.NET-8%20%7C%209%20%7C%2010%2B-512BD4)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-22c55e.svg)](LICENSE)

**Catch EF Core and SQL migrations that lock production tables, narrow columns, or break zero-downtime deployments, before they merge.**

No live database connection. No connection strings in CI. C# is parsed with **Roslyn** and T-SQL with **Microsoft ScriptDom**, so comments, strings, C# 11 raw literals, and EF Core `--idempotent` bundles are read accurately.

[**Interactive Rule Docs & Playground**](https://pratikcghag.github.io/SqlMigrationGuard/) · [**NuGet CLI (`SqlMigrationGuard`)**](https://www.nuget.org/packages/SqlMigrationGuard) · [**Roslyn Analyzer (`SqlMigrationGuard.Analyzers`)**](https://www.nuget.org/packages/SqlMigrationGuard.Analyzers) · [**Core SDK (`SqlMigrationGuard.Core`)**](https://www.nuget.org/packages/SqlMigrationGuard.Core) · [**GitHub Action**](https://github.com/marketplace/actions/sqlmigrationguard) · [**`llms.txt`**](https://pratikcghag.github.io/SqlMigrationGuard/llms.txt)

![SqlMigrationGuard Demo](docs/demo.gif)

---

## Why Teams Use This

A migration that passes local testing on 50 rows can trigger a multi-minute `Sch-M` / `ACCESS EXCLUSIVE` outage on a 50M-row production table:

```csharp
// Looks harmless in code review, breaks production on deploy:
protected override void Up(MigrationBuilder migrationBuilder)
{
    // 1. Breaks active blue/green pods still reading LegacyStatus (SMG002 — Sch-M + 500 errors)
    migrationBuilder.DropColumn(name: "LegacyStatus", table: "Orders");

    // 2. Fails or locks populated tables without a default + batched backfill (SMG004)
    migrationBuilder.AddColumn<string>(name: "TenantCode", table: "Orders", nullable: false);

    // 3. Blocks concurrent writes during offline index build (SMG005 — Shared / Sch-M lock)
    migrationBuilder.Sql("CREATE INDEX IX_Orders_CreatedAt ON dbo.Orders (CreatedAtUtc);");
}
```

**SqlMigrationGuard** flags all 3 hazards automatically in your **IDE**, in **GitHub Actions** or **Azure DevOps Pipelines**, or inside your **AI coding agent**, surfaces the exact **database lock impact**, and generates the **Expand-Backfill-Contract** zero-downtime SQL plan to ship the change safely.

---

## Checked on Real Projects

Version 4.1.0 was run over 3,008 migration files from 18 open-source .NET projects, including Bitwarden, Jellyfin, ABP and eShop. The first run raised 7,519 warnings, and more than half were false alarms: it compared migrations for different databases with each other, and it treated SQL inside stored procedures as if the migration ran it. Those are fixed, and the same files now raise 3,024.

80 of the remaining warnings were then picked at random and read next to the code. 79 were right. The other was a PostgreSQL warning on a SQL Server script, which `--dialect sqlserver` avoids.

One of the findings is a foreign key without an index in BTCPay Server's setup script. The project later [added that index](https://github.com/btcpayserver/btcpayserver/commit/bfddac82591a127ce486e1eb569df6433b795c7f) because deleting a webhook could time out.

A warning is a prompt to check, not proof of a bug. The [method, projects and commits](https://github.com/pratikcghag/SqlMigrationGuard/blob/main/docs/real-projects.md) are listed so you can repeat it.

---

## Pick Your Setup (30 Seconds)

### 1. In Your IDE & `dotnet build` (Roslyn Analyzer + Lightbulb CodeFix)
Get real-time red/yellow squiggles in **Visual Studio, Rider, and VS Code** the moment `dotnet ef migrations add` scaffolds a risky migration, plus a `Ctrl+.` CodeFix to insert reviewed `// sqlguard-ignore` suppressions:

```bash
dotnet add package SqlMigrationGuard.Analyzers
```

The analyzer covers **22 of the 30 rules** directly in C# and embedded `migrationBuilder.Sql(...)` calls (`SMG009`, `SMG011`, `SMG013`, `SMG014`, `SMG016`, `SMG023`, `SMG028`, and `SMG030` run in the CLI, CI gates, Core SDK, and MCP server).

### 2. From the Terminal (`.NET` Global CLI & `--idempotent` SQL Bundles)
```bash
dotnet tool install -g SqlMigrationGuard

# Scan EF Core C# migrations, raw .sql scripts, or bundled `dotnet ef migrations script --idempotent` files:
sqlguard scan ./Migrations

# Scan ONLY migrations changed in your current branch/PR:
sqlguard scan . --diff-base origin/main

# Generate interactive HTML risk report or zero-downtime Expand-Contract SQL plans:
sqlguard scan ./deploy.sql --format html -o migration-report.html
sqlguard plan ./Migrations
```
> **EF Core `--idempotent` Script Attribution:** When scanning `dotnet ef migrations script --idempotent` artifacts (SQL Server `IF NOT EXISTS (... __EFMigrationsHistory ...)` or PostgreSQL `DO $EF$ ... $EF$;`), findings automatically pinpoint the exact `MigrationId` inside a 10,000-line `deploy.sql`.

### 3. In GitHub Actions (Sticky PR Comment + Code Scanning SARIF)
Updates **one sticky PR comment in-place** across commits (no comment spam) with DB Lock-Impact badges and a collapsible Expand-Contract fix plan:

```yaml
- uses: pratikcghag/SqlMigrationGuard@v4
  with:
    path: .
    diff-base: origin/${{ github.base_ref }}
    engine-edition: azure-sql
    comment-on-pr: 'true'
    upload-sarif: 'true'
```
*(Or run `sqlguard init --dialect sqlserver --github-action` to scaffold `.sqlguard.json` and `.github/workflows/sqlguard.yml` in one command.)*

### 4. In Azure DevOps Pipelines (`--format azdo`)
Emits native `##vso[task.logissue type=error|warning;sourcepath=...;linenumber=...;code=SMGxxx]` annotations directly on Azure Repos Pull Requests and pipeline summaries:

```yaml
- script: |
    dotnet tool update -g SqlMigrationGuard
    export PATH="$PATH:$HOME/.dotnet/tools"
    sqlguard scan . --diff-base origin/$(System.PullRequest.TargetBranchName) --format azdo --fail-on error
  displayName: 'Run SqlMigrationGuard Safety Gate'
```
*(Or run `sqlguard init --dialect sqlserver --azure-pipelines` to scaffold `azure-pipelines.sqlguard.yml`.)*

### 5. Inside AI Coding Agents (Claude Code, Cursor, VS Code Copilot)
`sqlguard mcp` runs a local JSON-RPC 2.0 `stdio` Model Context Protocol server (`io.github.pratikcghag/sqlmigrationguard` on the Official MCP Registry) with zero credentials or network calls:

```json
{
  "mcpServers": {
    "sql-migration-guard": {
      "command": "sqlguard",
      "args": ["mcp"]
    }
  }
}
```

<details>
<summary><strong>7 MCP Tools Available to AI Agents</strong></summary>

| MCP Tool | Purpose | Required Args |
| :--- | :--- | :--- |
| `scan_migration_path` | Scan a migration file, `--idempotent` bundle, or directory (honors `.sqlguard.json` & `.sqlguard.baseline.json`) | `path` |
| `scan_git_diff` | Scan only added/modified migrations compared against a git ref (`origin/main`) | *(optional `repoPath`, `diffBase`)* |
| `analyze_migration_snippet` | Statically analyze an EF Core C# or raw SQL snippet in memory | `code` *(optional `kind`, `dialect`, `engineEdition`, `protectedTables`)* |
| `plan_safe_migration` | Generate step-by-step Expand-Backfill-Contract remediation SQL for a snippet | `code` |
| `create_migration_baseline` | Fingerprint existing legacy hazards into `.sqlguard.baseline.json` | `path` |
| `explain_rule` | Return full documentation, DB lock impact, and Expand-Contract phases for `SMG001`–`SMG030` | `ruleId` |
| `list_safety_rules` | Return all 30 rules with severities, dialects, and DB lock impact | *(none)* |

</details>

### 6. Embed in Custom `.NET` Tooling (`SqlMigrationGuard.Core`)
Build migration checks directly into IDE extensions, internal deployment portals, or custom test suites:

```bash
dotnet add package SqlMigrationGuard.Core
```
```csharp
using SqlMigrationGuard.Core.Analyzers;
using SqlMigrationGuard.Core.Models;

var analyzer = new MigrationAnalyzer();
var findings = analyzer.AnalyzeContent("20261222_Init.cs", csharpSource, MigrationFileKind.EfCoreMigration);
```

---

## Already Have 200+ Legacy Migrations? (10-Second Onboarding)

Don't rewrite 5 years of historical migrations that already ran in production. Baseline them once:

```bash
sqlguard baseline ./Migrations
```

This creates `.sqlguard.baseline.json` with SHA-256 fingerprints of existing historical findings. Commit it to Git:
- **Day-1 CI goes green immediately** (existing migrations are baselined).
- **Every new or modified migration** is strictly checked against all 30 rules.

---

## Configuration (`.sqlguard.json`)

Optional, and auto-discovered from your repo root (with full JSON Schema autocomplete in VS Code, Visual Studio, and Rider):

```json
{
  "$schema": "https://pratikcghag.github.io/SqlMigrationGuard/schema.json",
  "dialect": "sqlserver",
  "engineEdition": "azure-sql",
  "protectedTables": ["Orders", "LedgerEntries", "Users"],
  "excludePaths": ["Migrations/Archive", "TestData"],
  "rules": {
    "SMG005": "error",
    "SMG013": "off"
  }
}
```

- **`engineEdition`:** `"azure-sql"`, `"sqlserver-enterprise"`, `"sqlserver-standard"` (automatically avoids recommending `WITH (ONLINE = ON)` on Standard Edition for `SMG005` and `SMG027`), or `"postgresql-16"`.
- **`protectedTables`:** Automatically escalates `Warning` / `Info` hazards (`ALTER COLUMN`, unindexed FKs, column narrowing) to blocking `Error`s on high-traffic core tables.
- **Inline & file suppressions:** Annotate reviewed exceptions directly in C# or SQL:
  ```csharp
  // sqlguard-ignore: SMG002 -- column unreferenced since release v2.4
  migrationBuilder.DropColumn(name: "LegacyCode", table: "Orders");
  ```
  ```sql
  -- sqlguard-ignore SMG005: scheduled maintenance window
  CREATE INDEX IX_Invoices_IssuedAt ON dbo.Invoices (IssuedAtUtc);
  ```

---

## All 30 Safety Rules & Database Lock Impact

Interactive filter, playground & Expand-Contract guides: **[pratikcghag.github.io/SqlMigrationGuard](https://pratikcghag.github.io/SqlMigrationGuard/)**

| Rule | Default | Dialect | DB Lock / Production Impact | Hazard Detected |
| :--- | :--- | :--- | :--- | :--- |
| `SMG001` | **Error** | All | `Sch-M` / `ACCESS EXCLUSIVE` | Destructive `DROP TABLE` / `DropTable(...)` in forward migration |
| `SMG002` | **Error** | All | `Sch-M` / `ACCESS EXCLUSIVE` | Destructive `DROP COLUMN` / `DropColumn(...)` breaking rolling deploys |
| `SMG003` | **Error** | All | `Sch-M` / `ACCESS EXCLUSIVE` | `TRUNCATE TABLE` in migration script or `migrationBuilder.Sql(...)` |
| `SMG004` | **Error** | All | `Sch-M` / `ACCESS EXCLUSIVE` | Non-nullable column added without `defaultValue` / `DEFAULT` *(skips new tables)* |
| `SMG005` | **Warning** | SQL Server | `Shared (S)` / `Sch-M` | `CREATE INDEX` without `WITH (ONLINE = ON)` *(edition-aware)* |
| `SMG006` | **Warning** | All | `Sch-M` / `ACCESS EXCLUSIVE` | `ALTER COLUMN` / `AlterColumn<...>` lock & table-rebuild hazard *(skips metadata-only changes)* |
| `SMG007` | **Warning** | All | Table-Scan Lock Escalation | Foreign key added without a matching index *(cross-migration timeline aware)* |
| `SMG008` | **Warning** | All | `Sch-M` & Rolling-Deploy Crash | In-place `RenameTable` / `RenameColumn` / `sp_rename` |
| `SMG009` | **Warning** | PostgreSQL | `SHARE` (blocks writes) | PostgreSQL `CREATE INDEX` without `CONCURRENTLY` |
| `SMG010` | **Error** | All | Exclusive `(X)` + Log Exhaustion | Unbounded `UPDATE` or `DELETE` without a `WHERE` clause |
| `SMG011` | **Warning** | SQL Server | `Sch-M` Validation Scan | `ALTER TABLE ADD CONSTRAINT` without `WITH NOCHECK` |
| `SMG012` | **Warning** | SQL Server | Opaque Runtime Lock Surface | Dynamic SQL (`sp_executesql` / `EXEC(...)`) hiding schema mutations |
| `SMG013` | **Info** | SQL Server | Orphaned Transaction Lock Leak | Multi-statement transactional T-SQL script missing `SET XACT_ABORT ON` |
| `SMG014` | **Info** | SQL Server | `Sch-M` Wait Queue Convoy | Transactional DDL script missing `SET LOCK_TIMEOUT` guard |
| `SMG015` | **Warning** | All | `Sch-M` / `ACCESS EXCLUSIVE` | `DROP INDEX` / `DropIndex(...)` without `ONLINE = ON` / `CONCURRENTLY` |
| `SMG016` | **Warning** | All | Row/Page -> Table `(X)` Escalation | Unbatched `UPDATE` / `DELETE` backfill without `TOP` / batch limit |
| `SMG017` | **Info** | All | LOB Off-Row & Memory Grant | Unbounded `NVARCHAR(MAX)` / `VARCHAR(MAX)` column added |
| `SMG018` | **Warning** | All | Schema-Drift View Corruption | `SELECT *` inside `CREATE VIEW` or `INSERT ... SELECT` |
| `SMG019` | **Warning** | All | Permanent Write Amplification | Duplicate / redundant index on same table and columns across migrations |
| `SMG020` | **Warning** | All | Heap Contention & CDC Block | `CREATE TABLE` missing `PRIMARY KEY` |
| `SMG021` | **Warning** | All | `Sch-M` / `ACCESS EXCLUSIVE` | Column length narrowing or numeric precision/width reduction (`AlterColumn` / `ALTER COLUMN`) |
| `SMG022` | **Warning** | SQL Server | B-Tree Page-Split Contention | Clustered `PRIMARY KEY` or index on random `UNIQUEIDENTIFIER` without `NEWSEQUENTIALID()` |
| `SMG023` | **Warning** | PostgreSQL | `ACCESS EXCLUSIVE` Table Scan | PostgreSQL `SET NOT NULL` without pre-validated `CHECK (...) NOT VALID` constraint |
| `SMG024` | **Error** | SQL Server | Untrusted Constraint (`is_not_trusted`) | `NOCHECK CONSTRAINT` or `DISABLE TRIGGER` left disabled or re-enabled without `WITH CHECK` |
| `SMG025` | **Warning** | SQL Server | `Sch-M` Full Page Rewrite | `NOT NULL` column added with non-deterministic default (`NEWID()`, `RAND()`) on existing table |
| `SMG026` | **Warning** | All | `Sch-M` & Rolling-Deploy Crash | Destructive `DROP VIEW` / `DROP PROCEDURE` / `DROP FUNCTION` without replacement |
| `SMG027` | **Warning** | SQL Server | `Shared (S)` / `Sch-M` | `ALTER INDEX ... REBUILD` without `WITH (ONLINE = ON)` *(edition-aware)* |
| `SMG028` | **Warning** | PostgreSQL | `ACCESS EXCLUSIVE` Full Rewrite | PostgreSQL `VACUUM FULL` or `CLUSTER` inside migration |
| `SMG029` | **Warning** | All | Cross-Table `(X)` Lock Escalation | Foreign key with `ON DELETE CASCADE` (`ReferentialAction.Cascade`) added to existing table |
| `SMG030` | **Warning** | PostgreSQL | `ACCESS EXCLUSIVE` (blocks reads) | PostgreSQL `REFRESH MATERIALIZED VIEW` or `REINDEX` without `CONCURRENTLY` |

---

## How It Reads Your SQL

| Input | Parsed with |
| :--- | :--- |
| EF Core C# migrations | Roslyn syntax tree (`Up()` only; resolves raw string literals, `const` strings, and `nameof`) |
| T-SQL, in `.sql` files, `--idempotent` bundles, or `migrationBuilder.Sql(...)` | Microsoft ScriptDom (`TSql160Parser`) + `__EFMigrationsHistory` block tracker |
| PostgreSQL syntax (`ADD COLUMN`, `CONCURRENTLY`, `DO $EF$ ... $EF$;`, `VACUUM FULL`, `REFRESH MATERIALIZED VIEW`, `REINDEX`, `::` casts) | Built-in tokenizer and statement scanner (unwraps `DO $tag$` blocks with exact file line numbers) |

Routine definitions (`CREATE PROCEDURE`, `CREATE FUNCTION`, `CREATE TRIGGER`) are isolated unless executed in the same script, and session-private `#temp` / `CREATE TEMP TABLE` operations are excluded automatically. SQL assembled dynamically at runtime from variables cannot be checked statically (and is flagged by `SMG012`).

Found a miss or a false alarm? Please [open an issue](https://github.com/pratikcghag/SqlMigrationGuard/issues) with the SQL.

---

## CLI Reference

```text
sqlguard scan <path>       [--diff-base <git-ref>] [--config <file>] [--baseline <file> | --no-baseline]
                           [--dialect all|sqlserver|postgresql] [--engine <edition>]
                           [--format text|json|markdown|pr-comment|sarif|html|azdo] [--fail-on error|warning|none] [-o <file>]
sqlguard baseline <path>   [-o .sqlguard.baseline.json] [--config <file>] [--dialect <d>] [--engine <e>]
sqlguard plan <path>       [--diff-base <git-ref>] [--format markdown|json]
sqlguard init              [--dialect all|sqlserver|postgresql] [--engine <edition>] [--github-action] [--azure-pipelines] [--force]
sqlguard rules             Print all 30 rules with severities, DB lock impact, and remediation guidance
sqlguard mcp               Start JSON-RPC 2.0 stdio Model Context Protocol server
```

## Contributing & License

Contributions for new rules and dialect checks are welcome, see [CONTRIBUTING.md](CONTRIBUTING.md). Licensed under the [MIT License](LICENSE).
