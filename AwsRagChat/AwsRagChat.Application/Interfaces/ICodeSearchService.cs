using AwsRagChat.Application.DTOs;
using AwsRagChat.Domain.Entities;

namespace AwsRagChat.Application.Interfaces;

public interface ICodeSearchService
{
    Task<CodeUploadResponse> IndexFilesAsync(
        string ownerUserId,
        string? projectId,
        IReadOnlyList<CodeUploadFile> files,
        CancellationToken cancellationToken = default);

    Task<CodeAskResponse> AskAsync(
        string ownerUserId,
        CodeAskRequest request,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CodeIndexedFileDto>> ListIndexedFilesAsync(
        string ownerUserId,
        string projectId,
        CancellationToken cancellationToken = default);
}

public sealed record CodeUploadFile(
    string FilePath,
    string FileName,
    string Content);
