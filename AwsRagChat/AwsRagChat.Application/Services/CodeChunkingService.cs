using System.Text.RegularExpressions;
using AwsRagChat.Application.Interfaces;
using AwsRagChat.Domain.Entities;

namespace AwsRagChat.Application.Services;

public sealed class CodeChunkingService : ICodeChunkingService
{
    private const int MaxChunkLines = 90;
    private const int MinChunkLines = 6;

    public IReadOnlyList<CodeChunk> ChunkFile(
        string ownerUserId,
        string projectId,
        string filePath,
        string content)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            throw new ArgumentException("OwnerUserId is required.", nameof(ownerUserId));

        if (string.IsNullOrWhiteSpace(projectId))
            throw new ArgumentException("ProjectId is required.", nameof(projectId));

        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("File path is required.", nameof(filePath));

        if (string.IsNullOrWhiteSpace(content))
            return [];

        var normalizedPath = NormalizePath(filePath);
        var fileName = Path.GetFileName(normalizedPath);
        var language = DetectLanguage(fileName);
        var lines = NormalizeNewlines(content).Split('\n');
        var anchors = BuildAnchors(language, lines);

        if (anchors.Count == 0)
            anchors.Add(new CodeAnchor(0, "file", Path.GetFileNameWithoutExtension(fileName)));

        var chunks = new List<CodeChunk>();

        for (var i = 0; i < anchors.Count; i++)
        {
            var start = anchors[i].LineIndex;
            var nextAnchor = i + 1 < anchors.Count
                ? anchors[i + 1].LineIndex
                : lines.Length;
            var endExclusive = Math.Max(start + 1, nextAnchor);

            AddWindowedChunks(
                chunks,
                ownerUserId,
                projectId,
                normalizedPath,
                fileName,
                language,
                anchors[i],
                lines,
                start,
                endExclusive);
        }

        return chunks;
    }

    private static void AddWindowedChunks(
        List<CodeChunk> chunks,
        string ownerUserId,
        string projectId,
        string filePath,
        string fileName,
        string language,
        CodeAnchor anchor,
        IReadOnlyList<string> lines,
        int startInclusive,
        int endExclusive)
    {
        var windowStart = startInclusive;
        var part = 1;

        while (windowStart < endExclusive)
        {
            var windowEnd = Math.Min(windowStart + MaxChunkLines, endExclusive);

            if (windowEnd - windowStart < MinChunkLines && chunks.Count > 0)
            {
                windowEnd = endExclusive;
            }

            var text = string.Join('\n', lines.Skip(windowStart).Take(windowEnd - windowStart)).Trim();

            if (!string.IsNullOrWhiteSpace(text))
            {
                chunks.Add(new CodeChunk
                {
                    CodeChunkId = CreateChunkId(projectId, filePath, windowStart + 1, windowEnd),
                    UniqueChunkKey = CreateUniqueChunkKey(ownerUserId, projectId, filePath, chunks.Count + 1),
                    ProjectId = projectId,
                    OwnerUserId = ownerUserId,
                    FilePath = filePath,
                    FileName = fileName,
                    Language = language,
                    ChunkType = anchor.ChunkType,
                    SymbolName = part == 1 ? anchor.SymbolName : $"{anchor.SymbolName} part {part}",
                    StartLine = windowStart + 1,
                    EndLine = windowEnd,
                    Text = text,
                    CreatedAtUtc = DateTime.UtcNow
                });
            }

            windowStart = windowEnd;
            part++;
        }
    }

    private static List<CodeAnchor> BuildAnchors(string language, IReadOnlyList<string> lines)
    {
        var anchors = new List<CodeAnchor>();

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            var anchor = language switch
            {
                "csharp" => MatchCSharp(line, i),
                "typescript" => MatchTypeScript(line, i),
                "html" => MatchHtml(line, i),
                "css" => MatchCss(line, i),
                "json" => i == 0 ? new CodeAnchor(i, "json", "json document") : null,
                "yaml" => MatchYaml(line, i),
                "markdown" => MatchMarkdown(line, i),
                "xml" => i == 0 ? new CodeAnchor(i, "xml", "xml document") : null,
                "dockerfile" => MatchDockerfile(line, i),
                _ => null
            };

            if (anchor is not null)
                anchors.Add(anchor);
        }

        return anchors
            .DistinctBy(anchor => anchor.LineIndex)
            .OrderBy(anchor => anchor.LineIndex)
            .ToList();
    }

    private static CodeAnchor? MatchCSharp(string line, int index)
    {
        var classMatch = Regex.Match(line, @"\b(class|interface|record|struct|enum)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)");
        if (classMatch.Success)
            return new CodeAnchor(index, classMatch.Groups[1].Value, classMatch.Groups["name"].Value);

        var methodMatch = Regex.Match(line, @"\b(?:public|private|protected|internal|static|async|sealed|override|virtual|partial|\s)+\s*(?:[\w<>\[\],.?]+\s+)+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\(");
        return methodMatch.Success
            ? new CodeAnchor(index, "method", methodMatch.Groups["name"].Value)
            : null;
    }

    private static CodeAnchor? MatchTypeScript(string line, int index)
    {
        var classMatch = Regex.Match(line, @"\b(class|interface|type|enum)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)");
        if (classMatch.Success)
            return new CodeAnchor(index, classMatch.Groups[1].Value, classMatch.Groups["name"].Value);

        var functionMatch = Regex.Match(line, @"\b(function|const|let|readonly)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*(?:=|\()");
        if (functionMatch.Success)
            return new CodeAnchor(index, "function", functionMatch.Groups["name"].Value);

        var decoratorMatch = Regex.Match(line, @"@(Component|Injectable|Directive|Pipe|NgModule)\b");
        return decoratorMatch.Success
            ? new CodeAnchor(index, decoratorMatch.Groups[1].Value.ToLowerInvariant(), decoratorMatch.Groups[1].Value)
            : null;
    }

    private static CodeAnchor? MatchHtml(string line, int index)
    {
        var match = Regex.Match(line, @"^<(?<tag>[a-zA-Z][\w-]*)(\s|>|$)");
        return match.Success
            ? new CodeAnchor(index, "html-block", match.Groups["tag"].Value)
            : null;
    }

    private static CodeAnchor? MatchCss(string line, int index)
    {
        if (!line.EndsWith('{'))
            return null;

        var selector = line.TrimEnd('{').Trim();
        return string.IsNullOrWhiteSpace(selector)
            ? null
            : new CodeAnchor(index, "css-rule", selector);
    }

    private static CodeAnchor? MatchYaml(string line, int index)
    {
        var match = Regex.Match(line, @"^(?<key>[A-Za-z0-9_.-]+):");
        return match.Success
            ? new CodeAnchor(index, "yaml-block", match.Groups["key"].Value)
            : null;
    }

    private static CodeAnchor? MatchMarkdown(string line, int index)
    {
        var match = Regex.Match(line, @"^(#+)\s+(?<heading>.+)$");
        return match.Success
            ? new CodeAnchor(index, "markdown-section", match.Groups["heading"].Value)
            : null;
    }

    private static CodeAnchor? MatchDockerfile(string line, int index)
    {
        var match = Regex.Match(line, @"^(FROM|RUN|COPY|CMD|ENTRYPOINT|ENV|ARG|WORKDIR)\b", RegexOptions.IgnoreCase);
        return match.Success
            ? new CodeAnchor(index, "docker-step", match.Groups[1].Value.ToUpperInvariant())
            : null;
    }

    private static string DetectLanguage(string fileName)
    {
        if (fileName.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase))
            return "dockerfile";

        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".cs" => "csharp",
            ".ts" => "typescript",
            ".html" => "html",
            ".css" => "css",
            ".json" => "json",
            ".yml" or ".yaml" => "yaml",
            ".md" => "markdown",
            ".csproj" or ".sln" => "xml",
            _ => "text"
        };
    }

    private static string NormalizePath(string path)
    {
        return path.Replace('\\', '/').Trim().TrimStart('/');
    }

    private static string NormalizeNewlines(string content)
    {
        return content.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    private static string CreateChunkId(
        string projectId,
        string filePath,
        int startLine,
        int endLine)
    {
        var raw = $"{projectId}|{filePath}|{startLine}|{endLine}";
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw)));
    }

    private static string CreateUniqueChunkKey(
        string ownerUserId,
        string projectId,
        string filePath,
        int chunkOrder)
    {
        return $"{ownerUserId}:{projectId}:{NormalizePath(filePath)}:{chunkOrder}";
    }

    private sealed record CodeAnchor(
        int LineIndex,
        string ChunkType,
        string SymbolName);
}
