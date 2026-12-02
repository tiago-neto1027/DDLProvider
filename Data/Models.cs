namespace DatabaseDdlMcp.Data;

public enum DatabaseObjectKind
{
    Table,
    Procedure,
    Function
}

public sealed record DatabaseSummary(string Id, string Name, string Provider);
public sealed record DatabaseObjectInfo(
    string Name,
    string? Ddl,
    bool RequiresChunks = false,
    int DefinitionLength = 0,
    string? DefinitionHash = null,
    int ChunkCount = 0);
public sealed record ToolResponse<T>(bool Success, T? Data, string? Error)
{
    public static ToolResponse<T> Ok(T data) => new(true, data, null);
    public static ToolResponse<T> Fail(string error) => new(false, default, error);
}
public sealed record ProviderInfo(string Name, string Description);
public sealed record ObjectQueryResult(
    string DatabaseId,
    string ObjectType,
    string Mode,
    IReadOnlyList<DatabaseObjectInfo> Objects,
    IReadOnlyList<string> MissingNames,
    IReadOnlyList<string> UnavailableDefinitions);

public sealed record DdlChunkResult(
    string DatabaseId,
    string ObjectType,
    string Name,
    string DefinitionHash,
    int ChunkIndex,
    int ChunkCount,
    int DefinitionLength,
    string DdlChunk);
