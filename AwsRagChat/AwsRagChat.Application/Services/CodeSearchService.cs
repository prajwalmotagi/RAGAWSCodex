using AwsRagChat.Application.DTOs;
using AwsRagChat.Application.Interfaces;
using AwsRagChat.Domain.Entities;
using Microsoft.Extensions.Logging;

namespace AwsRagChat.Application.Services;

public sealed class CodeSearchService : ICodeSearchService
{
    private const string NoCodeResultMessage = "I could not find matching code in the indexed project files.";

    private static readonly HashSet<string> SupportedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Dockerfile"
    };

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs",
        ".ts",
        ".html",
        ".css",
        ".json",
        ".yml",
        ".yaml",
        ".md",
        ".csproj",
        ".sln"
    };

    private readonly ICodeChunkingService _chunkingService;
    private readonly ICodeIndexService _codeIndexService;
    private readonly ICodeVectorSearchService _codeVectorSearchService;
    private readonly ICodeFileMetadataRepository _codeFileMetadataRepository;
    private readonly IEmbeddingService _embeddingService;
    private readonly IChatCompletionService _chatCompletionService;
    private readonly ILogger<CodeSearchService> _logger;

    public CodeSearchService(
        ICodeChunkingService chunkingService,
        ICodeIndexService codeIndexService,
        ICodeVectorSearchService codeVectorSearchService,
        ICodeFileMetadataRepository codeFileMetadataRepository,
        IEmbeddingService embeddingService,
        IChatCompletionService chatCompletionService,
        ILogger<CodeSearchService> logger)
    {
        _chunkingService = chunkingService;
        _codeIndexService = codeIndexService;
        _codeVectorSearchService = codeVectorSearchService;
        _codeFileMetadataRepository = codeFileMetadataRepository;
        _embeddingService = embeddingService;
        _chatCompletionService = chatCompletionService;
        _logger = logger;
    }

    public async Task<CodeUploadResponse> IndexFilesAsync(
        string ownerUserId,
        string? projectId,
        IReadOnlyList<CodeUploadFile> files,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            throw new ArgumentException("OwnerUserId is required.", nameof(ownerUserId));

        if (files.Count == 0)
            throw new ArgumentException("At least one source code file is required.", nameof(files));

        var normalizedProjectId = string.IsNullOrWhiteSpace(projectId)
            ? "default"
            : projectId.Trim();

        var indexedFiles = new List<CodeIndexedFileDto>();
        var totalChunks = 0;

        foreach (var file in files)
        {
            if (!IsSupportedCodeFile(file.FileName))
                throw new ArgumentException($"Unsupported code file type: {file.FileName}");

            var normalizedFilePath = NormalizePath(string.IsNullOrWhiteSpace(file.FilePath) ? file.FileName : file.FilePath);

            var deletedChunkCount = await _codeIndexService.DeleteFileChunksAsync(
                ownerUserId,
                normalizedProjectId,
                normalizedFilePath,
                cancellationToken);

            var remainingAfterDeleteCount = await WaitForFileChunksToDisappearAsync(
                ownerUserId,
                normalizedProjectId,
                normalizedFilePath,
                cancellationToken);

            _logger.LogInformation(
                "Deleted old CodeX chunks before re-index. OwnerUserId={OwnerUserId}, ProjectId={ProjectId}, FilePath={FilePath}, DeletedCount={DeletedCount}, RemainingAfterDeleteCount={RemainingAfterDeleteCount}",
                ownerUserId,
                normalizedProjectId,
                normalizedFilePath,
                deletedChunkCount,
                remainingAfterDeleteCount);

            var chunks = _chunkingService.ChunkFile(
                ownerUserId,
                normalizedProjectId,
                normalizedFilePath,
                file.Content);

            foreach (var chunk in chunks)
            {
                chunk.Embedding = await _embeddingService.GenerateEmbeddingAsync(
                    BuildEmbeddingText(chunk),
                    cancellationToken);

                await _codeIndexService.IndexAsync(
                    chunk,
                    cancellationToken);
            }

            _logger.LogInformation(
                "Indexed new CodeX chunks. OwnerUserId={OwnerUserId}, ProjectId={ProjectId}, FilePath={FilePath}, DeletedCount={DeletedCount}, RemainingAfterDeleteCount={RemainingAfterDeleteCount}, IndexedNewChunkCount={IndexedNewChunkCount}",
                ownerUserId,
                normalizedProjectId,
                normalizedFilePath,
                deletedChunkCount,
                remainingAfterDeleteCount,
                chunks.Count);

            var indexedFile = new CodeIndexedFileDto
            {
                ProjectId = normalizedProjectId,
                FilePath = normalizedFilePath,
                FileName = file.FileName,
                Language = chunks.FirstOrDefault()?.Language ?? "text",
                ChunkCount = chunks.Count
            };

            await _codeFileMetadataRepository.UpsertAsync(
                ownerUserId,
                indexedFile,
                cancellationToken);

            indexedFiles.Add(indexedFile);

            totalChunks += chunks.Count;
        }

        _logger.LogInformation(
            "CodeX indexing completed. OwnerUserId={OwnerUserId}, ProjectId={ProjectId}, FileCount={FileCount}, ChunkCount={ChunkCount}",
            ownerUserId,
            normalizedProjectId,
            files.Count,
            totalChunks);

        return new CodeUploadResponse
        {
            ProjectId = normalizedProjectId,
            FileCount = files.Count,
            ChunkCount = totalChunks,
            Files = indexedFiles,
            Message = $"Indexed {totalChunks} code chunk{(totalChunks == 1 ? string.Empty : "s")} from {files.Count} file{(files.Count == 1 ? string.Empty : "s")}."
        };
    }

    public async Task<CodeAskResponse> AskAsync(
        string ownerUserId,
        CodeAskRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            throw new ArgumentException("OwnerUserId is required.", nameof(ownerUserId));

        if (request is null)
            throw new ArgumentNullException(nameof(request));

        if (string.IsNullOrWhiteSpace(request.Question))
            throw new ArgumentException("Question is required.", nameof(request));

        var embedding = await _embeddingService.GenerateEmbeddingAsync(
            request.Question.Trim(),
            cancellationToken);

        var chunks = await _codeVectorSearchService.SearchAsync(
            ownerUserId,
            request.ProjectId,
            embedding,
            Math.Clamp(request.TopK, 1, 12),
            cancellationToken);

        if (chunks.Count == 0)
        {
            return new CodeAskResponse
            {
                Answer = NoCodeResultMessage,
                Snippets = []
            };
        }

        var answer = await _chatCompletionService.GenerateCodeAnswerAsync(
            request.Question.Trim(),
            chunks,
            cancellationToken);

        if (string.IsNullOrWhiteSpace(answer) ||
            string.Equals(answer.Trim(), NoCodeResultMessage, StringComparison.OrdinalIgnoreCase))
        {
            answer = BuildSnippetBackedAnswer(chunks);
        }

        return new CodeAskResponse
        {
            Answer = answer,
            Snippets = chunks.Select(ToDto).ToList()
        };
    }

    public async Task<IReadOnlyList<CodeIndexedFileDto>> ListIndexedFilesAsync(
        string ownerUserId,
        string projectId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            throw new ArgumentException("OwnerUserId is required.", nameof(ownerUserId));

        var normalizedProjectId = string.IsNullOrWhiteSpace(projectId)
            ? "default"
            : projectId.Trim();

        return await _codeFileMetadataRepository.ListAsync(
            ownerUserId,
            normalizedProjectId,
            cancellationToken);
    }

    public static bool IsSupportedCodeFile(string fileName)
    {
        return SupportedFileNames.Contains(fileName) ||
               SupportedExtensions.Contains(Path.GetExtension(fileName));
    }

    private static CodeSnippetDto ToDto(CodeChunk chunk)
    {
        return new CodeSnippetDto
        {
            CodeChunkId = chunk.CodeChunkId,
            ProjectId = chunk.ProjectId,
            FilePath = chunk.FilePath,
            FileName = chunk.FileName,
            Language = chunk.Language,
            ChunkType = chunk.ChunkType,
            SymbolName = chunk.SymbolName,
            StartLine = chunk.StartLine,
            EndLine = chunk.EndLine,
            Text = chunk.Text,
            Score = chunk.Score
        };
    }

    private static string BuildEmbeddingText(CodeChunk chunk)
    {
        return string.Join(
            "\n",
            [
                $"File: {chunk.FilePath}",
                $"Language: {chunk.Language}",
                $"Symbol: {chunk.SymbolName}",
                chunk.Text
            ]);
    }

    private static string NormalizePath(string path)
    {
        return path.Replace('\\', '/').Trim().TrimStart('/');
    }

    private async Task<int> WaitForFileChunksToDisappearAsync(
        string ownerUserId,
        string projectId,
        string filePath,
        CancellationToken cancellationToken)
    {
        var delayMs = 250;
        var remainingCount = 0;

        for (var attempt = 1; attempt <= 6; attempt++)
        {
            remainingCount = await _codeIndexService.CountFileChunksAsync(
                ownerUserId,
                projectId,
                filePath,
                cancellationToken);

            if (remainingCount == 0)
                return 0;

            _logger.LogInformation(
                "Waiting for old CodeX chunks to disappear. OwnerUserId={OwnerUserId}, ProjectId={ProjectId}, FilePath={FilePath}, RemainingAfterDeleteCount={RemainingAfterDeleteCount}, Attempt={Attempt}",
                ownerUserId,
                projectId,
                filePath,
                remainingCount,
                attempt);

            await Task.Delay(delayMs, cancellationToken);
            delayMs *= 2;
        }

        return remainingCount;
    }

    private static string BuildSnippetBackedAnswer(IReadOnlyList<CodeChunk> chunks)
    {
        var firstChunk = chunks[0];
        var language = string.IsNullOrWhiteSpace(firstChunk.Language)
            ? string.Empty
            : firstChunk.Language;

        return string.Join(
            "\n",
            [
                "The indexed snippets show matching code from the project.",
                string.Empty,
                $"File: {firstChunk.FilePath}",
                $"Lines: {firstChunk.StartLine}-{firstChunk.EndLine}",
                $"Language: {firstChunk.Language}",
                string.IsNullOrWhiteSpace(firstChunk.SymbolName)
                    ? "Symbol: not specified in the indexed snippet"
                    : $"Symbol: {firstChunk.SymbolName}",
                string.Empty,
                "Relevant snippet:",
                $"```{language}",
                firstChunk.Text,
                "```"
            ]);
    }
}
