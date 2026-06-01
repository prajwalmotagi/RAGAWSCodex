using AwsRagChat.Domain.Entities;

namespace AwsRagChat.Application.Interfaces;

public interface ICodeVectorSearchService
{
    Task<IReadOnlyList<CodeChunk>> SearchAsync(
        string ownerUserId,
        string? projectId,
        IReadOnlyList<float> queryEmbedding,
        int topK,
        CancellationToken cancellationToken = default);
}
