using DataField42.Website.Data;
using DataField42.Website.Models;
using DataField42.Website.Security;
using DataField42.Website.Services.Admin;
using DataField42.Website.Services.Admin.Jobs;
using DataField42.Website.Services.Tracking;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DataField42.Website.Controllers;

/// <summary>
/// The admin pages: the maintenance jobs, and the file transfer between this server and the
/// workstation the collection is sorted on.
/// </summary>
[Authorize(Policy = AdminAuthentication.PolicyName)]
[Route("/Admin")]
public sealed class AdminController(
    DataField42DbContext context,
    JobRunner jobRunner,
    JobRunStore runStore,
    FileTransferService fileTransfer,
    TrackerSettingsStore trackerSettings) : Controller
{
    /// <summary>
    /// The largest upload accepted, which has to fit a full collection update.
    /// </summary>
    private const long MaxUploadSize = 32L * 1024 * 1024 * 1024;

    /// <summary>
    /// The largest upload accepted as a form post, which is buffered to a temporary file whole.
    /// </summary>
    private const long MaxFormUploadSize = 512L * 1024 * 1024;

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        ViewData["Title"] = "Admin";
        ViewData["ActiveNav"] = "Admin";

        return View(new AdminPageViewModel
        {
            Jobs = jobRunner.GetStatuses(),
            ModFolderNames = await context.Mods
                .AsNoTracking()
                .Where(mod => mod.FolderName != null)
                .OrderBy(mod => mod.FolderName)
                .Select(mod => mod.FolderName!)
                .ToListAsync(cancellationToken),
            TrackerSettings = trackerSettings.Current,
            Message = TempData["Message"] as string,
            ErrorMessage = TempData["ErrorMessage"] as string,
        });
    }

    [HttpPost("TrackerSettings")]
    [ValidateAntiForgeryToken]
    public IActionResult SaveTrackerSettings([FromForm] TrackerSettings settings)
    {
        if (ModelState.IsValid)
        {
            trackerSettings.Save(settings);
            TempData["Message"] = "Saved.";
        }
        else
        {
            TempData["ErrorMessage"] = string.Join(" ", ModelState.Values.SelectMany(value => value.Errors).Select(error => error.ErrorMessage));
        }

        return RedirectToAction(nameof(Index));
    }

    /// <summary>
    /// Starts a job. The admin pages call this with <c>fetch</c> and read the job's new state from
    /// the answer; a plain form post, from a browser without script, still redirects back.
    /// </summary>
    [HttpPost("Jobs/{jobId}/Start")]
    [ValidateAntiForgeryToken]
    public IActionResult StartJob(string jobId, [FromForm] string? mod, [FromForm] string? returnTo)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(mod))
            parameters["mod"] = mod.Trim();

        bool started = jobRunner.TryStart(jobId, parameters, out string? error);

        if (WantsJson)
            return started ? Json(jobRunner.GetStatus(jobId)) : Conflict(new { error });

        if (started)
            TempData["Message"] = "Started.";
        else
            TempData["ErrorMessage"] = error;

        return Redirect(GetSafeReturnUrl(returnTo));
    }

    [HttpPost("Jobs/{jobId}/Cancel")]
    [ValidateAntiForgeryToken]
    public IActionResult CancelJob(string jobId, [FromForm] string? returnTo)
    {
        bool cancelled = jobRunner.TryCancel(jobId);

        if (WantsJson)
            return cancelled ? Json(jobRunner.GetStatus(jobId)) : Conflict(new { error = "That job is not running." });

        if (cancelled)
            TempData["Message"] = "Stopping after the current item.";
        else
            TempData["ErrorMessage"] = "That job is not running.";

        return Redirect(GetSafeReturnUrl(returnTo));
    }

    /// <summary>
    /// The state of every job, polled by the admin pages while a job runs.
    /// </summary>
    [HttpGet("Jobs/Status")]
    public IActionResult JobStatus() => Json(jobRunner.GetStatuses());

    /// <summary>
    /// The runs of one job that are kept, newest first.
    /// </summary>
    [HttpGet("Jobs/{jobId}/Runs")]
    public async Task<IActionResult> JobRuns(string jobId, CancellationToken cancellationToken)
    {
        if (jobRunner.GetName(jobId) is not { } name)
            return NotFound();

        ViewData["Title"] = name;
        ViewData["ActiveNav"] = "Admin";

        return View(new JobRunsPageViewModel
        {
            JobId = jobId,
            JobName = name,
            Runs = await runStore.ListAsync(jobId, cancellationToken),
        });
    }

    /// <summary>
    /// The whole log of one run, as text.
    /// </summary>
    [HttpGet("Runs/{runId:int}/Log")]
    public async Task<IActionResult> RunLog(int runId, bool header = true, CancellationToken cancellationToken = default)
    {
        var run = await runStore.FindAsync(runId, cancellationToken);
        if (run is null)
            return NotFound();

        string headerLine = $"{jobRunner.GetName(run.JobId) ?? run.JobId}, started {JobRunStore.AsUtc(run.StartedUtc).ToLocalTime():yyyy-MM-dd HH:mm:ss}"
            + $", {run.State}{(run.Parameters is null ? "" : $" ({run.Parameters})")}";

        return Content($"{header}\n\n{run.Log}\n", "text/plain; charset=utf-8");
    }

    [HttpGet("FileTransfer")]
    public async Task<IActionResult> FileTransfer(CancellationToken cancellationToken)
    {
        ViewData["Title"] = "File transfer";
        ViewData["ActiveNav"] = "Admin";

        return View(new FileTransferPageViewModel
        {
            ServerFileList = ToViewModel(fileTransfer.ServerFileListInfo),
            Rules = ToViewModel(fileTransfer.RulesInfo),
            Archive = ToViewModel(fileTransfer.ArchiveInfo),
            Preview = await fileTransfer.PreviewAsync(cancellationToken),
            FileListJob = jobRunner.GetStatus("ServerFileList"),
            ApplyJob = jobRunner.GetStatus("ApplyTransfer"),
            Message = TempData["Message"] as string,
            ErrorMessage = TempData["ErrorMessage"] as string,
        });
    }

    /// <summary>
    /// Hands the stage 1 file list to the workstation.
    /// </summary>
    [HttpGet("FileTransfer/ServerFileList")]
    public IActionResult DownloadServerFileList()
    {
        if (fileTransfer.ServerFileListInfo is null)
        {
            TempData["ErrorMessage"] = "There is no file list yet. Run stage 1 first.";
            return RedirectToAction(nameof(FileTransfer));
        }

        return PhysicalFile(fileTransfer.ServerFileListPath, "application/json", FileTransferService.ServerFileListName);
    }

    /// <summary>
    /// Takes one file the workstation produced, as the plain request body, which is how the page's
    /// script uploads: a multipart form has to be read whole before the files in it can be reached,
    /// so the framework first buffers it to a temporary file the size of the upload. For an archive
    /// of several gigabytes that copy is both a second write of every byte and a demand on the
    /// temporary directory that it may not be able to meet. A plain body is written straight
    /// through, so nothing is buffered and every byte is written once.
    ///
    /// Nothing is applied here: the upload is followed by a preview, and only then by stage 2.
    /// </summary>
    [HttpPost("FileTransfer/Upload/{kind}")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(MaxUploadSize)]
    public async Task<IActionResult> UploadFile(string kind, CancellationToken cancellationToken)
    {
        if (Request.ContentLength == 0)
            return BadRequest(new { error = "The upload was empty." });

        if (await SaveUpload(kind, Request.Body, cancellationToken) is not { } name)
            return BadRequest(new { error = $"'{kind}' is not a file this page uploads." });

        return Json(new { message = $"Uploaded {name}." });
    }

    /// <summary>
    /// The same upload as a form post, for a browser without script. It buffers, so it is held to a
    /// size a temporary copy can be expected to survive; the script's upload has no such limit.
    /// </summary>
    [HttpPost("FileTransfer/Upload")]
    [ValidateAntiForgeryToken]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxFormUploadSize)]
    [RequestSizeLimit(MaxFormUploadSize)]
    public async Task<IActionResult> Upload(IFormFile? rules, IFormFile? archive, CancellationToken cancellationToken)
    {
        if (rules is null && archive is null)
        {
            TempData["ErrorMessage"] = "Choose a rules file, an archive, or both.";
            return RedirectToAction(nameof(FileTransfer));
        }

        var uploaded = new List<string>();

        foreach (var (kind, file) in new[] { ("rules", rules), ("archive", archive) })
        {
            if (file is not { Length: > 0 })
                continue;

            await using var stream = file.OpenReadStream();
            if (await SaveUpload(kind, stream, cancellationToken) is { } name)
                uploaded.Add(name);
        }

        TempData["Message"] = $"Uploaded {string.Join(" and ", uploaded)}. Review the preview below before applying.";
        return RedirectToAction(nameof(FileTransfer));
    }

    /// <summary>
    /// Writes one upload to its place in the transfer directory. <see langword="null"/> when the
    /// kind is not one of the two files the page takes.
    /// </summary>
    private async Task<string?> SaveUpload(string kind, Stream content, CancellationToken cancellationToken)
    {
        if (string.Equals(kind, "rules", StringComparison.OrdinalIgnoreCase))
        {
            await fileTransfer.SaveRulesAsync(content, cancellationToken);
            return FileTransferService.RulesName;
        }

        if (string.Equals(kind, "archive", StringComparison.OrdinalIgnoreCase))
        {
            await fileTransfer.SaveArchiveAsync(content, cancellationToken);
            return FileTransferService.ArchiveName;
        }

        return null;
    }

    /// <summary>
    /// Whether the caller is script that wants the state back, as opposed to a browser following a
    /// form post.
    /// </summary>
    private bool WantsJson =>
        Request.Headers.Accept.Any(value => value?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true);

    private static UploadedFileViewModel? ToViewModel(System.IO.FileInfo? info) =>
        info is null ? null : new UploadedFileViewModel(info.Name, info.Length, info.LastWriteTimeUtc);

    private string GetSafeReturnUrl(string? returnTo) =>
        returnTo is { Length: > 0 } && Url.IsLocalUrl(returnTo) ? returnTo : "/Admin";
}
