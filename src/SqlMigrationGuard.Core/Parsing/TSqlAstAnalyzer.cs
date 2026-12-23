using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlMigrationGuard.Core.Parsing;

/// <summary>
/// Parses SQL with Microsoft's ScriptDom, the T-SQL parser behind SQL Server tooling.
/// When ScriptDom reports syntax errors, which is normal for PostgreSQL, <see cref="SqlStatementScanner"/>
/// reads the statements it could not.
/// </summary>
public static class TSqlAstAnalyzer
{
    public static ParsedMigration Parse(string sql)
    {
        var parsed = new ParsedMigration { UsedAstParser = true };
        SqlStatementScanner.PopulateEfMigrationBlocks(parsed, sql);

        var temporaryTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(sql);
        var fragment = parser.Parse(reader, out var errors);

        var calls = new ProcedureCallCollector();
        fragment?.Accept(calls);
        var visitor = new MigrationScriptDomVisitor(parsed, calls.Names);
        fragment?.Accept(visitor);
        visitor.FlushPendingDisabledState();

        if (errors.Count > 0)
            SqlStatementScanner.Supplement(parsed, sql, temporaryTables);

        // Temp tables are private to the session, so none of the hazards apply to them.
        parsed.RemoveOperationsOn(table =>
        {
            var name = ParsedMigration.NormalizeIdentifier(table);
            return name.StartsWith("#", StringComparison.Ordinal) || temporaryTables.Contains(name);
        });

        return parsed;
    }

    private sealed class ProcedureCallCollector : TSqlFragmentVisitor
    {
        public HashSet<string> Names { get; } = new(StringComparer.OrdinalIgnoreCase);

        // A call inside another definition does not run anything either.
        public override void ExplicitVisit(CreateProcedureStatement node) { }
        public override void ExplicitVisit(AlterProcedureStatement node) { }
        public override void ExplicitVisit(CreateOrAlterProcedureStatement node) { }
        public override void ExplicitVisit(CreateFunctionStatement node) { }
        public override void ExplicitVisit(AlterFunctionStatement node) { }
        public override void ExplicitVisit(CreateOrAlterFunctionStatement node) { }
        public override void ExplicitVisit(CreateTriggerStatement node) { }
        public override void ExplicitVisit(AlterTriggerStatement node) { }
        public override void ExplicitVisit(CreateOrAlterTriggerStatement node) { }

        public override void Visit(ExecutableProcedureReference node)
        {
            if (node.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value is { } name)
                Names.Add(name);
        }
    }

    private sealed class MigrationScriptDomVisitor(ParsedMigration target, ISet<string> calledProcedures) : TSqlFragmentVisitor
    {
        private int _loopDepth;
        private readonly List<(string Kind, string? Table, string Name, int Line)> _disabledItems = [];

        public void FlushPendingDisabledState()
        {
            foreach (var item in _disabledItems)
            {
                target.DisabledConstraintsOrTriggers.Add(
                    new DisabledConstraintOrTriggerOp(item.Kind, item.Table, item.Name, ReEnabledUntrusted: false, item.Line));
            }
            _disabledItems.Clear();
        }

        public override void ExplicitVisit(CreateProcedureStatement node)
        {
            target.RecordCreatedObject("PROCEDURE", node.ProcedureReference?.Name?.BaseIdentifier?.Value);
            ReadProcedure(node);
        }

        public override void ExplicitVisit(AlterProcedureStatement node) => ReadProcedure(node);

        public override void ExplicitVisit(CreateOrAlterProcedureStatement node)
        {
            target.RecordCreatedObject("PROCEDURE", node.ProcedureReference?.Name?.BaseIdentifier?.Value);
            ReadProcedure(node);
        }

        public override void ExplicitVisit(CreateFunctionStatement node)
        {
            target.RecordCreatedObject("FUNCTION", node.Name?.BaseIdentifier?.Value);
            ReadRoutineBody(node);
        }

        public override void ExplicitVisit(AlterFunctionStatement node) => ReadRoutineBody(node);

        public override void ExplicitVisit(CreateOrAlterFunctionStatement node)
        {
            target.RecordCreatedObject("FUNCTION", node.Name?.BaseIdentifier?.Value);
            ReadRoutineBody(node);
        }

        public override void ExplicitVisit(CreateTriggerStatement node) => ReadRoutineBody(node);
        public override void ExplicitVisit(AlterTriggerStatement node) => ReadRoutineBody(node);
        public override void ExplicitVisit(CreateOrAlterTriggerStatement node) => ReadRoutineBody(node);

        // A script that defines a procedure and then calls it does run the body.
        private void ReadProcedure(ProcedureStatementBody node)
        {
            if (node.ProcedureReference?.Name?.BaseIdentifier?.Value is { } name && calledProcedures.Contains(name))
                node.AcceptChildren(this);
            else
                ReadRoutineBody(node);
        }

        // Defining a procedure, function or trigger does not run it, so an UPDATE inside one touches no rows
        // during the migration. SELECT * still matters there, because the definition is what breaks later.
        private void ReadRoutineBody(TSqlFragment routine)
        {
            var body = new ParsedMigration();
            routine.AcceptChildren(new MigrationScriptDomVisitor(body, calledProcedures));
            target.SelectStars.AddRange(body.SelectStars);
        }

        private static IEnumerable<string?> KeyColumns(UniqueConstraintDefinition key) =>
            key.Columns.Select(c => c.Column?.MultiPartIdentifier?.Identifiers?.LastOrDefault()?.Value);

        public override void Visit(CreateTableStatement node)
        {
            var tableName = node.SchemaObjectName?.BaseIdentifier?.Value;
            target.RecordCreatedTable(tableName, node.StartLine);
            target.RecordDdl(node.StartLine);

            var hasPk = false;
            if (node.Definition?.ColumnDefinitions is not null)
            {
                foreach (var col in node.Definition.ColumnDefinitions)
                {
                    var colName = col.ColumnIdentifier?.Value ?? string.Empty;
                    target.RecordColumnType(tableName, colName, ExtractSqlTypeSpec(col.DataType));

                    var isNonSequentialGuid = IsUniqueIdentifierType(col.DataType) && !HasNewSequentialIdDefault(col);
                    if (isNonSequentialGuid)
                        target.RecordNonSequentialGuidColumn(tableName, colName);

                    var columnKeys = col.Constraints.OfType<UniqueConstraintDefinition>().ToList();
                    if (columnKeys.Count > 0)
                        target.RecordKey(tableName, [colName]);
                    foreach (var pk in columnKeys.Where(c => c.IsPrimaryKey))
                    {
                        hasPk = true;
                        if (pk.Clustered != false && isNonSequentialGuid)
                            target.ClusteredGuidKeys.Add(new ClusteredGuidKeyOp(tableName ?? string.Empty, colName, "PRIMARY KEY", pk.StartLine));
                    }

                    if (IsUnboundedMaxType(col.DataType))
                    {
                        target.AddColumns.Add(new AddColumnOp(
                            tableName ?? string.Empty,
                            colName,
                            IsNotNull: false,
                            HasDefaultOrIdentity: true,
                            IsUnboundedMax: true,
                            col.StartLine));
                    }
                }
            }

            if (node.Definition?.TableConstraints is not null)
            {
                var keys = node.Definition.TableConstraints.OfType<UniqueConstraintDefinition>().ToList();
                hasPk |= keys.Any(c => c.IsPrimaryKey);
                foreach (var key in keys)
                {
                    var keyCols = KeyColumns(key).ToList();
                    target.RecordKey(tableName, keyCols);
                    if (key.IsPrimaryKey && key.Clustered != false && keyCols.Count > 0 && !string.IsNullOrEmpty(keyCols[0])
                        && target.IsNonSequentialGuidColumn(tableName, keyCols[0]))
                    {
                        target.ClusteredGuidKeys.Add(new ClusteredGuidKeyOp(tableName ?? string.Empty, keyCols[0]!, "PRIMARY KEY", key.StartLine));
                    }
                }
            }

            target.CreateTables.Add(new CreateTableOp(tableName ?? string.Empty, hasPk, node.StartLine));
            base.Visit(node);
        }

        public override void Visit(DropTableStatement node)
        {
            target.RecordDdl(node.StartLine);
            foreach (var obj in node.Objects)
            {
                target.DropTables.Add(new DropTableOp(obj.BaseIdentifier?.Value ?? string.Empty, node.StartLine));
            }
            base.Visit(node);
        }

        public override void Visit(DropViewStatement node)
        {
            target.RecordDdl(node.StartLine);
            foreach (var obj in node.Objects)
                target.DroppedObjects.Add(new DropObjectOp("VIEW", obj.BaseIdentifier?.Value ?? string.Empty, node.StartLine));
            base.Visit(node);
        }

        public override void Visit(DropProcedureStatement node)
        {
            target.RecordDdl(node.StartLine);
            foreach (var obj in node.Objects)
                target.DroppedObjects.Add(new DropObjectOp("PROCEDURE", obj.BaseIdentifier?.Value ?? string.Empty, node.StartLine));
            base.Visit(node);
        }

        public override void Visit(DropFunctionStatement node)
        {
            target.RecordDdl(node.StartLine);
            foreach (var obj in node.Objects)
                target.DroppedObjects.Add(new DropObjectOp("FUNCTION", obj.BaseIdentifier?.Value ?? string.Empty, node.StartLine));
            base.Visit(node);
        }

        public override void Visit(TruncateTableStatement node)
        {
            target.RecordDdl(node.StartLine);
            target.TruncateTables.Add(new TruncateTableOp(node.TableName?.BaseIdentifier?.Value ?? string.Empty, node.StartLine));
            base.Visit(node);
        }

        public override void Visit(AlterTableDropTableElementStatement node)
        {
            target.RecordDdl(node.StartLine);
            var tableName = node.SchemaObjectName?.BaseIdentifier?.Value;
            foreach (var elem in node.AlterTableDropTableElements)
            {
                if (elem.TableElementType == TableElementType.Column)
                {
                    target.DropColumns.Add(new DropColumnOp(tableName, elem.Name?.Value, elem.StartLine));
                }
            }
            base.Visit(node);
        }

        public override void Visit(AlterTableAddTableElementStatement node)
        {
            target.RecordDdl(node.StartLine);
            var tableName = node.SchemaObjectName?.BaseIdentifier?.Value ?? string.Empty;

            if (node.Definition?.ColumnDefinitions is not null)
            {
                foreach (var col in node.Definition.ColumnDefinitions)
                {
                    var colName = col.ColumnIdentifier?.Value ?? string.Empty;
                    var typeSpec = ExtractSqlTypeSpec(col.DataType);
                    target.RecordColumnType(tableName, colName, typeSpec);

                    if (IsUniqueIdentifierType(col.DataType) && !HasNewSequentialIdDefault(col))
                        target.RecordNonSequentialGuidColumn(tableName, colName);

                    var isNotNull = col.Constraints.OfType<NullableConstraintDefinition>().Any(c => !c.Nullable);
                    var hasDefault = col.DefaultConstraint is not null
                        || col.IdentityOptions is not null
                        || col.ComputedColumnExpression is not null
                        || col.Constraints.OfType<DefaultConstraintDefinition>().Any();
                    var isMax = IsUnboundedMaxType(col.DataType);
                    var volatileDefault = isNotNull ? FindVolatileDefaultFunction(col) : null;

                    target.AddColumns.Add(new AddColumnOp(
                        tableName,
                        colName,
                        isNotNull,
                        hasDefault,
                        isMax,
                        col.StartLine,
                        VolatileDefaultFunction: volatileDefault,
                        TypeSpec: typeSpec));
                }
            }

            if (node.Definition?.TableConstraints is not null)
            {
                var isWithNoCheck = node.ExistingRowsCheckEnforcement == ConstraintEnforcement.NoCheck;
                foreach (var constraint in node.Definition.TableConstraints)
                {
                    var isPkOrDefault = constraint is UniqueConstraintDefinition { IsPrimaryKey: true } or DefaultConstraintDefinition;
                    target.AddConstraints.Add(new AddConstraintOp(tableName, isWithNoCheck, isPkOrDefault, constraint.StartLine));

                    if (constraint is UniqueConstraintDefinition key)
                    {
                        var keyCols = KeyColumns(key).ToList();
                        target.RecordKey(tableName, keyCols);
                        if (key.IsPrimaryKey && key.Clustered != false && keyCols.Count > 0 && !string.IsNullOrEmpty(keyCols[0])
                            && target.IsNonSequentialGuidColumn(tableName, keyCols[0]))
                        {
                            target.ClusteredGuidKeys.Add(new ClusteredGuidKeyOp(tableName, keyCols[0]!, "PRIMARY KEY", key.StartLine));
                        }
                    }

                    if (constraint is ForeignKeyConstraintDefinition fk)
                    {
                        var cols = fk.Columns.Select(c => c.Value).ToList();
                        var hasCascade = fk.DeleteAction == DeleteUpdateAction.Cascade;
                        target.AddForeignKeys.Add(new AddForeignKeyOp(tableName, cols, fk.StartLine, HasCascadeDelete: hasCascade));
                    }
                }
            }

            base.Visit(node);
        }

        public override void Visit(AlterTableAlterColumnStatement node)
        {
            target.RecordDdl(node.StartLine);
            var newSpec = ExtractSqlTypeSpec(node.DataType);
            target.AlterColumns.Add(new AlterColumnOp(
                node.SchemaObjectName?.BaseIdentifier?.Value,
                node.ColumnIdentifier?.Value,
                node.StartLine,
                NewTypeSpec: newSpec));
            base.Visit(node);
        }

        public override void Visit(CreateIndexStatement node)
        {
            target.RecordDdl(node.StartLine);
            var tableName = node.OnName?.BaseIdentifier?.Value;
            var cols = node.Columns
                .Select(c => c.Column?.MultiPartIdentifier?.Identifiers?.LastOrDefault()?.Value)
                .Where(c => !string.IsNullOrEmpty(c))
                .Cast<string>()
                .ToList();

            foreach (var col in cols)
                target.RecordIndexedColumn(tableName, col);

            if (node.Clustered == true && cols.Count > 0 && target.IsNonSequentialGuidColumn(tableName, cols[0]))
            {
                var idxLabel = string.IsNullOrEmpty(node.Name?.Value) ? "CLUSTERED INDEX" : $"CLUSTERED INDEX '{node.Name!.Value}'";
                target.ClusteredGuidKeys.Add(new ClusteredGuidKeyOp(tableName ?? string.Empty, cols[0], idxLabel, node.StartLine));
            }

            var hasOnline = node.IndexOptions.OfType<OnlineIndexOption>().Any(o => o.OptionState == OptionState.On);
            var isTSqlSyntax = node.Clustered.HasValue
                || node.Name?.QuoteType == QuoteType.SquareBracket
                || node.OnName?.BaseIdentifier?.QuoteType == QuoteType.SquareBracket;

            target.CreateIndexes.Add(new CreateIndexOp(
                node.Name?.Value,
                tableName,
                cols,
                HasOnlineOn: hasOnline,
                HasConcurrently: false,
                IsTSqlSyntax: isTSqlSyntax,
                node.StartLine,
                ReplacesExisting: node.IndexOptions.OfType<IndexStateOption>().Any(o => o.OptionKind == IndexOptionKind.DropExisting && o.OptionState == OptionState.On)));

            base.Visit(node);
        }

        public override void Visit(AlterIndexStatement node)
        {
            if (node.AlterIndexType == AlterIndexType.Rebuild)
            {
                target.RecordDdl(node.StartLine);
                var hasOnline = node.IndexOptions.OfType<OnlineIndexOption>().Any(o => o.OptionState == OptionState.On);
                target.IndexRebuilds.Add(new IndexRebuildOp(
                    node.Name?.Value ?? "ALL",
                    node.OnName?.BaseIdentifier?.Value,
                    hasOnline,
                    node.StartLine));
            }
            base.Visit(node);
        }

        public override void Visit(AlterTableConstraintModificationStatement node)
        {
            target.RecordDdl(node.StartLine);
            var tableName = node.SchemaObjectName?.BaseIdentifier?.Value;
            var normTbl = ParsedMigration.NormalizeIdentifier(tableName);
            var names = node.All ? new List<string> { "ALL" } : node.ConstraintNames.Select(n => n.Value).ToList();

            if (node.ConstraintEnforcement == ConstraintEnforcement.NoCheck)
            {
                foreach (var name in names)
                    _disabledItems.Add(("CONSTRAINT", tableName, name, node.StartLine));
            }
            else if (node.ConstraintEnforcement == ConstraintEnforcement.Check)
            {
                var isTrustedCheck = node.ExistingRowsCheckEnforcement == ConstraintEnforcement.Check;
                if (node.All)
                {
                    var hadDisabled = _disabledItems.RemoveAll(x =>
                        x.Kind == "CONSTRAINT"
                        && string.Equals(ParsedMigration.NormalizeIdentifier(x.Table), normTbl, StringComparison.OrdinalIgnoreCase)) > 0;
                    if (hadDisabled && !isTrustedCheck)
                    {
                        target.DisabledConstraintsOrTriggers.Add(
                            new DisabledConstraintOrTriggerOp("CONSTRAINT", tableName, "ALL", ReEnabledUntrusted: true, node.StartLine));
                    }
                }
                else
                {
                    foreach (var name in names)
                    {
                        var removed = _disabledItems.RemoveAll(x =>
                            x.Kind == "CONSTRAINT"
                            && string.Equals(ParsedMigration.NormalizeIdentifier(x.Table), normTbl, StringComparison.OrdinalIgnoreCase)
                            && (string.Equals(x.Name, "ALL", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(ParsedMigration.NormalizeIdentifier(x.Name), ParsedMigration.NormalizeIdentifier(name), StringComparison.OrdinalIgnoreCase))) > 0;
                        if (removed && !isTrustedCheck)
                        {
                            target.DisabledConstraintsOrTriggers.Add(
                                new DisabledConstraintOrTriggerOp("CONSTRAINT", tableName, name, ReEnabledUntrusted: true, node.StartLine));
                        }
                    }
                }
            }
            base.Visit(node);
        }

        public override void Visit(AlterTableTriggerModificationStatement node)
        {
            target.RecordDdl(node.StartLine);
            var tableName = node.SchemaObjectName?.BaseIdentifier?.Value;
            var names = node.All ? new List<string> { "ALL" } : node.TriggerNames.Select(n => n.Value).ToList();
            RecordTriggerStateChange(tableName, names, node.All, node.TriggerEnforcement == TriggerEnforcement.Disable, node.StartLine);
            base.Visit(node);
        }

        public override void Visit(EnableDisableTriggerStatement node)
        {
            if (node.TriggerObject?.TriggerScope == TriggerScope.Normal)
            {
                target.RecordDdl(node.StartLine);
                var tableName = node.TriggerObject.Name?.BaseIdentifier?.Value;
                var names = node.All ? new List<string> { "ALL" } : node.TriggerNames.Select(n => n.BaseIdentifier?.Value ?? "TRIGGER").ToList();
                RecordTriggerStateChange(tableName, names, node.All, node.TriggerEnforcement == TriggerEnforcement.Disable, node.StartLine);
            }
            base.Visit(node);
        }

        private void RecordTriggerStateChange(string? tableName, List<string> names, bool isAll, bool isDisable, int line)
        {
            var normTbl = ParsedMigration.NormalizeIdentifier(tableName);
            if (isDisable)
            {
                foreach (var name in names)
                    _disabledItems.Add(("TRIGGER", tableName, name, line));
                return;
            }

            if (isAll)
            {
                _disabledItems.RemoveAll(x =>
                    x.Kind == "TRIGGER"
                    && string.Equals(ParsedMigration.NormalizeIdentifier(x.Table), normTbl, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                foreach (var name in names)
                {
                    _disabledItems.RemoveAll(x =>
                        x.Kind == "TRIGGER"
                        && string.Equals(ParsedMigration.NormalizeIdentifier(x.Table), normTbl, StringComparison.OrdinalIgnoreCase)
                        && (string.Equals(x.Name, "ALL", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(ParsedMigration.NormalizeIdentifier(x.Name), ParsedMigration.NormalizeIdentifier(name), StringComparison.OrdinalIgnoreCase)));
                }
            }
        }

        public override void Visit(DropIndexStatement node)
        {
            target.RecordDdl(node.StartLine);
            foreach (var clause in node.DropIndexClauses)
            {
                if (clause is DropIndexClause dropClause)
                {
                    var hasOnline = dropClause.Options.OfType<OnlineIndexOption>().Any(o => o.OptionState == OptionState.On);
                    target.DropIndexes.Add(new DropIndexOp(
                        dropClause.Index?.Value,
                        dropClause.Object?.BaseIdentifier?.Value,
                        hasOnline,
                        dropClause.StartLine));
                }
            }
            base.Visit(node);
        }

        public override void Visit(UpdateStatement node)
        {
            var spec = node.UpdateSpecification;
            if (spec?.Target is VariableTableReference) return;
            var hasWhere = spec?.WhereClause is not null;
            var hasTop = spec?.TopRowFilter is not null;
            var tableName = (spec?.Target as NamedTableReference)?.SchemaObject?.BaseIdentifier?.Value;
            target.Mutations.Add(new MutationOp("UPDATE", tableName, hasWhere, hasTop || _loopDepth > 0, node.StartLine));
            base.Visit(node);
        }

        public override void Visit(DeleteStatement node)
        {
            var spec = node.DeleteSpecification;
            if (spec?.Target is VariableTableReference) return;
            var hasWhere = spec?.WhereClause is not null;
            var hasTop = spec?.TopRowFilter is not null;
            var tableName = (spec?.Target as NamedTableReference)?.SchemaObject?.BaseIdentifier?.Value;
            target.Mutations.Add(new MutationOp("DELETE", tableName, hasWhere, hasTop || _loopDepth > 0, node.StartLine));
            base.Visit(node);
        }

        public override void Visit(ExecuteStatement node)
        {
            var spec = node.ExecuteSpecification?.ExecutableEntity;
            if (spec is ExecutableStringList)
            {
                target.DynamicSqlCalls.Add(new DynamicSqlOp("EXEC(...)", node.StartLine));
            }
            else if (spec is ExecutableProcedureReference proc)
            {
                var procName = proc.ProcedureReference?.ProcedureReference?.Name?.BaseIdentifier?.Value;
                if (string.Equals(procName, "sp_executesql", StringComparison.OrdinalIgnoreCase))
                {
                    target.DynamicSqlCalls.Add(new DynamicSqlOp("sp_executesql", node.StartLine));
                }
                else if (string.Equals(procName, "sp_rename", StringComparison.OrdinalIgnoreCase) && !RenamesIndex(proc))
                {
                    target.Renames.Add(new RenameOp("sp_rename", null, node.StartLine));
                    target.RecordDdl(node.StartLine);
                }
            }
            base.Visit(node);
        }

        // Queries do not name indexes, so running applications do not notice when one is renamed.
        private static bool RenamesIndex(ExecutableProcedureReference rename)
        {
            var kind = rename.Parameters.FirstOrDefault(p => string.Equals(p.Variable?.Name, "@objtype", StringComparison.OrdinalIgnoreCase))
                ?? (rename.Parameters.Count == 3 && rename.Parameters[2].Variable is null ? rename.Parameters[2] : null);
            return kind?.ParameterValue is StringLiteral { Value: var value } && string.Equals(value, "INDEX", StringComparison.OrdinalIgnoreCase);
        }

        // A loop is how a script works through rows in batches.
        public override void ExplicitVisit(WhileStatement node)
        {
            _loopDepth++;
            base.ExplicitVisit(node);
            _loopDepth--;
        }

        public override void Visit(BeginTransactionStatement node)
        {
            target.HasBeginTransaction = true;
            base.Visit(node);
        }

        public override void Visit(PredicateSetStatement node)
        {
            if (node.Options.HasFlag(SetOptions.XactAbort) && node.IsOn)
            {
                target.HasXactAbortOn = true;
            }
            base.Visit(node);
        }

        public override void Visit(GeneralSetCommand node)
        {
            if (node.CommandType == GeneralSetCommandType.LockTimeout)
            {
                target.HasLockTimeout = true;
            }
            base.Visit(node);
        }

        public override void Visit(CreateViewStatement node)
        {
            target.RecordCreatedObject("VIEW", node.SchemaObjectName?.BaseIdentifier?.Value);
            base.Visit(node);
        }

        public override void Visit(CreateOrAlterViewStatement node)
        {
            target.RecordCreatedObject("VIEW", node.SchemaObjectName?.BaseIdentifier?.Value);
            base.Visit(node);
        }

        // Covers CREATE VIEW, ALTER VIEW and CREATE OR ALTER VIEW.
        public override void Visit(ViewStatementBody node)
        {
            target.RecordDdl(node.StartLine);
            if (ContainsSelectStar(node.SelectStatement))
            {
                target.SelectStars.Add(new SelectStarOp("CREATE VIEW", node.StartLine));
            }
            base.Visit(node);
        }

        public override void Visit(InsertStatement node)
        {
            if (node.InsertSpecification?.InsertSource is SelectInsertSource selectSource
                && ContainsSelectStar(selectSource.Select))
            {
                target.SelectStars.Add(new SelectStarOp("INSERT ... SELECT", node.StartLine));
            }
            base.Visit(node);
        }

        private static bool ContainsSelectStar(TSqlFragment? fragment)
        {
            if (fragment is null) return false;
            var detector = new SelectStarDetector();
            fragment.Accept(detector);
            return detector.Found;
        }

        private static bool IsUniqueIdentifierType(DataTypeReference? dataType) =>
            dataType is SqlDataTypeReference { SqlDataTypeOption: SqlDataTypeOption.UniqueIdentifier };

        private static bool HasNewSequentialIdDefault(ColumnDefinition col) =>
            string.Equals(FindDefaultFunctionName(col), "NEWSEQUENTIALID", StringComparison.OrdinalIgnoreCase);

        private static string? FindVolatileDefaultFunction(ColumnDefinition col)
        {
            var fn = FindDefaultFunctionName(col);
            if (fn is null) return null;
            if (string.Equals(fn, "NEWID", StringComparison.OrdinalIgnoreCase)) return "NEWID()";
            if (string.Equals(fn, "RAND", StringComparison.OrdinalIgnoreCase)) return "RAND()";
            if (string.Equals(fn, "NEWSEQUENTIALID", StringComparison.OrdinalIgnoreCase)) return "NEWSEQUENTIALID()";
            return null;
        }

        private static string? FindDefaultFunctionName(ColumnDefinition col)
        {
            var def = col.DefaultConstraint ?? col.Constraints.OfType<DefaultConstraintDefinition>().FirstOrDefault();
            if (def?.Expression is null) return null;
            var finder = new DefaultFunctionFinder();
            def.Expression.Accept(finder);
            return finder.VolatileOrGuidFunction;
        }

        private static ColumnTypeSpec? ExtractSqlTypeSpec(DataTypeReference? dataType)
        {
            if (dataType is not SqlDataTypeReference sqlType) return null;
            var typeName = sqlType.Name?.BaseIdentifier?.Value ?? sqlType.SqlDataTypeOption.ToString();
            if (sqlType.Parameters.Count == 0)
                return ColumnTypeSpec.TryParse(typeName);

            var args = string.Join(",", sqlType.Parameters.Select(p => p is MaxLiteral ? "max" : p.Value));
            return ColumnTypeSpec.TryParse($"{typeName}({args})");
        }

        private static bool IsUnboundedMaxType(DataTypeReference? dataType)
        {
            if (dataType is not SqlDataTypeReference sqlType) return false;
            var isVarString = sqlType.SqlDataTypeOption is SqlDataTypeOption.NVarChar or SqlDataTypeOption.VarChar;
            if (!isVarString || sqlType.Parameters.Count == 0) return false;
            return sqlType.Parameters[0] is MaxLiteral;
        }

        private sealed class DefaultFunctionFinder : TSqlFragmentVisitor
        {
            public string? VolatileOrGuidFunction { get; private set; }

            public override void Visit(FunctionCall node)
            {
                var name = node.FunctionName?.Value;
                if (name is not null && (string.Equals(name, "NEWID", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "NEWSEQUENTIALID", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "RAND", StringComparison.OrdinalIgnoreCase)))
                {
                    VolatileOrGuidFunction ??= name;
                }
                base.Visit(node);
            }
        }

        private sealed class SelectStarDetector : TSqlFragmentVisitor
        {
            public bool Found { get; private set; }
            public override void Visit(SelectStarExpression node)
            {
                Found = true;
            }

            // A subquery in a condition, such as EXISTS (SELECT * ...) or IN (SELECT * ...), adds no columns to the result.
            public override void ExplicitVisit(ScalarSubquery node)
            {
            }
        }
    }
}
