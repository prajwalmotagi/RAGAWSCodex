using AwsRagChat.Application.DTOs;

namespace AwsRagChat.Application.Interfaces;

public interface ICodeFileMetadataRepository
{
    Task UpsertAsync(
        string ownerUserId,
        CodeIndexedFileDto file,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CodeIndexedFileDto>> ListAsync(
        string ownerUserId,
        string projectId,
        CancellationToken cancellationToken = default);
}
