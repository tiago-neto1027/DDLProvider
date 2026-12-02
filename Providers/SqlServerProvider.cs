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
            DatabaseObjectKind.Table => "SELECT s.name + N'.' + t.name FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id WHERE t.is_ms_shipped=0 ORDER BY s.name,t.name",
            DatabaseObjectKind.Procedure => "SELECT s.name + N'.' + p.name FROM sys.procedures p JOIN sys.schemas s ON s.schema_id=p.schema_id WHERE p.is_ms_shipped=0 ORDER BY s.name,p.name",
            DatabaseObjectKind.Function => "SELECT s.name + N'.' + o.name FROM sys.objects o JOIN sys.schemas s ON s.schema_id=o.schema_id WHERE o.is_ms_shipped=0 AND o.type IN ('FN','IF','TF','FS','FT') ORDER BY s.name,o.name",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        var results = new List<string>();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(reader.GetString(0));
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

        var fullName = SqlIdentifiers.QuoteSqlServer(schema) + "." + SqlIdentifiers.QuoteSqlServer(table);
        var columns = await ReadColumnsAsync(connection, schema, table, cancellationToken);
        var constraints = await ReadConstraintsAsync(connection, schema, table, cancellationToken);
        var indexes = await ReadIndexesAsync(connection, schema, table, cancellationToken);
        var definitions = columns.Select(column => "    " + column.ToDdl()).Concat(constraints.Select(item => "    " + item));
        var script = $"CREATE TABLE {fullName}{Environment.NewLine}({Environment.NewLine}{string.Join("," + Environment.NewLine, definitions)}{Environment.NewLine});";
        if (indexes.Count > 0)
        {
            script += Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine + Environment.NewLine, indexes);
        }
        return script;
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

    private static async Task<List<string>> ReadConstraintsAsync(SqlConnection connection, string schema, string table, CancellationToken cancellationToken)
    {
        const string keys = """
            SELECT kc.name, kc.type_desc, i.type_desc,
                   STRING_AGG(QUOTENAME(c.name) + CASE WHEN ic.is_descending_key=1 THEN N' DESC' ELSE N' ASC' END, N', ')
                       WITHIN GROUP (ORDER BY ic.key_ordinal)
            FROM sys.key_constraints kc
            JOIN sys.tables t ON t.object_id=kc.parent_object_id
            JOIN sys.schemas s ON s.schema_id=t.schema_id
            JOIN sys.indexes i ON i.object_id=kc.parent_object_id AND i.index_id=kc.unique_index_id
            JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.key_ordinal>0
            JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
            WHERE s.name=@schema AND t.name=@table
            GROUP BY kc.name,kc.type_desc,i.type_desc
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
                constraints.Add($"CONSTRAINT {SqlIdentifiers.QuoteSqlServer(reader.GetString(0))} {kind}{clustered} ({reader.GetString(3)})");
            }
        }

        const string checks = """
            SELECT cc.name, cc.definition, cc.is_not_trusted, cc.is_not_for_replication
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
                _ = reader.GetBoolean(2);
                var notForReplication = reader.GetBoolean(3) ? " NOT FOR REPLICATION" : "";
                constraints.Add($"CONSTRAINT {SqlIdentifiers.QuoteSqlServer(reader.GetString(0))} CHECK{notForReplication} {reader.GetString(1)}");
            }
        }

        const string foreignKeys = """
            SELECT fk.name, fk.delete_referential_action_desc, fk.update_referential_action_desc, fk.is_not_trusted, fk.is_not_for_replication,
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
                     fk.is_not_for_replication,rs.name,rt.name
            ORDER BY fk.name
            """;
        await using (var command = new SqlCommand(foreignKeys, connection))
        {
            command.Parameters.AddWithValue("@schema", schema);
            command.Parameters.AddWithValue("@table", table);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                _ = reader.GetBoolean(3);
                var notForReplication = reader.GetBoolean(4) ? " NOT FOR REPLICATION" : "";
                var referenced = SqlIdentifiers.QuoteSqlServer(reader.GetString(5)) + "." + SqlIdentifiers.QuoteSqlServer(reader.GetString(6));
                var delete = ReferentialAction(reader.GetString(1), "DELETE");
                var update = ReferentialAction(reader.GetString(2), "UPDATE");
                constraints.Add($"CONSTRAINT {SqlIdentifiers.QuoteSqlServer(reader.GetString(0))} FOREIGN KEY{notForReplication} ({reader.GetString(7)}) REFERENCES {referenced} ({reader.GetString(8)}){delete}{update}");
            }
        }
        return constraints;
    }

    private static async Task<List<string>> ReadIndexesAsync(SqlConnection connection, string schema, string table, CancellationToken cancellationToken)
    {
        const string query = """
            SELECT i.name, i.type_desc, i.is_unique, i.has_filter, i.filter_definition,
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
            GROUP BY i.name,i.type_desc,i.is_unique,i.has_filter,i.filter_definition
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
            var includes = reader.IsDBNull(6) ? "" : $" INCLUDE ({reader.GetString(6)})";
            var filter = reader.GetBoolean(3) && !reader.IsDBNull(4) ? $" WHERE {reader.GetString(4)}" : "";
            indexes.Add($"CREATE {unique}{clustered} INDEX {SqlIdentifiers.QuoteSqlServer(reader.GetString(0))} ON {SqlIdentifiers.QuoteSqlServer(schema)}.{SqlIdentifiers.QuoteSqlServer(table)} ({reader.GetString(5)}){includes}{filter};");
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



