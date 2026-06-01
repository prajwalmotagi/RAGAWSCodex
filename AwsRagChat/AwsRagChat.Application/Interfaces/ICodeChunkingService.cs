using AwsRagChat.Domain.Entities;

namespace AwsRagChat.Application.Interfaces;

public interface ICodeChunkingService
{
    IReadOnlyList<CodeChunk> ChunkFile(
        string ownerUserId,
        string projectId,
        string filePath,
        string content);
}
