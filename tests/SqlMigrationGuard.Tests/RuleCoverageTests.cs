using SqlMigrationGuard.Core.Analyzers;
using SqlMigrationGuard.Core.Configuration;
using SqlMigrationGuard.Core.Models;

namespace SqlMigrationGuard.Tests;

/// <summary>
/// Every rule must catch its hazard and stay quiet on the closest safe equivalent.
/// </summary>
public sealed class RuleCoverageTests
{
    [Theory]
    [InlineData("SMG001", "DROP TABLE dbo.Users;")]
    [InlineData("SMG002", "ALTER TABLE dbo.Users DROP COLUMN Legacy;")]
    [InlineData("SMG003", "TRUNCATE TABLE dbo.AuditLogs;")]
    [InlineData("SMG004", "ALTER TABLE dbo.Orders ADD TenantId INT NOT NULL;")]
    [InlineData("SMG005", "CREATE INDEX IX_Orders_Code ON dbo.Orders (Code);")]
    [InlineData("SMG006", "ALTER TABLE dbo.Orders ALTER COLUMN Total DECIMAL(18, 4) NOT NULL;")]
    [InlineData("SMG007", "ALTER TABLE dbo.Orders ADD CONSTRAINT FK_O_C FOREIGN KEY (CustomerId) REFERENCES dbo.Customers (Id);")]
    [InlineData("SMG008", "EXEC sp_rename 'dbo.Orders.Code', 'OrderCode', 'COLUMN';")]
    [InlineData("SMG010", "UPDATE dbo.Orders SET Status = 1;")]
    [InlineData("SMG010", "DELETE FROM dbo.Orders;")]
    [InlineData("SMG011", "ALTER TABLE dbo.Orders ADD CONSTRAINT CK_Total CHECK (Total >= 0);")]
    [InlineData("SMG012", "EXEC (@sql);")]
    [InlineData("SMG012", "EXEC sp_executesql @sql;")]
    [InlineData("SMG013", "BEGIN TRANSACTION; CREATE TABLE dbo.A (Id INT PRIMARY KEY); CREATE TABLE dbo.B (Id INT PRIMARY KEY); COMMIT;")]
    [InlineData("SMG014", "BEGIN TRANSACTION; ALTER TABLE dbo.Orders ALTER COLUMN Code INT NULL; COMMIT;")]
    [InlineData("SMG015", "DROP INDEX IX_Orders_Code ON dbo.Orders;")]
    [InlineData("SMG016", "UPDATE dbo.Orders SET Status = 1 WHERE Status IS NULL;")]
    [InlineData("SMG017", "ALTER TABLE dbo.Orders ADD Notes NVARCHAR(MAX) NULL;")]
    [InlineData("SMG018", "CREATE VIEW dbo.V AS SELECT * FROM dbo.Orders;")]
    [InlineData("SMG018", "CREATE OR ALTER VIEW dbo.V AS SELECT * FROM dbo.Orders;")]
    [InlineData("SMG018", "ALTER VIEW dbo.V AS SELECT * FROM dbo.Orders;")]
    [InlineData("SMG018", "INSERT INTO dbo.A SELECT * FROM dbo.B;")]
    [InlineData("SMG019", "CREATE INDEX IX_1 ON dbo.Orders (Code); CREATE INDEX IX_2 ON dbo.Orders (Code);")]
    [InlineData("SMG020", "CREATE TABLE dbo.Staging (Id INT NOT NULL);")]
    [InlineData("SMG022", "CREATE TABLE dbo.Events (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID() PRIMARY KEY, Body NVARCHAR(100));")]
    [InlineData("SMG022", "CREATE TABLE dbo.Events (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), CONSTRAINT PK_Events PRIMARY KEY CLUSTERED (Id));")]
    [InlineData("SMG024", "ALTER TABLE dbo.Orders NOCHECK CONSTRAINT FK_Orders_Customers;")]
    [InlineData("SMG024", "ALTER TABLE dbo.Orders NOCHECK CONSTRAINT FK_Orders_Customers; ALTER TABLE dbo.Orders CHECK CONSTRAINT FK_Orders_Customers;")]
    [InlineData("SMG024", "DISABLE TRIGGER trg_Audit ON dbo.Orders;")]
    [InlineData("SMG025", "ALTER TABLE dbo.Orders ADD PublicId UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID();")]
    [InlineData("SMG026", "DROP VIEW dbo.v_ActiveOrders;")]
    [InlineData("SMG026", "DROP PROCEDURE dbo.usp_SyncOrders;")]
    [InlineData("SMG026", "DROP FUNCTION dbo.fn_CalcTax;")]
    [InlineData("SMG027", "ALTER INDEX IX_Orders_Code ON dbo.Orders REBUILD;")]
    public void SqlServer_CatchesHazard(string ruleId, string sql) =>
        Assert.Contains(ruleId, Scan(sql, DatabaseDialect.SqlServer));

    [Theory]
    [InlineData("SMG001", "INSERT INTO dbo.Notes (Body) VALUES (N'DROP TABLE dbo.Users;');")]
    [InlineData("SMG001", "/* DROP TABLE dbo.Users; */ SELECT 1;")]
    [InlineData("SMG001", "CREATE TABLE #Batch (Id INT); DROP TABLE #Batch;")]
    [InlineData("SMG002", "ALTER TABLE dbo.Users DROP CONSTRAINT CK_Old;")]
    [InlineData("SMG003", "DELETE TOP (1000) FROM dbo.AuditLogs WHERE CreatedAt < '2020-01-01';")]
    [InlineData("SMG003", "TRUNCATE TABLE #Batch;")]
    [InlineData("SMG004", "ALTER TABLE dbo.Orders ADD TenantId INT NOT NULL CONSTRAINT DF_T DEFAULT 0;")]
    [InlineData("SMG005", "CREATE INDEX IX_Orders_Code ON dbo.Orders (Code) WITH (ONLINE = ON);")]
    [InlineData("SMG005", "CREATE INDEX IX_Batch ON #Batch (Id);")]
    [InlineData("SMG006", "CREATE TABLE dbo.N (Id INT PRIMARY KEY, C INT); ALTER TABLE dbo.N ALTER COLUMN C BIGINT;")]
    [InlineData("SMG007", "CREATE INDEX IX_C ON dbo.Orders (CustomerId); ALTER TABLE dbo.Orders ADD CONSTRAINT FK_O_C FOREIGN KEY (CustomerId) REFERENCES dbo.Customers (Id);")]
    [InlineData("SMG008", "EXEC dbo.RefreshOrderTotals;")]
    [InlineData("SMG010", "UPDATE dbo.Orders\nSET Status = 1\nWHERE Status IS NULL;")]
    [InlineData("SMG010", "DELETE FROM @processed;")]
    [InlineData("SMG010", "DELETE FROM #Batch;")]
    [InlineData("SMG010", "ALTER TABLE dbo.O ADD CONSTRAINT FK FOREIGN KEY (C) REFERENCES dbo.C (Id) ON UPDATE CASCADE;")]
    [InlineData("SMG011", "ALTER TABLE dbo.Orders WITH NOCHECK ADD CONSTRAINT CK_Total CHECK (Total >= 0);")]
    [InlineData("SMG012", "EXEC dbo.RefreshOrderTotals;")]
    [InlineData("SMG013", "SET XACT_ABORT ON; BEGIN TRANSACTION; CREATE TABLE dbo.A (Id INT PRIMARY KEY); CREATE TABLE dbo.B (Id INT PRIMARY KEY); COMMIT;")]
    [InlineData("SMG014", "SET LOCK_TIMEOUT 5000; BEGIN TRANSACTION; ALTER TABLE dbo.Orders ALTER COLUMN Code INT NULL; COMMIT;")]
    [InlineData("SMG015", "DROP INDEX IX_Orders_Code ON dbo.Orders WITH (ONLINE = ON);")]
    [InlineData("SMG016", "UPDATE TOP (5000) dbo.Orders SET Status = 1 WHERE Status IS NULL;")]
    [InlineData("SMG016", "UPDATE #Batch SET Done = 1 WHERE Id = 5;")]
    [InlineData("SMG017", "ALTER TABLE dbo.Orders ADD Notes NVARCHAR(256) NULL;")]
    [InlineData("SMG018", "CREATE VIEW dbo.V AS SELECT COUNT(*) AS Total FROM dbo.Orders;")]
    [InlineData("SMG018", "INSERT INTO dbo.A (Id) SELECT b.Id FROM dbo.B b WHERE NOT EXISTS (SELECT * FROM dbo.A a WHERE a.Id = b.Id);")]
    [InlineData("SMG019", "CREATE INDEX IX_1 ON dbo.Orders (Code); CREATE INDEX IX_2 ON dbo.Orders (Code, Status);")]
    [InlineData("SMG020", "CREATE TABLE dbo.Staging (Id INT NOT NULL PRIMARY KEY);")]
    [InlineData("SMG020", "CREATE TABLE #Batch (Id INT NOT NULL);")]
    [InlineData("SMG022", "CREATE TABLE dbo.Events (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWSEQUENTIALID() PRIMARY KEY);")]
    [InlineData("SMG022", "CREATE TABLE dbo.Events (Id UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID() PRIMARY KEY NONCLUSTERED);")]
    [InlineData("SMG022", "CREATE TABLE dbo.Events (Id UNIQUEIDENTIFIER NOT NULL PRIMARY KEY);")]
    [InlineData("SMG024", "ALTER TABLE dbo.Orders NOCHECK CONSTRAINT FK_Orders_Customers; ALTER TABLE dbo.Orders WITH CHECK CHECK CONSTRAINT FK_Orders_Customers;")]
    [InlineData("SMG024", "DISABLE TRIGGER trg_Audit ON dbo.Orders; ENABLE TRIGGER trg_Audit ON dbo.Orders;")]
    [InlineData("SMG025", "ALTER TABLE dbo.Orders ADD PublicId UNIQUEIDENTIFIER NULL DEFAULT NEWID();")]
    [InlineData("SMG025", "ALTER TABLE dbo.Orders ADD IsActive BIT NOT NULL DEFAULT 1;")]
    [InlineData("SMG026", "DROP VIEW IF EXISTS dbo.v_ActiveOrders;\nGO\nCREATE VIEW dbo.v_ActiveOrders AS SELECT Id FROM dbo.Orders;")]
    [InlineData("SMG026", "CREATE PROCEDURE dbo.TempHelper AS SELECT 1;\nGO\nEXEC dbo.TempHelper;\nGO\nDROP PROCEDURE dbo.TempHelper;")]
    [InlineData("SMG027", "ALTER INDEX IX_Orders_Code ON dbo.Orders REBUILD WITH (ONLINE = ON);")]
    [InlineData("SMG027", "ALTER INDEX IX_Orders_Code ON dbo.Orders REORGANIZE;")]
    public void SqlServer_StaysQuietOnSafeEquivalent(string ruleId, string sql) =>
        Assert.DoesNotContain(ruleId, Scan(sql, DatabaseDialect.SqlServer));

    [Theory]
    [InlineData("SMG001", "DROP TABLE IF EXISTS \"Users\" CASCADE;")]
    [InlineData("SMG002", "ALTER TABLE orders DROP COLUMN IF EXISTS legacy CASCADE;")]
    [InlineData("SMG003", "TRUNCATE audit_logs RESTART IDENTITY;")]
    [InlineData("SMG004", "ALTER TABLE orders ADD COLUMN tenant_id integer NOT NULL;")]
    [InlineData("SMG006", "ALTER TABLE orders ALTER COLUMN total TYPE numeric(18,4);")]
    [InlineData("SMG007", "ALTER TABLE orders ADD CONSTRAINT fk_c FOREIGN KEY (customer_id) REFERENCES customers (id) NOT VALID;")]
    [InlineData("SMG008", "ALTER TABLE orders RENAME COLUMN code TO order_code;")]
    [InlineData("SMG009", "CREATE INDEX IF NOT EXISTS ix_code ON orders USING btree (code);")]
    [InlineData("SMG010", "UPDATE orders SET tags = '{}'::text[];")]
    [InlineData("SMG015", "DROP INDEX IF EXISTS ix_code;")]
    [InlineData("SMG016", "UPDATE orders SET total = total::numeric WHERE total IS NOT NULL;")]
    [InlineData("SMG018", "CREATE MATERIALIZED VIEW v AS SELECT * FROM orders;")]
    [InlineData("SMG020", "CREATE TABLE IF NOT EXISTS staging (id uuid NOT NULL, body jsonb);")]
    [InlineData("SMG023", "ALTER TABLE orders ALTER COLUMN tenant_id SET NOT NULL;")]
    [InlineData("SMG023", "ALTER TABLE orders ADD CONSTRAINT ck_nn CHECK (tenant_id IS NOT NULL) NOT VALID;\nALTER TABLE orders VALIDATE CONSTRAINT ck_nn;\nALTER TABLE orders ALTER COLUMN total SET NOT NULL;")]
    [InlineData("SMG023", "ALTER TABLE orders ADD CONSTRAINT ck_nn CHECK (tenant_id IS NOT NULL) NOT VALID;\nALTER TABLE orders ALTER COLUMN tenant_id SET NOT NULL;")]
    [InlineData("SMG023", "ALTER TABLE orders ADD CONSTRAINT fk_t FOREIGN KEY (tenant_id) REFERENCES tenants (id) NOT VALID;\nALTER TABLE orders VALIDATE CONSTRAINT fk_t;\nALTER TABLE orders ALTER COLUMN tenant_id SET NOT NULL;")]
    [InlineData("SMG026", "DROP VIEW IF EXISTS v_active_orders;")]
    [InlineData("SMG026", "DROP FUNCTION IF EXISTS calc_tax;")]
    [InlineData("SMG028", "VACUUM FULL orders;")]
    [InlineData("SMG028", "VACUUM (FULL, ANALYZE) orders;")]
    [InlineData("SMG028", "CLUSTER orders USING ix_orders_code;")]
    [InlineData("SMG021", "REFRESH MATERIALIZED VIEW mv_daily_sales;")]
    [InlineData("SMG021", "REINDEX INDEX ix_orders_code;")]
    public void PostgreSql_CatchesHazard(string ruleId, string sql) =>
        Assert.Contains(ruleId, Scan(sql, DatabaseDialect.PostgreSql));

    [Theory]
    [InlineData("SMG001", "INSERT INTO notes (body) VALUES ('DROP TABLE users;') ON CONFLICT DO NOTHING;")]
    [InlineData("SMG004", "ALTER TABLE orders ADD COLUMN tenant_id integer NOT NULL DEFAULT 0;")]
    [InlineData("SMG009", "CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_code ON orders (code);")]
    [InlineData("SMG010", "UPDATE orders\nSET total = total::numeric\nWHERE total IS NOT NULL;")]
    [InlineData("SMG010", "INSERT INTO orders (id) VALUES (1) ON CONFLICT (id) DO UPDATE SET id = excluded.id;")]
    [InlineData("SMG010", "SELECT id FROM orders WHERE id = 1 FOR UPDATE SKIP LOCKED;")]
    [InlineData("SMG015", "DROP INDEX CONCURRENTLY IF EXISTS ix_code;")]
    [InlineData("SMG020", "CREATE TABLE IF NOT EXISTS staging (id uuid PRIMARY KEY, body jsonb);")]
    [InlineData("SMG023", "ALTER TABLE orders ADD CONSTRAINT ck_nn CHECK (tenant_id IS NOT NULL) NOT VALID;\nALTER TABLE orders VALIDATE CONSTRAINT ck_nn;\nALTER TABLE orders ALTER COLUMN tenant_id SET NOT NULL;")]
    [InlineData("SMG023", "ALTER TABLE orders VALIDATE CONSTRAINT ck_from_an_earlier_release;\nALTER TABLE orders ALTER COLUMN tenant_id SET NOT NULL;")]
    [InlineData("SMG023", "ALTER TABLE orders ADD CONSTRAINT ck_nn CHECK (tenant_id IS NOT NULL);\nALTER TABLE orders ALTER COLUMN tenant_id SET NOT NULL;")]
    [InlineData("SMG026", "DROP VIEW IF EXISTS v_active_orders;\nCREATE VIEW v_active_orders AS SELECT id FROM orders;")]
    [InlineData("SMG028", "VACUUM ANALYZE orders;")]
    [InlineData("SMG028", "ALTER TABLE orders CLUSTER ON ix_orders_code;")]
    [InlineData("SMG021", "REFRESH MATERIALIZED VIEW CONCURRENTLY mv_daily_sales;")]
    [InlineData("SMG021", "REFRESH MATERIALIZED VIEW mv_daily_sales WITH NO DATA;")]
    [InlineData("SMG021", "REINDEX INDEX CONCURRENTLY ix_orders_code;")]
    [InlineData("SMG021", "REINDEX (CONCURRENTLY) TABLE orders;")]
    public void PostgreSql_StaysQuietOnSafeEquivalent(string ruleId, string sql) =>
        Assert.DoesNotContain(ruleId, Scan(sql, DatabaseDialect.PostgreSql));

    private static IEnumerable<string> Scan(string sql, DatabaseDialect dialect) =>
        new MigrationAnalyzer()
            .AnalyzeContent("001_test.sql", sql, MigrationFileKind.TSqlScript, new SqlGuardConfig { Dialect = dialect })
            .Select(f => f.RuleId)
            .Distinct();
}
