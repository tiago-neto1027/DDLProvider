using System.ComponentModel;
using Microsoft.Extensions.Logging;
using DatabaseDdlMcp.Config;
using DatabaseDdlMcp.Data;
using DatabaseDdlMcp.Providers;
using ModelContextProtocol.Server;

namespace DatabaseDdlMcp.Tools;

[McpServerToolType]
public sealed class DatabaseTools(
    DatabaseConfigurationService databases,
    ProviderRegistry providers,
    ILogger<DatabaseTools> logger)
{
    private const int MaximumInlineDdlCharacters = 4000;

    [McpServerTool(Name = "show_providers", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists the database engines implemented by this MCP installation.")]
    public ToolResponse<IReadOnlyList<ProviderInfo>> ShowProviders() =>
        ToolResponse<IReadOnlyList<ProviderInfo>>.Ok(providers.List());

    [McpServerTool(Name = "show_databases", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists databases configured in the local appsettings.json. Returns IDs, names and providers, never credentials.")]
    public ToolResponse<IReadOnlyList<DatabaseSummary>> ShowDatabases() =>
        ToolResponse<IReadOnlyList<DatabaseSummary>>.Ok(databases.GetDatabases()
            .Select(database => new DatabaseSummary(database.Id, database.Name, database.Provider))
            .ToArray());

    [McpServerTool(Name = "show_tables", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists table names when names is omitted. When names are supplied, returns exact-match DDL. SQL Server names must be schema-qualified; MySQL names are simple table names. Large definitions are returned as chunk instructions; use get_ddl_chunk to read them fully.")]
    public Task<ToolResponse<ObjectQueryResult>> ShowTables(
        string databaseId,
        string[]? names = null,
        CancellationToken cancellationToken = default) =>
        QueryObjectsAsync(databaseId, names, DatabaseObjectKind.Table, cancellationToken);

    [McpServerTool(Name = "show_procedures", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists stored procedure names when names is omitted. When names are supplied, returns exact-match definitions. Large definitions require get_ddl_chunk. SQL Server names must be schema-qualified; MySQL names are simple procedure names.")]
    public Task<ToolResponse<ObjectQueryResult>> ShowProcedures(
        string databaseId,
        string[]? names = null,
        CancellationToken cancellationToken = default) =>
        QueryObjectsAsync(databaseId, names, DatabaseObjectKind.Procedure, cancellationToken);

    [McpServerTool(Name = "show_functions", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists function names when names is omitted. When names are supplied, returns exact-match definitions. Large definitions require get_ddl_chunk. SQL Server names must be schema-qualified; MySQL names are simple function names.")]
    public Task<ToolResponse<ObjectQueryResult>> ShowFunctions(
        string databaseId,
        string[]? names = null,
        CancellationToken cancellationToken = default) =>
        QueryObjectsAsync(databaseId, names, DatabaseObjectKind.Function, cancellationToken);

    [McpServerTool(Name = "get_ddl_chunk", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Returns one 3000-character maximum chunk of a large database object definition. First request that object through show_tables, show_procedures or show_functions to obtain its definition hash and chunk count. chunkIndex is zero-based. If the object changed after the initial request, restart the retrieval with the new hash.")]
    public async Task<ToolResponse<DdlChunkResult>> GetDdlChunk(
        string databaseId,
        string objectType,
        string name,
        int chunkIndex,
        string expectedHash,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseKind(objectType, out var kind))
        {
            return ToolResponse<DdlChunkResult>.Fail("objectType must be table, procedure or function.");
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return ToolResponse<DdlChunkResult>.Fail("name is required.");
        }

        if (string.IsNullOrWhiteSpace(expectedHash))
        {
            return ToolResponse<DdlChunkResult>.Fail("expectedHash is required; obtain it from the corresponding show_* tool first.");
        }

        try
        {
            var (entry, provider, connectionString) = databases.ResolveDatabase(databaseId);
            var availableNames = await provider.ListObjectsAsync(connectionString, kind, cancellationToken);
            if (!availableNames.Contains(name, StringComparer.Ordinal))
            {
                return ToolResponse<DdlChunkResult>.Fail($"{kind} '{name}' was not found by exact name in database ID '{entry.Id}'.");
            }

            var ddl = await provider.GetObjectDdlAsync(connectionString, kind, name, cancellationToken);
            if (string.IsNullOrWhiteSpace(ddl))
            {
                return ToolResponse<DdlChunkResult>.Fail($"The definition for {kind.ToString().ToLowerInvariant()} '{name}' is unavailable. Check metadata permissions or whether the definition is encrypted.");
            }

            var description = DdlChunker.Describe(ddl);
            if (!string.Equals(description.Hash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                return ToolResponse<DdlChunkResult>.Fail($"The definition for '{name}' changed during retrieval. Restart by calling the corresponding show_* tool again and use its new hash.");
            }

            if (chunkIndex < 0 || chunkIndex >= description.ChunkCount)
            {
                return ToolResponse<DdlChunkResult>.Fail($"chunkIndex must be between 0 and {description.ChunkCount - 1} for this definition.");
            }

            var chunk = DdlChunker.GetChunk(ddl, chunkIndex, description);
            return ToolResponse<DdlChunkResult>.Ok(new DdlChunkResult(
                entry.Id, kind.ToString(), name, description.Hash, chunkIndex, description.ChunkCount,
                description.CharacterLength, chunk));
        }
        catch (ConfigurationException ex)
        {
            return ToolResponse<DdlChunkResult>.Fail(ex.Message);
        }
        catch (NotSupportedException ex)
        {
            return ToolResponse<DdlChunkResult>.Fail(ex.Message);
        }
        catch (Exception ex)
        {
            LogFailure("get_ddl_chunk", ex);
            return ToolResponse<DdlChunkResult>.Fail($"Could not read a DDL chunk from database ID '{databaseId}'. Check its connection, network access and metadata permissions.");
        }
    }

    private async Task<ToolResponse<ObjectQueryResult>> QueryObjectsAsync(
        string databaseId,
        string[]? requestedNames,
        DatabaseObjectKind kind,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(databaseId))
        {
            return ToolResponse<ObjectQueryResult>.Fail("databaseId is required.");
        }

        try
        {
            var (entry, provider, connectionString) = databases.ResolveDatabase(databaseId);
            var availableNames = await provider.ListObjectsAsync(connectionString, kind, cancellationToken);
            if (requestedNames is null || requestedNames.Length == 0)
            {
                var inventory = availableNames.Select(name => new DatabaseObjectInfo(name, null)).ToArray();
                return ToolResponse<ObjectQueryResult>.Ok(new ObjectQueryResult(entry.Id, kind.ToString(), "inventory", inventory, [], []));
            }

            var exactNames = new HashSet<string>(availableNames, StringComparer.Ordinal);
            var objects = new List<DatabaseObjectInfo>();
            var missing = new List<string>();
            var unavailable = new List<string>();
            var inlineDdlLength = 0;
            foreach (var name in requestedNames.Distinct(StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(name) || !exactNames.Contains(name))
                {
                    missing.Add(name ?? "");
                    continue;
                }

                var ddl = await provider.GetObjectDdlAsync(connectionString, kind, name, cancellationToken);
                if (string.IsNullOrWhiteSpace(ddl))
                {
                    unavailable.Add(name);
                    continue;
                }

                var description = DdlChunker.Describe(ddl);
                if (description.CharacterLength > DdlChunker.ChunkSize)
                {
                    objects.Add(new DatabaseObjectInfo(name, null, true, description.CharacterLength, description.Hash, description.ChunkCount));
                    continue;
                }

                inlineDdlLength += description.CharacterLength;
                objects.Add(new DatabaseObjectInfo(name, ddl));
            }

            if (inlineDdlLength > MaximumInlineDdlCharacters)
            {
                return ToolResponse<ObjectQueryResult>.Fail($"The requested DDL exceeds the {MaximumInlineDdlCharacters}-character response limit. No definitions were returned. Split the names into smaller calls; request one object at a time for large definitions.");
            }

            return ToolResponse<ObjectQueryResult>.Ok(new ObjectQueryResult(entry.Id, kind.ToString(), "ddl", objects, missing, unavailable));
        }
        catch (ConfigurationException ex)
        {
            return ToolResponse<ObjectQueryResult>.Fail(ex.Message);
        }
        catch (NotSupportedException ex)
        {
            return ToolResponse<ObjectQueryResult>.Fail(ex.Message);
        }
        catch (Exception ex)
        {
            LogFailure($"show_{kind.ToString().ToLowerInvariant()}", ex);
            return ToolResponse<ObjectQueryResult>.Fail($"Could not read {kind.ToString().ToLowerInvariant()} from database ID '{databaseId}'. Check its connection, network access and metadata permissions.");
        }
    }

    private static bool TryParseKind(string value, out DatabaseObjectKind kind)
    {
        if (string.Equals(value, "table", StringComparison.OrdinalIgnoreCase)) kind = DatabaseObjectKind.Table;
        else if (string.Equals(value, "procedure", StringComparison.OrdinalIgnoreCase)) kind = DatabaseObjectKind.Procedure;
        else if (string.Equals(value, "function", StringComparison.OrdinalIgnoreCase)) kind = DatabaseObjectKind.Function;
        else
        {
            kind = default;
            return false;
        }

        return true;
    }

    private void LogFailure(string operation, Exception exception)
    {
        var code = exception switch
        {
            Microsoft.Data.SqlClient.SqlException sqlException => sqlException.Number.ToString(),
            MySqlConnector.MySqlException mySqlException => mySqlException.Number.ToString(),
            _ => "n/a"
        };
        logger.LogWarning(
            "Database operation {Operation} failed with {ExceptionType} (provider code {ErrorCode}). Details omitted to protect connection secrets.",
            operation,
            exception.GetType().Name,
            code);
    }
}
