using System.Security.Cryptography;
using System.Text;

namespace DatabaseDdlMcp.Data;

public sealed record DdlDescription(int CharacterLength, string Hash, int ChunkCount);

public static class DdlChunker
{
    public const int ChunkSize = 3000;

    public static DdlDescription Describe(string ddl)
    {
        var characterLength = 0;
        foreach (var _ in ddl.EnumerateRunes()) characterLength++;

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ddl)));
        var chunkCount = Math.Max(1, (int)Math.Ceiling(characterLength / (double)ChunkSize));
        return new DdlDescription(characterLength, hash, chunkCount);
    }

    public static string GetChunk(string ddl, int chunkIndex, DdlDescription description)
    {
        if (chunkIndex < 0 || chunkIndex >= description.ChunkCount)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkIndex), $"chunkIndex must be between 0 and {description.ChunkCount - 1}.");
        }

        var start = chunkIndex * ChunkSize;
        var builder = new StringBuilder(Math.Min(ChunkSize, Math.Max(0, description.CharacterLength - start)));
        var current = 0;
        foreach (var rune in ddl.EnumerateRunes())
        {
            if (current >= start && current < start + ChunkSize) builder.Append(rune.ToString());
            current++;
            if (current >= start + ChunkSize) break;
        }

        return builder.ToString();
    }
}
