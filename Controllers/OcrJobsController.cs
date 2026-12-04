using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using OCRServer.Models;
using OCRServer.Security;
using OCRServer.Services;
using OCRServer.Services.Jobs;

namespace OCRServer.Controllers;

/// <summary>
/// Long PDFs (hundreds of pages): submit a job, poll its status, download the result.
/// A request never waits for OCR, so proxy and client timeouts don't matter.
/// </summary>
[ApiController]
[Route("api/Ocr/jobs")]
public class OcrJobsController : ControllerBase
{
    private readonly OcrJobQueue _queue;
    private readonly ILogger<OcrJobsController> _logger;

    public OcrJobsController(OcrJobQueue queue, ILogger<OcrJobsController> logger)
    {
        _queue = queue;
        _logger = logger;
    }

    /// <summary>
    /// Starts OCR of a PDF in the background. Returns 202 with the job's status and its URL.
    /// </summary>
    [HttpPost]
    [EnableRateLimiting("ocr")]
    [ProducesResponseType(typeof(OcrJobStatusResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Submit([FromForm] OcrJobRequest request)
    {
        if (HttpContext.Items[HttpContextItemKeys.OcrClient] is not ApiKeyClient client)
            return StatusCode(500, new { error = "Client context missing." });

        var file = request.File;
        if (file == null || file.Length == 0)
            return BadRequest(new { error = "File is required and must not be empty." });

        OcrJobOutput output;
        switch (request.Output?.Trim().ToLowerInvariant())
        {
            case null or "" or "json": output = OcrJobOutput.Json; break;
            case "pdf": output = OcrJobOutput.Pdf; break;
            default: return BadRequest(new { error = "output must be 'json' or 'pdf'." });
        }

        string language;
        try
        {
            language = OcrServiceHelpers.PrepareLanguage(request.Language);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        if (!await FileTypeSniffer.IsPdfAsync(file, HttpContext.RequestAborted))
            return BadRequest(new { error = "Jobs accept PDF files only. Send images to POST /api/Ocr." });

        // Counted by the validation middleware (pdfinfo) before this action runs.
        if (HttpContext.Items[HttpContextItemKeys.OcrPageCount] is not int pageCount || pageCount <= 0)
            return BadRequest(new { error = "Could not read the PDF's page count." });

        var jobId = OcrJobQueue.NewJobId();
        var job = new OcrJob
        {
            Id = jobId,
            ClientName = client.Name,
            Output = output,
            Language = language,
            Profile = OcrServiceHelpers.ParseProfile(request.Profile),
            FileName = Path.GetFileName(file.FileName ?? "document.pdf"),
            PageCount = pageCount,
            Directory = _queue.JobDirectory(jobId),
        };

        Directory.CreateDirectory(job.Directory);
        try
        {
            await using var target = System.IO.File.Create(job.InputPath);
            await file.CopyToAsync(target, HttpContext.RequestAborted);
        }
        catch
        {
            OcrServiceHelpers.TryDeleteDirectory(job.Directory);
            throw;
        }

        switch (_queue.TryEnqueue(job))
        {
            case EnqueueOutcome.ClientLimit:
                OcrServiceHelpers.TryDeleteDirectory(job.Directory);
                HttpContext.Items[HttpContextItemKeys.OcrRejectedReason] = "job_client_limit";
                return StatusCode(StatusCodes.Status429TooManyRequests, new
                {
                    error = $"This API key already has {_queue.Options.MaxActiveJobsPerClient} job(s) waiting or running. Wait for one to finish."
                });
            case EnqueueOutcome.QueueFull:
                OcrServiceHelpers.TryDeleteDirectory(job.Directory);
                HttpContext.Items[HttpContextItemKeys.OcrRejectedReason] = "job_queue_full";
                Response.Headers.RetryAfter = "60";
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The OCR job queue is full. Try again later." });
        }

        var status = ToStatus(job);
        return Accepted(status.StatusUrl, status);
    }

    /// <summary>Status and progress of a job.</summary>
    [HttpGet("{id}")]
    [ProducesResponseType(typeof(OcrJobStatusResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Get(string id)
    {
        if (!TryFind(id, out var job))
            return NotFound(new { error = "Job not found (unknown, deleted, expired, or lost in a server restart)." });
        return Ok(ToStatus(job));
    }

    /// <summary>
    /// The result once the job has succeeded: OCR JSON (as POST /api/Ocr) or the searchable PDF.
    /// 409 while it is still running, or if it failed.
    /// </summary>
    [HttpGet("{id}/result")]
    [ProducesResponseType(typeof(OcrResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public IActionResult GetResult(string id)
    {
        if (!TryFind(id, out var job))
            return NotFound(new { error = "Job not found (unknown, deleted, expired, or lost in a server restart)." });

        if (job.Status != OcrJobStatus.Succeeded)
        {
            return Conflict(new
            {
                error = job.IsFinished ? $"The job {job.Status.ToString().ToLowerInvariant()}: {job.Error}" : "The job has not finished yet.",
                status = job.Status.ToString().ToLowerInvariant(),
            });
        }

        if (!System.IO.File.Exists(job.ResultPath))
            return NotFound(new { error = "The result file is gone." });

        // Streamed from disk; supports range requests so a large PDF download can resume.
        return job.Output == OcrJobOutput.Json
            ? PhysicalFile(job.ResultPath, "application/json")
            : PhysicalFile(job.ResultPath, "application/pdf",
                Path.GetFileNameWithoutExtension(job.FileName) + "-searchable.pdf", enableRangeProcessing: true);
    }

    /// <summary>Cancels a job if it is still going, and deletes it and its result.</summary>
    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Delete(string id)
    {
        if (!TryFind(id, out var job))
            return NotFound(new { error = "Job not found." });

        _queue.Remove(job);
        _logger.LogInformation("Job {JobId} deleted by client {Client}", job.Id, job.ClientName);
        return NoContent();
    }

    private bool TryFind(string id, out OcrJob job)
    {
        job = null!;
        return HttpContext.Items[HttpContextItemKeys.OcrClient] is ApiKeyClient client
               && _queue.TryGet(id, client.Name, out job);
    }

    private OcrJobStatusResponse ToStatus(OcrJob job)
    {
        var statusUrl = $"/api/Ocr/jobs/{job.Id}";
        return new OcrJobStatusResponse
        {
            JobId = job.Id,
            Status = job.Status.ToString().ToLowerInvariant(),
            Output = job.Output.ToString().ToLowerInvariant(),
            FileName = job.FileName,
            Language = job.Language,
            Profile = job.Profile.ToString().ToLowerInvariant(),
            PageCount = job.PageCount,
            PagesDone = job.PagesDone,
            QueuePosition = _queue.QueuePosition(job),
            FailedPages = job.FailedPages,
            Error = job.Error,
            CreatedAt = job.CreatedAt,
            StartedAt = job.StartedAt,
            CompletedAt = job.CompletedAt,
            ExpiresAt = job.CompletedAt?.AddHours(_queue.Options.RetentionHours),
            StatusUrl = statusUrl,
            ResultUrl = job.Status == OcrJobStatus.Succeeded ? statusUrl + "/result" : null,
        };
    }
}
