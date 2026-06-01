using Amazon;
using Amazon.Runtime;
using AwsRagChat.Application.DTOs;
using AwsRagChat.Application.Interfaces;
using AwsRagChat.Domain.Entities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OpenSearch.Client;
using OpenSearch.Net;
using OpenSearch.Net.Auth.AwsSigV4;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace AwsRagChat.Infrastructure.Services;

public sealed class CodeIndexService : ICodeIndexService, ICodeVectorSearchService
{
    private readonly IOpenSearchClient _client;
    private readonly string _indexName;
    private readonly ILogger<CodeIndexService> _logger;

    public CodeIndexService(
        IConfiguration configuration,
        ILogger<CodeIndexService> logger)
    {
        _logger = logger;

        var endpoint = configuration["OpenSearch:Endpoint"];
        var region = configuration["AWS:Region"] ?? "us-east-1";
        _indexName = configuration["OpenSearch:CodeIndexName"] ?? "rag-code-index";

        if (string.IsNullOrWhiteSpace(endpoint))
            throw new InvalidOperationException("OpenSearch endpoint is missing.");

        var regionEndpoint = RegionEndpoint.GetBySystemName(region);

#pragma warning disable CS0618
        var credentials = FallbackCredentialsFactory.GetCredentials();
#pragma warning restore CS0618

        var awsConnection = new AwsSigV4HttpConnection(
            credentials,
            regionEndpoint,
            service: "aoss");

        var pool = new SingleNodeConnectionPool(new Uri(endpoint));

        var settings = new ConnectionSettings(pool, awsConnection)
            .DefaultIndex(_indexName);

        _client = new OpenSearchClient(settings);
    }

    public async Task IndexAsync(
        CodeChunk chunk,
        CancellationToken cancellationToken = default)
    {
        if (chunk.Embedding.Count == 0)
            throw new InvalidOperationException("Code chunk embedding is required before indexing.");

        var document = new
        {
            codeChunkId = chunk.CodeChunkId,
            uniqueChunkKey = chunk.UniqueChunkKey,
            projectId = chunk.ProjectId,
            ownerUserId = chunk.OwnerUserId,
            filePath = chunk.FilePath,
            fileName = chunk.FileName,
            language = chunk.Language,
            chunkType = chunk.ChunkType,
            symbolName = chunk.SymbolName,
            startLine = chunk.StartLine,
            endLine = chunk.EndLine,
            text = chunk.Text,
            embedding = chunk.Embedding.ToArray(),
            createdAtUtc = chunk.CreatedAtUtc
        };

        var response = await _client.IndexAsync(
            document,
            descriptor => descriptor
                .Index(_indexName),
            cancellationToken);

        if (!response.IsValid)
        {
            _logger.LogError(
                "Code OpenSearch indexing failed. Index={IndexName}, OwnerUserId={OwnerUserId}, ProjectId={ProjectId}, FilePath={FilePath}, CodeChunkId={CodeChunkId}, UniqueChunkKey={UniqueChunkKey}, DebugInformation={DebugInformation}",
                _indexName,
                chunk.OwnerUserId,
                chunk.ProjectId,
                chunk.FilePath,
                chunk.CodeChunkId,
                chunk.UniqueChunkKey,
                response.DebugInformation);

            throw new InvalidOperationException($"Code OpenSearch indexing failed: {response.DebugInformation}");
        }

        _logger.LogInformation(
            "Indexed code chunk into OpenSearch. Index={IndexName}, OwnerUserId={OwnerUserId}, ProjectId={ProjectId}, FilePath={FilePath}, CodeChunkId={CodeChunkId}, UniqueChunkKey={UniqueChunkKey}",
            _indexName,
            chunk.OwnerUserId,
            chunk.ProjectId,
            chunk.FilePath,
            chunk.CodeChunkId,
            chunk.UniqueChunkKey);
    }

    public async Task<IReadOnlyList<CodeChunk>> SearchAsync(
        string ownerUserId,
        string? projectId,
        IReadOnlyList<float> queryEmbedding,
        int topK,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            throw new ArgumentException("OwnerUserId is required.", nameof(ownerUserId));

        if (queryEmbedding.Count == 0)
            throw new ArgumentException("Query embedding is required.", nameof(queryEmbedding));

        var normalizedTopK = Math.Clamp(topK, 1, 25);
        var candidateCount = Math.Min(normalizedTopK * 5, 50);
        var normalizedProjectId = projectId?.Trim();

        var requestBody = new
        {
            size = candidateCount,
            _source = new[]
            {
                "codeChunkId",
                "uniqueChunkKey",
                "projectId",
                "ownerUserId",
                "filePath",
                "fileName",
                "language",
                "chunkType",
                "symbolName",
                "startLine",
                "endLine",
                "text",
                "createdAtUtc"
            },
            query = new
            {
                knn = new Dictionary<string, object>
                {
                    ["embedding"] = new
                    {
                        vector = queryEmbedding.ToArray(),
                        k = candidateCount
                    }
                }
            }
        };

        var json = JsonSerializer.Serialize(requestBody);
        var stopwatch = Stopwatch.StartNew();

        var response = await _client.LowLevel.SearchAsync<StringResponse>(
            _indexName,
            PostData.String(json));
        stopwatch.Stop();

        if (!response.Success)
            throw new InvalidOperationException($"Code OpenSearch kNN search failed: {response.DebugInformation}");

        var rawResults = ParseSearchResults(response.Body);
        var ownerProjectMatches = rawResults
            .Where(chunk =>
                string.Equals(chunk.OwnerUserId, ownerUserId, StringComparison.Ordinal) &&
                (string.IsNullOrWhiteSpace(normalizedProjectId) ||
                 string.Equals(chunk.ProjectId, normalizedProjectId, StringComparison.Ordinal)))
            .ToList();
        var filteredResults = ownerProjectMatches
            .Take(normalizedTopK)
            .ToList();

        _logger.LogInformation(
            "Code OpenSearch vector search completed. Index={IndexName}, OwnerUserId={OwnerUserId}, ProjectId={ProjectId}, RawOpenSearchHitCount={RawOpenSearchHitCount}, FilteredByOwnerProjectCount={FilteredByOwnerProjectCount}, ReturnedCodeChunkCount={ReturnedCodeChunkCount}, DurationMs={DurationMs}",
            _indexName,
            ownerUserId,
            normalizedProjectId ?? "(all)",
            rawResults.Count,
            ownerProjectMatches.Count,
            filteredResults.Count,
            stopwatch.ElapsedMilliseconds);

        return filteredResults;
    }

    public async Task<int> DeleteFileChunksAsync(
        string ownerUserId,
        string projectId,
        string filePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            throw new ArgumentException("OwnerUserId is required.", nameof(ownerUserId));

        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("FilePath is required.", nameof(filePath));

        var normalizedProjectId = string.IsNullOrWhiteSpace(projectId)
            ? "default"
            : projectId.Trim();
        var normalizedFilePath = NormalizePath(filePath);

        try
        {
            var hits = await SearchCodeMetadataHitsAsync(
                ownerUserId,
                normalizedProjectId,
                normalizedFilePath,
                cancellationToken);
            var matchingHits = hits
                .Where(hit =>
                    !string.IsNullOrWhiteSpace(hit.OpenSearchDocumentId) &&
                    string.Equals(hit.Chunk.OwnerUserId, ownerUserId, StringComparison.Ordinal) &&
                    string.Equals(hit.Chunk.ProjectId, normalizedProjectId, StringComparison.Ordinal) &&
                    string.Equals(NormalizePath(hit.Chunk.FilePath), normalizedFilePath, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var deletedCount = 0;

            foreach (var hit in matchingHits)
            {
                var response = await _client.DeleteAsync<object>(
                    hit.OpenSearchDocumentId,
                    descriptor => descriptor.Index(_indexName),
                    cancellationToken);

                if (!response.IsValid)
                {
                    _logger.LogError(
                        "Code OpenSearch delete failed. Index={IndexName}, OwnerUserId={OwnerUserId}, ProjectId={ProjectId}, FilePath={FilePath}, OpenSearchDocumentId={OpenSearchDocumentId}, DebugInformation={DebugInformation}",
                        _indexName,
                        ownerUserId,
                        normalizedProjectId,
                        normalizedFilePath,
                        hit.OpenSearchDocumentId,
                        response.DebugInformation);

                    throw new InvalidOperationException($"Code OpenSearch delete failed: {response.DebugInformation}");
                }

                deletedCount++;
            }

            _logger.LogInformation(
                "CodeX old chunks deleted. Index={IndexName}, OwnerUserId={OwnerUserId}, ProjectId={ProjectId}, FilePath={FilePath}, MatchedChunkCount={MatchedChunkCount}, DeletedChunkCount={DeletedChunkCount}",
                _indexName,
                ownerUserId,
                normalizedProjectId,
                normalizedFilePath,
                matchingHits.Count,
                deletedCount);

            return deletedCount;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "CodeX old chunk deletion failed. Index={IndexName}, OwnerUserId={OwnerUserId}, ProjectId={ProjectId}, FilePath={FilePath}",
                _indexName,
                ownerUserId,
                normalizedProjectId,
                normalizedFilePath);

            throw;
        }
    }

    public async Task<int> CountFileChunksAsync(
        string ownerUserId,
        string projectId,
        string filePath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            throw new ArgumentException("OwnerUserId is required.", nameof(ownerUserId));

        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("FilePath is required.", nameof(filePath));

        var normalizedProjectId = string.IsNullOrWhiteSpace(projectId)
            ? "default"
            : projectId.Trim();
        var normalizedFilePath = NormalizePath(filePath);

        var hits = await SearchCodeMetadataHitsAsync(
            ownerUserId,
            normalizedProjectId,
            normalizedFilePath,
            cancellationToken);

        var distinctCount = hits
            .Select(hit => hit.Chunk)
            .Where(chunk =>
                string.Equals(chunk.OwnerUserId, ownerUserId, StringComparison.Ordinal) &&
                string.Equals(chunk.ProjectId, normalizedProjectId, StringComparison.Ordinal) &&
                string.Equals(NormalizePath(chunk.FilePath), normalizedFilePath, StringComparison.OrdinalIgnoreCase))
            .Select(GetStableChunkCountKey)
            .Distinct(StringComparer.Ordinal)
            .Count();

        _logger.LogInformation(
            "CodeX file chunk count checked. IndexName={IndexName}, OwnerUserId={OwnerUserId}, ProjectId={ProjectId}, FilePath={FilePath}, RawHitCountFetched={RawHitCountFetched}, DistinctUniqueChunkKeyCount={DistinctUniqueChunkKeyCount}",
            _indexName,
            ownerUserId,
            normalizedProjectId,
            normalizedFilePath,
            hits.Count,
            distinctCount);

        if (hits.Count > distinctCount)
        {
            _logger.LogWarning(
                "Duplicate CodeX chunks detected during file count. IndexName={IndexName}, OwnerUserId={OwnerUserId}, ProjectId={ProjectId}, FilePath={FilePath}, RawHitCountFetched={RawHitCountFetched}, DistinctUniqueChunkKeyCount={DistinctUniqueChunkKeyCount}",
                _indexName,
                ownerUserId,
                normalizedProjectId,
                normalizedFilePath,
                hits.Count,
                distinctCount);
        }

        return distinctCount;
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

        var stopwatch = Stopwatch.StartNew();
        var rawHits = await SearchCodeMetadataHitsAsync(
            ownerUserId,
            normalizedProjectId,
            filePath: null,
            cancellationToken);
        stopwatch.Stop();

        var matchingChunks = rawHits
            .Select(hit => hit.Chunk)
            .Where(chunk =>
                string.Equals(chunk.OwnerUserId, ownerUserId, StringComparison.Ordinal) &&
                string.Equals(chunk.ProjectId, normalizedProjectId, StringComparison.Ordinal))
            .ToList();

        var files = matchingChunks
            .Where(chunk => !string.IsNullOrWhiteSpace(chunk.FilePath))
            .GroupBy(chunk => NormalizePath(chunk.FilePath), StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var first = group.First();
                var distinctChunkCount = group
                    .Select(GetStableChunkCountKey)
                    .Distinct(StringComparer.Ordinal)
                    .Count();

                return new CodeIndexedFileDto
                {
                    ProjectId = first.ProjectId,
                    FilePath = first.FilePath,
                    FileName = string.IsNullOrWhiteSpace(first.FileName)
                        ? Path.GetFileName(first.FilePath)
                        : first.FileName,
                    Language = first.Language,
                    ChunkCount = distinctChunkCount
                };
            })
            .OrderBy(file => file.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _logger.LogInformation(
            "Code indexed files listed. IndexName={IndexName}, OwnerUserId={OwnerUserId}, ProjectId={ProjectId}, RawHitCountFetched={RawHitCountFetched}, MatchedOwnerProjectCount={MatchedOwnerProjectCount}, DistinctFileCount={DistinctFileCount}, TotalChunkCount={TotalChunkCount}, DistinctUniqueChunkKeyCount={DistinctUniqueChunkKeyCount}, DurationMs={DurationMs}",
            _indexName,
            ownerUserId,
            normalizedProjectId,
            rawHits.Count,
            matchingChunks.Count,
            files.Count,
            matchingChunks.Count,
            files.Sum(file => file.ChunkCount),
            stopwatch.ElapsedMilliseconds);

        var distinctUniqueChunkKeyCount = files.Sum(file => file.ChunkCount);

        if (matchingChunks.Count > distinctUniqueChunkKeyCount)
        {
            _logger.LogWarning(
                "Duplicate CodeX chunks detected during indexed file listing. IndexName={IndexName}, OwnerUserId={OwnerUserId}, ProjectId={ProjectId}, RawHitCountFetched={RawHitCountFetched}, MatchedOwnerProjectCount={MatchedOwnerProjectCount}, DistinctUniqueChunkKeyCount={DistinctUniqueChunkKeyCount}",
                _indexName,
                ownerUserId,
                normalizedProjectId,
                rawHits.Count,
                matchingChunks.Count,
                distinctUniqueChunkKeyCount);
        }

        return files;
    }

    private async Task<IReadOnlyList<CodeSearchHit>> SearchCodeMetadataHitsAsync(
        string ownerUserId,
        string projectId,
        string? filePath,
        CancellationToken cancellationToken)
    {
        const int pageSize = 1000;
        const int maxMetadataHits = 50000;

        var allHits = new List<CodeSearchHit>();
        var offset = 0;

        while (allHits.Count < maxMetadataHits)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var filters = new List<object>
            {
                BuildAnyTermFilter("ownerUserId", ownerUserId),
                BuildAnyTermFilter("projectId", projectId)
            };

            if (!string.IsNullOrWhiteSpace(filePath))
                filters.Add(BuildAnyTermFilter("filePath", filePath.Trim()));

            var requestBody = new
            {
                from = offset,
                size = pageSize,
                track_total_hits = true,
                _source = new[]
                {
                    "codeChunkId",
                    "uniqueChunkKey",
                    "projectId",
                    "ownerUserId",
                    "filePath",
                    "fileName",
                    "language",
                    "chunkType",
                    "symbolName",
                    "startLine",
                    "endLine",
                    "text",
                    "createdAtUtc"
                },
                query = new
                {
                    @bool = new
                    {
                        filter = filters
                    }
                }
            };

            var json = JsonSerializer.Serialize(requestBody);

            var response = await _client.LowLevel.SearchAsync<StringResponse>(
                _indexName,
                PostData.String(json));

            if (!response.Success)
                throw new InvalidOperationException($"Code OpenSearch metadata search failed: {response.DebugInformation}");

            var pageHits = ParseSearchHits(response.Body);

            if (pageHits.Count == 0)
                break;

            allHits.AddRange(pageHits);

            if (pageHits.Count < pageSize)
                break;

            offset += pageSize;
        }

        return allHits;
    }

    private static object BuildTermFilter(string fieldName, object value)
    {
        return new
        {
            term = new Dictionary<string, object>
            {
                [fieldName] = value
            }
        };
    }

    private static object BuildAnyTermFilter(string fieldName, string value)
    {
        return new
        {
            @bool = new
            {
                should = new object[]
                {
                    BuildTermFilter(fieldName, value),
                    BuildTermFilter(fieldName + ".keyword", value)
                },
                minimum_should_match = 1
            }
        };
    }

    private static IReadOnlyList<CodeChunk> ParseSearchResults(string json)
    {
        return ParseSearchHits(json)
            .Select(hit => hit.Chunk)
            .ToList();
    }

    private static IReadOnlyList<CodeSearchHit> ParseSearchHits(string json)
    {
        var hits = new List<CodeSearchHit>();

        using var document = JsonDocument.Parse(json);

        if (!document.RootElement.TryGetProperty("hits", out var hitsRoot) ||
            !hitsRoot.TryGetProperty("hits", out var hitsArray))
        {
            return hits;
        }

        foreach (var hit in hitsArray.EnumerateArray())
        {
            if (!hit.TryGetProperty("_source", out var source))
                continue;

            var chunk = new CodeChunk
            {
                CodeChunkId = GetString(source, "codeChunkId"),
                UniqueChunkKey = GetString(source, "uniqueChunkKey"),
                ProjectId = GetString(source, "projectId"),
                OwnerUserId = GetString(source, "ownerUserId"),
                FilePath = GetString(source, "filePath"),
                FileName = GetString(source, "fileName"),
                Language = GetString(source, "language"),
                ChunkType = GetString(source, "chunkType"),
                SymbolName = GetString(source, "symbolName"),
                StartLine = GetInt(source, "startLine"),
                EndLine = GetInt(source, "endLine"),
                Text = GetString(source, "text"),
                CreatedAtUtc = GetDateTime(source, "createdAtUtc"),
                Score = hit.TryGetProperty("_score", out var score) && score.TryGetDouble(out var parsedScore)
                    ? parsedScore
                    : 0
            };

            var openSearchDocumentId = hit.TryGetProperty("_id", out var id)
                ? id.GetString() ?? string.Empty
                : string.Empty;

            hits.Add(new CodeSearchHit(openSearchDocumentId, chunk));
        }

        return hits;
    }

    private static string GetString(JsonElement source, string propertyName)
    {
        return source.TryGetProperty(propertyName, out var value)
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static int GetInt(JsonElement source, string propertyName)
    {
        return source.TryGetProperty(propertyName, out var value) && value.TryGetInt32(out var number)
            ? number
            : 0;
    }

    private static DateTime GetDateTime(JsonElement source, string propertyName)
    {
        if (!source.TryGetProperty(propertyName, out var value))
            return DateTime.UtcNow;

        return DateTime.TryParse(
            value.GetString(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : DateTime.UtcNow;
    }

    private static string NormalizePath(string path)
    {
        return path.Replace('\\', '/').Trim().TrimStart('/');
    }

    private static string GetStableChunkCountKey(CodeChunk chunk)
    {
        if (!string.IsNullOrWhiteSpace(chunk.UniqueChunkKey))
            return chunk.UniqueChunkKey;

        return string.Join(
            ":",
            chunk.OwnerUserId,
            chunk.ProjectId,
            NormalizePath(chunk.FilePath),
            chunk.CodeChunkId);
    }

    private sealed record CodeSearchHit(
        string OpenSearchDocumentId,
        CodeChunk Chunk);
}
