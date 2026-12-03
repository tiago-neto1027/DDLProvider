using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;
using DatabaseDdlMcp.Data;

namespace DatabaseDdlMcp.Providers;

public sealed class SqlServerProvider : IDatabaseProvider
{
    public string Name => "sqlserver";
    public string Description => "Microsoft SQL Server";

    public async Task<IReadOnlyList<string>> ListObjectsAsync(string connectionString, DatabaseObjectKind kind, CancellationToken cancellationToken)
    {
        var sql = kind switch
        {
            DatabaseObjectKind.Table => "SELECT s.name, t.name FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id WHERE t.is_ms_shipped=0 ORDER BY s.name,t.name",
            DatabaseObjectKind.Procedure => "SELECT s.name, p.name FROM sys.procedures p JOIN sys.schemas s ON s.schema_id=p.schema_id WHERE p.is_ms_shipped=0 ORDER BY s.name,p.name",
            DatabaseObjectKind.Function => "SELECT s.name, o.name FROM sys.objects o JOIN sys.schemas s ON s.schema_id=o.schema_id WHERE o.is_ms_shipped=0 AND o.type IN ('FN','IF','TF','FS','FT') ORDER BY s.name,o.name",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        var results = new List<string>();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(SqlIdentifiers.FormatSqlServerObjectName(reader.GetString(0), reader.GetString(1)));
        }

        return results;
    }

    public async Task<string?> GetObjectDdlAsync(string connectionString, DatabaseObjectKind kind, string objectName, CancellationToken cancellationToken)
    {
        var parts = SqlIdentifiers.ParseSqlServerObjectName(objectName);
        if (kind == DatabaseObjectKind.Table)
        {
            return await ScriptTableAsync(connectionString, parts[0], parts[1], cancellationToken);
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT OBJECT_DEFINITION(OBJECT_ID(QUOTENAME(@schema) + N'.' + QUOTENAME(@name)))";
        command.Parameters.Add(new SqlParameter("@schema", SqlDbType.NVarChar, 128) { Value = parts[0] });
        command.Parameters.Add(new SqlParameter("@name", SqlDbType.NVarChar, 128) { Value = parts[1] });
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static async Task<string?> ScriptTableAsync(string connectionString, string schema, string table, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using (var exists = connection.CreateCommand())
        {
            exists.CommandText = "SELECT OBJECT_ID(QUOTENAME(@schema) + N'.' + QUOTENAME(@name), N'U')";
            exists.Parameters.Add(new SqlParameter("@schema", SqlDbType.NVarChar, 128) { Value = schema });
            exists.Parameters.Add(new SqlParameter("@name", SqlDbType.NVarChar, 128) { Value = table });
            if (await exists.ExecuteScalarAsync(cancellationToken) is null or DBNull)
            {
                return null;
            }
        }

        var unsupportedFeature = await FindUnsupportedTableFeatureAsync(connection, schema, table, cancellationToken);
        if (unsupportedFeature is not null)
        {
            throw new NotSupportedException($"The SQL Server table uses unsupported feature '{unsupportedFeature}'. The MCP did not return partial DDL.");
        }

        var fullName = SqlIdentifiers.QuoteSqlServer(schema) + "." + SqlIdentifiers.QuoteSqlServer(table);
        var columns = await ReadColumnsAsync(connection, schema, table, cancellationToken);
        var postCreateStatements = new List<string>();
        var constraints = await ReadConstraintsAsync(connection, schema, table, postCreateStatements, cancellationToken);
        var indexes = await ReadIndexesAsync(connection, schema, table, postCreateStatements, cancellationToken);
        var definitions = columns.Select(column => "    " + column.ToDdl()).Concat(constraints.Select(item => "    " + item));
        var script = $"CREATE TABLE {fullName}{Environment.NewLine}({Environment.NewLine}{string.Join("," + Environment.NewLine, definitions)}{Environment.NewLine});";
        if (postCreateStatements.Count > 0)
        {
            script += Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, postCreateStatements);
        }
        if (indexes.Count > 0)
        {
            script += Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine + Environment.NewLine, indexes);
        }
        return script;
    }

    private static async Task<string?> FindUnsupportedTableFeatureAsync(SqlConnection connection, string schema, string table, CancellationToken cancellationToken)
    {
        const string query = """
            SELECT CASE
                WHEN t.is_memory_optimized = 1 THEN N'memory-optimized storage'
                WHEN t.temporal_type <> 0 THEN N'system-versioned temporal behavior'
                WHEN t.is_filetable = 1 THEN N'FileTable behavior'
                WHEN t.is_node = 1 OR t.is_edge = 1 THEN N'graph table behavior'
                WHEN EXISTS (
                    SELECT 1 FROM sys.columns c
                    LEFT JOIN sys.default_constraints dc ON dc.parent_object_id=c.object_id AND dc.parent_column_id=c.column_id
                    WHERE c.object_id=t.object_id AND
                        (c.generated_always_type <> 0 OR c.encryption_type IS NOT NULL OR c.is_hidden = 1 OR
                         c.is_filestream = 1 OR c.is_masked = 1 OR c.xml_collection_id <> 0 OR
                         c.rule_object_id <> 0 OR (c.default_object_id <> 0 AND dc.object_id IS NULL)))
                    THEN N'advanced or bound column metadata'
                WHEN EXISTS (
                    SELECT 1 FROM sys.indexes i
                    WHERE i.object_id=t.object_id AND i.index_id > 0 AND i.is_hypothetical = 0 AND i.type NOT IN (1,2))
                    THEN N'specialized or non-rowstore index'
                WHEN EXISTS (
                    SELECT 1 FROM sys.partitions p
                    WHERE p.object_id=t.object_id AND p.data_compression <> 0)
                    THEN N'compressed storage'
                WHEN EXISTS (
                    SELECT 1 FROM sys.indexes i JOIN sys.data_spaces ds ON ds.data_space_id=i.data_space_id
                    WHERE i.object_id=t.object_id AND ds.type = 'PS')
                    THEN N'partitioned storage'
                ELSE NULL
            END
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id=t.schema_id
            WHERE s.name=@schema AND t.name=@table
            """;

        await using var command = new SqlCommand(query, connection);
        command.Parameters.AddWithValue("@schema", schema);
        command.Parameters.AddWithValue("@table", table);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? null : Convert.ToString(result, CultureInfo.InvariantCulture);
    }

    private static async Task<List<ColumnInfo>> ReadColumnsAsync(SqlConnection connection, string schema, string table, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT c.name, ty.name AS type_name, tys.name AS type_schema, ty.is_user_defined, c.max_length, c.precision, c.scale,
                   c.is_nullable, c.is_identity, ic.seed_value, ic.increment_value, dc.name AS default_name,
                   dc.definition AS default_definition, cc.definition AS computed_definition, cc.is_persisted,
                   c.collation_name, c.is_rowguidcol, c.is_sparse
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id=t.schema_id
            JOIN sys.columns c ON c.object_id=t.object_id
            JOIN sys.types ty ON ty.user_type_id=c.user_type_id
            JOIN sys.schemas tys ON tys.schema_id=ty.schema_id
            LEFT JOIN sys.identity_columns ic ON ic.object_id=c.object_id AND ic.column_id=c.column_id
            LEFT JOIN sys.default_constraints dc ON dc.parent_object_id=c.object_id AND dc.parent_column_id=c.column_id
            LEFT JOIN sys.computed_columns cc ON cc.object_id=c.object_id AND cc.column_id=c.column_id
            WHERE s.name=@schema AND t.name=@table
            ORDER BY c.column_id
            """;

        var columns = new List<ColumnInfo>();
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@schema", schema);
        command.Parameters.AddWithValue("@table", table);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            columns.Add(new ColumnInfo(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3),
                reader.GetInt16(4), reader.GetByte(5), reader.GetByte(6), reader.GetBoolean(7),
                reader.GetBoolean(8), reader.IsDBNull(9) ? null : Convert.ToString(reader.GetValue(9), CultureInfo.InvariantCulture),
                reader.IsDBNull(10) ? null : Convert.ToString(reader.GetValue(10), CultureInfo.InvariantCulture),
                reader.IsDBNull(11) ? null : reader.GetString(11), reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.IsDBNull(13) ? null : reader.GetString(13), !reader.IsDBNull(14) && reader.GetBoolean(14),
                reader.IsDBNull(15) ? null : reader.GetString(15), reader.GetBoolean(16), reader.GetBoolean(17)));
        }
        return columns;
    }

    private static async Task<List<string>> ReadConstraintsAsync(SqlConnection connection, string schema, string table, List<string> postCreateStatements, CancellationToken cancellationToken)
    {
        const string keys = """
            SELECT kc.name, kc.type_desc, i.type_desc, i.is_disabled,
                   STRING_AGG(QUOTENAME(c.name) + CASE WHEN ic.is_descending_key=1 THEN N' DESC' ELSE N' ASC' END, N', ')
                       WITHIN GROUP (ORDER BY ic.key_ordinal)
            FROM sys.key_constraints kc
            JOIN sys.tables t ON t.object_id=kc.parent_object_id
            JOIN sys.schemas s ON s.schema_id=t.schema_id
            JOIN sys.indexes i ON i.object_id=kc.parent_object_id AND i.index_id=kc.unique_index_id
            JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.key_ordinal>0
            JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
            WHERE s.name=@schema AND t.name=@table
            GROUP BY kc.name,kc.type_desc,i.type_desc,i.is_disabled
            ORDER BY kc.name
            """;
        var constraints = new List<string>();
        await using (var command = new SqlCommand(keys, connection))
        {
            command.Parameters.AddWithValue("@schema", schema);
            command.Parameters.AddWithValue("@table", table);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var kind = reader.GetString(1) == "PRIMARY_KEY_CONSTRAINT" ? "PRIMARY KEY" : "UNIQUE";
                var clustered = reader.GetString(2) == "CLUSTERED" ? " CLUSTERED" : " NONCLUSTERED";
                var name = reader.GetString(0);
                constraints.Add($"CONSTRAINT {SqlIdentifiers.QuoteSqlServer(name)} {kind}{clustered} ({reader.GetString(4)})");
                if (reader.GetBoolean(3))
                {
                    var fullName = SqlIdentifiers.QuoteSqlServer(schema) + "." + SqlIdentifiers.QuoteSqlServer(table);
                    postCreateStatements.Add($"ALTER INDEX {SqlIdentifiers.QuoteSqlServer(name)} ON {fullName} DISABLE;");
                }
            }
        }

        const string checks = """
            SELECT cc.name, cc.definition, cc.is_not_trusted, cc.is_not_for_replication, cc.is_disabled
            FROM sys.check_constraints cc
            JOIN sys.tables t ON t.object_id=cc.parent_object_id
            JOIN sys.schemas s ON s.schema_id=t.schema_id
            WHERE s.name=@schema AND t.name=@table ORDER BY cc.name
            """;
        await using (var command = new SqlCommand(checks, connection))
        {
            command.Parameters.AddWithValue("@schema", schema);
            command.Parameters.AddWithValue("@table", table);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var notTrusted = reader.GetBoolean(2);
                var notForReplication = reader.GetBoolean(3) ? " NOT FOR REPLICATION" : "";
                var name = reader.GetString(0);
                var definition = $"CONSTRAINT {SqlIdentifiers.QuoteSqlServer(name)} CHECK{notForReplication} {reader.GetString(1)}";
                if (notTrusted || reader.GetBoolean(4))
                {
                    var fullName = SqlIdentifiers.QuoteSqlServer(schema) + "." + SqlIdentifiers.QuoteSqlServer(table);
                    var validation = notTrusted ? "NOCHECK" : "CHECK";
                    postCreateStatements.Add($"ALTER TABLE {fullName} WITH {validation} ADD {definition};");
                    if (reader.GetBoolean(4)) postCreateStatements.Add($"ALTER TABLE {fullName} NOCHECK CONSTRAINT {SqlIdentifiers.QuoteSqlServer(name)};");
                }
                else constraints.Add(definition);
            }
        }

        const string foreignKeys = """
            SELECT fk.name, fk.delete_referential_action_desc, fk.update_referential_action_desc, fk.is_not_trusted, fk.is_not_for_replication,
                   fk.is_disabled,
                   rs.name, rt.name,
                   STRING_AGG(QUOTENAME(pc.name), N', ') WITHIN GROUP (ORDER BY fkc.constraint_column_id),
                   STRING_AGG(QUOTENAME(rc.name), N', ') WITHIN GROUP (ORDER BY fkc.constraint_column_id)
            FROM sys.foreign_keys fk
            JOIN sys.tables pt ON pt.object_id=fk.parent_object_id
            JOIN sys.schemas ps ON ps.schema_id=pt.schema_id
            JOIN sys.tables rt ON rt.object_id=fk.referenced_object_id
            JOIN sys.schemas rs ON rs.schema_id=rt.schema_id
            JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id=fk.object_id
            JOIN sys.columns pc ON pc.object_id=fkc.parent_object_id AND pc.column_id=fkc.parent_column_id
            JOIN sys.columns rc ON rc.object_id=fkc.referenced_object_id AND rc.column_id=fkc.referenced_column_id
            WHERE ps.name=@schema AND pt.name=@table
            GROUP BY fk.name,fk.delete_referential_action_desc,fk.update_referential_action_desc,fk.is_not_trusted,
                     fk.is_not_for_replication,fk.is_disabled,rs.name,rt.name
            ORDER BY fk.name
            """;
        await using (var command = new SqlCommand(foreignKeys, connection))
        {
            command.Parameters.AddWithValue("@schema", schema);
            command.Parameters.AddWithValue("@table", table);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var notTrusted = reader.GetBoolean(3);
                var notForReplication = reader.GetBoolean(4) ? " NOT FOR REPLICATION" : "";
                var referenced = SqlIdentifiers.QuoteSqlServer(reader.GetString(6)) + "." + SqlIdentifiers.QuoteSqlServer(reader.GetString(7));
                var delete = ReferentialAction(reader.GetString(1), "DELETE");
                var update = ReferentialAction(reader.GetString(2), "UPDATE");
                var name = reader.GetString(0);
                var definition = $"CONSTRAINT {SqlIdentifiers.QuoteSqlServer(name)} FOREIGN KEY{notForReplication} ({reader.GetString(8)}) REFERENCES {referenced} ({reader.GetString(9)}){delete}{update}";
                if (notTrusted || reader.GetBoolean(5))
                {
                    var fullName = SqlIdentifiers.QuoteSqlServer(schema) + "." + SqlIdentifiers.QuoteSqlServer(table);
                    var validation = notTrusted ? "NOCHECK" : "CHECK";
                    postCreateStatements.Add($"ALTER TABLE {fullName} WITH {validation} ADD {definition};");
                    if (reader.GetBoolean(5)) postCreateStatements.Add($"ALTER TABLE {fullName} NOCHECK CONSTRAINT {SqlIdentifiers.QuoteSqlServer(name)};");
                }
                else constraints.Add(definition);
            }
        }
        return constraints;
    }

    private static async Task<List<string>> ReadIndexesAsync(SqlConnection connection, string schema, string table, List<string> postCreateStatements, CancellationToken cancellationToken)
    {
        const string query = """
            SELECT i.name, i.type_desc, i.is_unique, i.has_filter, i.filter_definition, i.is_disabled,
                   STRING_AGG(CASE WHEN ic.key_ordinal>0 THEN QUOTENAME(c.name) + CASE WHEN ic.is_descending_key=1 THEN N' DESC' ELSE N' ASC' END END, N', ')
                       WITHIN GROUP (ORDER BY ic.index_column_id),
                   STRING_AGG(CASE WHEN ic.is_included_column=1 THEN QUOTENAME(c.name) END, N', ')
                       WITHIN GROUP (ORDER BY ic.index_column_id)
            FROM sys.indexes i
            JOIN sys.tables t ON t.object_id=i.object_id
            JOIN sys.schemas s ON s.schema_id=t.schema_id
            JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
            JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
            WHERE s.name=@schema AND t.name=@table AND i.index_id>0 AND i.is_primary_key=0 AND i.is_unique_constraint=0
                  AND i.is_hypothetical=0 AND i.type IN (1,2) AND i.name IS NOT NULL
            GROUP BY i.name,i.type_desc,i.is_unique,i.has_filter,i.filter_definition,i.is_disabled
            ORDER BY i.name
            """;
        var indexes = new List<string>();
        await using var command = new SqlCommand(query, connection);
        command.Parameters.AddWithValue("@schema", schema);
        command.Parameters.AddWithValue("@table", table);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var unique = reader.GetBoolean(2) ? "UNIQUE " : "";
            var clustered = reader.GetString(1) == "CLUSTERED" ? "CLUSTERED" : "NONCLUSTERED";
            var includes = reader.IsDBNull(7) ? "" : $" INCLUDE ({reader.GetString(7)})";
            var filter = reader.GetBoolean(3) && !reader.IsDBNull(4) ? $" WHERE {reader.GetString(4)}" : "";
            var name = reader.GetString(0);
            var fullName = SqlIdentifiers.QuoteSqlServer(schema) + "." + SqlIdentifiers.QuoteSqlServer(table);
            indexes.Add($"CREATE {unique}{clustered} INDEX {SqlIdentifiers.QuoteSqlServer(name)} ON {fullName} ({reader.GetString(6)}){includes}{filter};");
            if (reader.GetBoolean(5)) postCreateStatements.Add($"ALTER INDEX {SqlIdentifiers.QuoteSqlServer(name)} ON {fullName} DISABLE;");
        }
        return indexes;
    }

    private static string ReferentialAction(string action, string clause) =>
        action == "NO_ACTION" ? "" : $" ON {clause} {action.Replace('_', ' ')}";

    private sealed record ColumnInfo(
        string Name, string TypeName, string TypeSchema, bool IsUserDefined, short MaxLength, byte Precision, byte Scale,
        bool IsNullable, bool IsIdentity, string? IdentitySeed, string? IdentityIncrement, string? DefaultName,
        string? DefaultDefinition, string? ComputedDefinition, bool ComputedPersisted, string? Collation,
        bool IsRowGuid, bool IsSparse)
    {
        public string ToDdl()
        {
            var name = SqlIdentifiers.QuoteSqlServer(Name);
            if (ComputedDefinition is not null)
            {
                return $"{name} AS {ComputedDefinition}{(ComputedPersisted ? " PERSISTED" : "")}";
            }

            var value = $"{name} {FormatType()}";
            if (IsIdentity) value += $" IDENTITY({IdentitySeed ?? "1"},{IdentityIncrement ?? "1"})";
            if (IsRowGuid) value += " ROWGUIDCOL";
            if (IsSparse) value += " SPARSE";
            if (!string.IsNullOrWhiteSpace(Collation)) value += $" COLLATE {SqlIdentifiers.QuoteSqlServer(Collation)}";
            if (DefaultDefinition is not null)
            {
                value += $" CONSTRAINT {SqlIdentifiers.QuoteSqlServer(DefaultName ?? "DF_" + Name)} DEFAULT {DefaultDefinition}";
            }
            value += IsNullable ? " NULL" : " NOT NULL";
            return value;
        }

        private string FormatType()
        {
            if (IsUserDefined)
            {
                return SqlIdentifiers.QuoteSqlServer(TypeSchema) + "." + SqlIdentifiers.QuoteSqlServer(TypeName);
            }

            var type = TypeName.ToLowerInvariant();
            if (type is "varchar" or "char" or "varbinary" or "binary")
                return $"{type}({(MaxLength < 0 ? "max" : MaxLength.ToString(CultureInfo.InvariantCulture))})";
            if (type is "nvarchar" or "nchar")
                return $"{type}({(MaxLength < 0 ? "max" : (MaxLength / 2).ToString(CultureInfo.InvariantCulture))})";
            if (type is "decimal" or "numeric")
                return $"{type}({Precision.ToString(CultureInfo.InvariantCulture)},{Scale.ToString(CultureInfo.InvariantCulture)})";
            if (type is "datetime2" or "datetimeoffset" or "time")
                return $"{type}({Scale.ToString(CultureInfo.InvariantCulture)})";
            if (type == "float" && Precision is > 0 and < 53)
                return $"{type}({Precision.ToString(CultureInfo.InvariantCulture)})";
            return type;
        }
    }
}



