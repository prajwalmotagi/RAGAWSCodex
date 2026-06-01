namespace AwsRagChat.Domain.Entities;

public sealed class CodeChunk
{
    public string CodeChunkId { get; set; } = string.Empty;

    public string UniqueChunkKey { get; set; } = string.Empty;

    public string ProjectId { get; set; } = string.Empty;

    public string OwnerUserId { get; set; } = string.Empty;

    public string FilePath { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    public string Language { get; set; } = string.Empty;

    public string ChunkType { get; set; } = string.Empty;

    public string SymbolName { get; set; } = string.Empty;

    public int StartLine { get; set; }

    public int EndLine { get; set; }

    public string Text { get; set; } = string.Empty;

    public List<float> Embedding { get; set; } = [];

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public double Score { get; set; }
}
