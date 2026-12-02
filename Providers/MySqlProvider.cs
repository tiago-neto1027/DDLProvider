using MySqlConnector;
using DatabaseDdlMcp.Data;

namespace DatabaseDdlMcp.Providers;

public sealed class MySqlProvider : IDatabaseProvider
{
    public string Name => "mysql";
    public string Description => "MySQL";

    public async Task<IReadOnlyList<string>> ListObjectsAsync(string connectionString, DatabaseObjectKind kind, CancellationToken cancellationToken)
    {
        var sql = kind switch
        {
            DatabaseObjectKind.Table => "SELECT TABLE_NAME FROM information_schema.tables WHERE table_schema=DATABASE() AND table_type='BASE TABLE' ORDER BY TABLE_NAME",
            DatabaseObjectKind.Procedure => "SELECT ROUTINE_NAME FROM information_schema.routines WHERE routine_schema=DATABASE() AND routine_type='PROCEDURE' ORDER BY ROUTINE_NAME",
            DatabaseObjectKind.Function => "SELECT ROUTINE_NAME FROM information_schema.routines WHERE routine_schema=DATABASE() AND routine_type='FUNCTION' ORDER BY ROUTINE_NAME",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        var results = new List<string>();
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(reader.GetString(0));
        }

        return results;
    }

    public async Task<string?> GetObjectDdlAsync(string connectionString, DatabaseObjectKind kind, string objectName, CancellationToken cancellationToken)
    {
        var safeObjectName = SqlIdentifiers.ValidateMySqlObjectName(objectName);
        var keyword = kind switch
        {
            DatabaseObjectKind.Table => "TABLE",
            DatabaseObjectKind.Procedure => "PROCEDURE",
            DatabaseObjectKind.Function => "FUNCTION",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new MySqlCommand($"SHOW CREATE {keyword} {SqlIdentifiers.QuoteMySql(safeObjectName)}", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        for (var index = 0; index < reader.FieldCount; index++)
        {
            if (reader.GetName(index).StartsWith("Create ", StringComparison.OrdinalIgnoreCase))
            {
                return reader.IsDBNull(index) ? null : reader.GetString(index);
            }
        }

        return reader.FieldCount > 1 && !reader.IsDBNull(1) ? reader.GetString(1) : null;
    }
}

