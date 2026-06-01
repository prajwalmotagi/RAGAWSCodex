using AwsRagChat.Domain.Entities;
using AwsRagChat.Application.DTOs;

namespace AwsRagChat.Application.Interfaces;

public interface ICodeIndexService
{
    Task IndexAsync(
        CodeChunk chunk,
        CancellationToken cancellationToken = default);

    Task<int> DeleteFileChunksAsync(
        string ownerUserId,
        string projectId,
        string filePath,
        CancellationToken cancellationToken = default);

    Task<int> CountFileChunksAsync(
        string ownerUserId,
        string projectId,
        string filePath,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CodeIndexedFileDto>> ListIndexedFilesAsync(
        string ownerUserId,
        string projectId,
        CancellationToken cancellationToken = default);
}
