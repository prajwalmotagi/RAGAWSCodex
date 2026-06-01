namespace AwsRagChat.Application.DTOs;

public sealed class CodeUploadResponse
{
    public string ProjectId { get; set; } = string.Empty;

    public int FileCount { get; set; }

    public int ChunkCount { get; set; }

    public List<CodeIndexedFileDto> Files { get; set; } = [];

    public string Message { get; set; } = string.Empty;
}

public sealed class CodeIndexedFileDto
{
    public string ProjectId { get; set; } = string.Empty;

    public string FilePath { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    public string Language { get; set; } = string.Empty;

    public int ChunkCount { get; set; }
}

public sealed class CodeAskRequest
{
    public string Question { get; set; } = string.Empty;

    public string? ProjectId { get; set; }

    public int TopK { get; set; } = 8;
}

public sealed class CodeAskResponse
{
    public string Answer { get; set; } = string.Empty;

    public List<CodeSnippetDto> Snippets { get; set; } = [];
}

public sealed class CodeSnippetDto
{
    public string CodeChunkId { get; set; } = string.Empty;

    public string ProjectId { get; set; } = string.Empty;

    public string FilePath { get; set; } = string.Empty;

    public string FileName { get; set; } = string.Empty;

    public string Language { get; set; } = string.Empty;

    public string ChunkType { get; set; } = string.Empty;

    public string SymbolName { get; set; } = string.Empty;

    public int StartLine { get; set; }

    public int EndLine { get; set; }

    public string Text { get; set; } = string.Empty;

    public double Score { get; set; }
}
