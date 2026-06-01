using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using AwsRagChat.Application.DTOs;
using AwsRagChat.Application.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AwsRagChat.Infrastructure.Persistence;

public sealed class DynamoDbCodeFileMetadataRepository : ICodeFileMetadataRepository
{
    private const string DefaultTableName = "rag-code-files";

    private readonly IAmazonDynamoDB _dynamoDb;
    private readonly ILogger<DynamoDbCodeFileMetadataRepository> _logger;
    private readonly string _tableName;

    public DynamoDbCodeFileMetadataRepository(
        IAmazonDynamoDB dynamoDb,
        IConfiguration configuration,
        ILogger<DynamoDbCodeFileMetadataRepository> logger)
    {
        _dynamoDb = dynamoDb;
        _logger = logger;
        _tableName = configuration["CodeX:FilesTableName"] ?? DefaultTableName;
    }

    public async Task UpsertAsync(
        string ownerUserId,
        CodeIndexedFileDto file,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            throw new ArgumentException("OwnerUserId is required.", nameof(ownerUserId));

        if (string.IsNullOrWhiteSpace(file.ProjectId))
            throw new ArgumentException("ProjectId is required.", nameof(file));

        if (string.IsNullOrWhiteSpace(file.FilePath))
            throw new ArgumentException("FilePath is required.", nameof(file));

        var updatedAtUtc = DateTime.UtcNow;

        var item = new Dictionary<string, AttributeValue>
        {
            ["PK"] = new AttributeValue { S = ownerUserId },
            ["SK"] = new AttributeValue { S = BuildSortKey(file.ProjectId, file.FilePath) },
            ["OwnerUserId"] = new AttributeValue { S = ownerUserId },
            ["ProjectId"] = new AttributeValue { S = file.ProjectId },
            ["FilePath"] = new AttributeValue { S = file.FilePath },
            ["FileName"] = new AttributeValue { S = file.FileName },
            ["Language"] = new AttributeValue { S = file.Language },
            ["ChunkCount"] = new AttributeValue { N = file.ChunkCount.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            ["UpdatedAtUtc"] = new AttributeValue { S = updatedAtUtc.ToString("O") }
        };

        await _dynamoDb.PutItemAsync(
            new PutItemRequest
            {
                TableName = _tableName,
                Item = item
            },
            cancellationToken);

        _logger.LogInformation(
            "CodeX file metadata upserted. TableName={TableName}, OwnerUserId={OwnerUserId}, ProjectId={ProjectId}, FilePath={FilePath}, ChunkCount={ChunkCount}",
            _tableName,
            ownerUserId,
            file.ProjectId,
            file.FilePath,
            file.ChunkCount);
    }

    public async Task<IReadOnlyList<CodeIndexedFileDto>> ListAsync(
        string ownerUserId,
        string projectId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            throw new ArgumentException("OwnerUserId is required.", nameof(ownerUserId));

        var normalizedProjectId = string.IsNullOrWhiteSpace(projectId)
            ? "default"
            : projectId.Trim();

        var request = new QueryRequest
        {
            TableName = _tableName,
            KeyConditionExpression = "PK = :pk AND begins_with(SK, :prefix)",
            ExpressionAttributeValues = new Dictionary<string, AttributeValue>
            {
                [":pk"] = new AttributeValue { S = ownerUserId },
                [":prefix"] = new AttributeValue { S = normalizedProjectId + "#" }
            }
        };

        var files = new List<CodeIndexedFileDto>();
        QueryResponse response;

        do
        {
            response = await _dynamoDb.QueryAsync(
                request,
                cancellationToken);

            files.AddRange(response.Items.Select(Map));
            request.ExclusiveStartKey = response.LastEvaluatedKey;
        }
        while (response.LastEvaluatedKey is { Count: > 0 });

        _logger.LogInformation(
            "CodeX file metadata listed. TableName={TableName}, OwnerUserId={OwnerUserId}, ProjectId={ProjectId}, FileCount={FileCount}, TotalChunkCount={TotalChunkCount}",
            _tableName,
            ownerUserId,
            normalizedProjectId,
            files.Count,
            files.Sum(file => file.ChunkCount));

        return files
            .OrderBy(file => file.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static CodeIndexedFileDto Map(Dictionary<string, AttributeValue> item)
    {
        return new CodeIndexedFileDto
        {
            ProjectId = GetString(item, "ProjectId"),
            FilePath = GetString(item, "FilePath"),
            FileName = GetString(item, "FileName"),
            Language = GetString(item, "Language"),
            ChunkCount = GetInt(item, "ChunkCount")
        };
    }

    private static string BuildSortKey(string projectId, string filePath)
    {
        return $"{projectId.Trim()}#{NormalizePath(filePath)}";
    }

    private static string NormalizePath(string path)
    {
        return path.Replace('\\', '/').Trim().TrimStart('/');
    }

    private static string GetString(
        Dictionary<string, AttributeValue> item,
        string key)
    {
        return item.TryGetValue(key, out var value)
            ? value.S ?? string.Empty
            : string.Empty;
    }

    private static int GetInt(
        Dictionary<string, AttributeValue> item,
        string key)
    {
        return item.TryGetValue(key, out var value) &&
               int.TryParse(value.N, out var parsed)
            ? parsed
            : 0;
    }
}
