using System.Text;
using AwsRagChat.Api.Security;
using AwsRagChat.Application.DTOs;
using AwsRagChat.Application.Interfaces;
using AwsRagChat.Application.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AwsRagChat.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public sealed class CodeController : ControllerBase
{
    private const long MaxCodeFileBytes = 2L * 1024L * 1024L;
    private const int MaxFileCount = 80;

    private readonly ICodeSearchService _codeSearchService;
    private readonly ILogger<CodeController> _logger;

    public CodeController(
        ICodeSearchService codeSearchService,
        ILogger<CodeController> logger)
    {
        _codeSearchService = codeSearchService;
        _logger = logger;
    }

    [HttpPost("upload")]
    [RequestSizeLimit(40L * 1024L * 1024L)]
    public async Task<ActionResult<CodeUploadResponse>> Upload(
        [FromForm] List<IFormFile> files,
        [FromForm] string? projectId,
        [FromForm] List<string>? filePaths,
        CancellationToken cancellationToken)
    {
        var userId = User.GetUserId();

        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized("User identity could not be resolved from token.");

        if (files is null || files.Count == 0)
            return BadRequest("At least one source code file is required.");

        if (files.Count > MaxFileCount)
            return BadRequest($"Upload at most {MaxFileCount} source code files at a time.");

        try
        {
            var uploadFiles = new List<CodeUploadFile>();

            for (var i = 0; i < files.Count; i++)
            {
                var file = files[i];

                if (file.Length <= 0)
                    continue;

                if (file.Length > MaxCodeFileBytes)
                    return BadRequest($"File is too large: {file.FileName}");

                if (!CodeSearchService.IsSupportedCodeFile(file.FileName))
                    return BadRequest($"Unsupported code file type: {file.FileName}");

                await using var stream = file.OpenReadStream();
                using var reader = new StreamReader(
                    stream,
                    Encoding.UTF8,
                    detectEncodingFromByteOrderMarks: true,
                    leaveOpen: false);

                var content = await reader.ReadToEndAsync(cancellationToken);
                var filePath = filePaths is not null && i < filePaths.Count && !string.IsNullOrWhiteSpace(filePaths[i])
                    ? filePaths[i]
                    : file.FileName;

                uploadFiles.Add(new CodeUploadFile(
                    filePath,
                    file.FileName,
                    content));
            }

            var response = await _codeSearchService.IndexFilesAsync(
                userId,
                projectId,
                uploadFiles,
                cancellationToken);

            return Ok(response);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (OperationCanceledException)
        {
            return StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Code upload/index failed for user {UserId}.",
                userId);

            return Problem(
                title: "Code upload failed.",
                detail: "The source files could not be indexed right now.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    [HttpPost("ask")]
    public async Task<ActionResult<CodeAskResponse>> Ask(
        [FromBody] CodeAskRequest request,
        CancellationToken cancellationToken)
    {
        var userId = User.GetUserId();

        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized("User identity could not be resolved from token.");

        if (request is null || string.IsNullOrWhiteSpace(request.Question))
            return BadRequest("Question is required.");

        try
        {
            var response = await _codeSearchService.AskAsync(
                userId,
                request,
                cancellationToken);

            return Ok(response);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (OperationCanceledException)
        {
            return StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Code question failed for user {UserId}.",
                userId);

            return Problem(
                title: "Code search failed.",
                detail: "The code question could not be processed right now.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    [HttpGet("projects/{projectId}/files")]
    public async Task<ActionResult<IReadOnlyList<CodeIndexedFileDto>>> ListProjectFiles(
        string projectId,
        CancellationToken cancellationToken)
    {
        var userId = User.GetUserId();

        if (string.IsNullOrWhiteSpace(userId))
            return Unauthorized("User identity could not be resolved from token.");

        try
        {
            var files = await _codeSearchService.ListIndexedFilesAsync(
                userId,
                projectId,
                cancellationToken);

            return Ok(files);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (OperationCanceledException)
        {
            return StatusCode(StatusCodes.Status499ClientClosedRequest);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Code indexed file listing failed for user {UserId}, project {ProjectId}.",
                userId,
                projectId);

            return Problem(
                title: "Code indexed file listing failed.",
                detail: "The indexed code files could not be loaded right now.",
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }
}
