using System.IO.Compression;
using Microsoft.Extensions.Options;
using System.Text.Json;
using DataField42.Website.Configuration;
using DataField42.Website.Services.Admin.Jobs;

namespace DataField42.Website.Services.Admin;

/// <summary>
/// Synchronises the collection on this server with the copy kept on a workstation, which is where
/// maps are actually sorted and repackaged.
///
/// The work is split into five stages, of which this server runs two. Stage 1 lists what this
/// server holds. Stages 3 to 5 run on the workstation: it lists its own files, compares the two
/// lists into a set of rules, and packs the files this server is missing. Stage 2, back here,
/// applies those rules and unpacks that archive.
///
/// Doing it this way means the bulk of the collection is never transferred: a map that was only
/// renamed or moved is renamed or moved in place, and only genuinely new files are uploaded.
/// </summary>
public sealed class FileTransferService(IOptions<WebsiteOptions> options, ChecksumRepository checksums, ILogger<FileTransferService> logger)
{
    /// <summary>
    /// The file list this server produces in stage 1 and the workstation compares against.
    /// </summary>
    public const string ServerFileListName = "server.json";

    /// <summary>
    /// The rules the workstation produces in stage 4.
    /// </summary>
    public const string RulesName = "rules.json";

    /// <summary>
    /// The archive of new files the workstation produces in stage 5.
    /// </summary>
    public const string ArchiveName = "newFiles.zip";

    private readonly WebsiteOptions _options = options.Value;

    public string WorkingDirectory => _options.FileTransferDirectory;

    public string ServerFileListPath => Path.Combine(WorkingDirectory, ServerFileListName);

    public string RulesPath => Path.Combine(WorkingDirectory, RulesName);

    public string ArchivePath => Path.Combine(WorkingDirectory, ArchiveName);

    public System.IO.FileInfo? ServerFileListInfo => ToFileInfo(ServerFileListPath);

    public System.IO.FileInfo? RulesInfo => ToFileInfo(RulesPath);

    public System.IO.FileInfo? ArchiveInfo => ToFileInfo(ArchivePath);

    /// <summary>
    /// Stage 1: walks the mods directory and writes the file list the workstation compares
    /// against. Checksumming every file is what takes the time, so progress is reported per file.
    /// </summary>
    public async Task BuildServerFileListAsync(JobContext jobContext, CancellationToken cancellationToken)
    {
        string modsDirectory = _options.ModsDirectory;
        if (!Directory.Exists(modsDirectory))
            throw new DirectoryNotFoundException($"The mods directory '{modsDirectory}' does not exist.");

        jobContext.BeginStep("Counting files");
        var files = Directory.EnumerateFiles(modsDirectory, "*", SearchOption.AllDirectories).ToList();

        jobContext.BeginStep($"Checksumming {TextFormatting.Count(files.Count, "file")}", files.Count);

        var root = new FileTreeFolder(null);
        foreach (var path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string relativePath = Path.GetRelativePath(modsDirectory, path);
            var folder = root.GetOrAddFolder(Path.GetDirectoryName(relativePath));

            var info = new System.IO.FileInfo(path);
            folder.Files.Add(new FileTreeFile(
                info.Name,
                await checksums.GetAsync(path, cancellationToken),
                info.Length,
                ToUnixSeconds(info.LastWriteTime)));

            jobContext.Advance();
        }

        jobContext.BeginStep("Writing the file list");
        Directory.CreateDirectory(WorkingDirectory);

        await using var stream = File.Create(ServerFileListPath);
        await JsonSerializer.SerializeAsync(stream, root.ToJson(), cancellationToken: cancellationToken);

        jobContext.Log($"Wrote {ServerFileListName}: {TextFormatting.Count(files.Count, "file")}.");
    }

    /// <summary>
    /// Stores an uploaded rule set, replacing any previous one.
    /// </summary>
    public Task SaveRulesAsync(Stream content, CancellationToken cancellationToken) => SaveUploadAsync(RulesPath, content, cancellationToken);

    /// <summary>
    /// Stores an uploaded archive of new files, replacing any previous one.
    /// </summary>
    public Task SaveArchiveAsync(Stream content, CancellationToken cancellationToken) => SaveUploadAsync(ArchivePath, content, cancellationToken);

    /// <summary>
    /// Writes an upload next to where it belongs and moves it into place only once it has arrived
    /// whole. An upload is read straight from the request as it comes in, and the archive takes
    /// minutes, so a connection that breaks off halfway would otherwise leave a truncated file
    /// where a usable one was.
    /// </summary>
    private static async Task SaveUploadAsync(string path, Stream content, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string partialPath = $"{path}.part";

        try
        {
            await using (var stream = File.Create(partialPath))
                await content.CopyToAsync(stream, cancellationToken);

            File.Move(partialPath, path, overwrite: true);
        }
        catch
        {
            TryDelete(partialPath);
            throw;
        }
    }

    /// <summary>
    /// Removes a file that is only in the way, where failing to remove it is not worth failing over:
    /// what is left behind is written over or ignored the next time round.
    /// </summary>
    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Reads the uploaded rules and checks them against the collection and the uploaded archive, so a
    /// rule set built against a different state of the collection is caught before it is applied
    /// rather than halfway through. <see langword="null"/> when no rules have been uploaded.
    /// </summary>
    public async Task<TransferPreview?> PreviewAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(RulesPath))
            return null;

        var archive = ReadArchive();
        DateTime? appliedUtc = GetMarkerUtc(AppliedMarkerPath);
        bool unfinished = appliedUtc is null && GetMarkerUtc(ApplyingMarkerPath) is not null;
        var rules = new List<TransferRule>();
        var issues = new List<TransferIssue>();

        try
        {
            rules = await ReadRulesAsync(cancellationToken);

            // Rules that have been applied, whole or in part, cannot be checked against the
            // collection again: it has moved on, and they would all look wrong.
            if (appliedUtc is null && !unfinished)
                issues.AddRange(TransferValidator.Validate(rules, _options.ModsDirectory, path => File.Exists(Path.Combine(_options.ModsDirectory, path)), archive));

            if (unfinished)
                issues.Add(new TransferIssue(
                    TransferIssueSeverity.Warning,
                    null,
                    "",
                    "An earlier apply stopped before it finished, so the rules have already changed part of the collection and cannot be checked against it. "
                        + "Applying again runs them over the state that apply left: the ones already carried out are reported as errors in the log and skipped, and the archive is unpacked again."));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            issues.Add(new TransferIssue(TransferIssueSeverity.Error, null, "", $"The rules cannot be read: {ex.Message}"));
        }

        return new TransferPreview
        {
            Rules = rules,
            Archive = archive,
            Issues = issues,
            AppliedUtc = appliedUtc,
            UploadedUtc = RulesInfo?.LastWriteTimeUtc ?? DateTime.UtcNow,
            LastWrite = path => ToFileInfo(Path.Combine(_options.ModsDirectory, path))?.LastWriteTime,
        };
    }

    /// <summary>
    /// When one of the markers beside the uploads was written, or <see langword="null"/> when it is
    /// not there or is older than the newest upload: uploading anything makes both markers stale,
    /// which is what starts the next transfer from the beginning.
    /// </summary>
    private DateTime? GetMarkerUtc(string path)
    {
        var marker = ToFileInfo(path);
        if (marker is null)
            return null;

        var newestUpload = new[] { RulesInfo?.LastWriteTimeUtc, ArchiveInfo?.LastWriteTimeUtc }.Max();
        return newestUpload is null || marker.LastWriteTimeUtc >= newestUpload ? marker.LastWriteTimeUtc : null;
    }

    /// <summary>
    /// Written when an apply finishes.
    /// </summary>
    private string AppliedMarkerPath => Path.Combine(WorkingDirectory, "applied.txt");

    /// <summary>
    /// Written when an apply begins and removed when it finishes, so one that stops partway leaves
    /// it behind and the next preview knows the collection was already changed in part.
    /// </summary>
    private string ApplyingMarkerPath => Path.Combine(WorkingDirectory, "applying.txt");

    /// <summary>
    /// Stage 2: applies the uploaded rules and unpacks the uploaded archive.
    ///
    /// The order matters and is the order the rules were written in: a move frees the place a
    /// later copy needs, and the dates of added files are set only after the archive has been
    /// unpacked, because unpacking overwrites them with the archive's own.
    /// </summary>
    public async Task ApplyAsync(JobContext jobContext, CancellationToken cancellationToken)
    {
        // The same check the preview shows, run again: nothing is changed unless the rules are free of
        // errors, whatever asked for them to be applied.
        var plan = await PreviewAsync(cancellationToken)
            ?? throw new InvalidOperationException("There are no rules to apply. Upload a rules file first.");
        if (plan.BlockedReason is { } reason)
            throw new InvalidOperationException(reason);

        var rules = plan.Rules;

        string modsDirectory = _options.ModsDirectory;

        Directory.CreateDirectory(WorkingDirectory);
        await File.WriteAllTextAsync(ApplyingMarkerPath, DateTime.UtcNow.ToString("O"), cancellationToken);

        jobContext.BeginStep("Creating folders");
        foreach (var rule in rules)
        {
            string? target = rule.Kind switch
            {
                TransferRuleKind.Add => rule.Path,
                TransferRuleKind.Move or TransferRuleKind.Copy => rule.DestinationPath,
                _ => null,
            };

            if (target is null)
                continue;

            string? directory = Path.GetDirectoryName(Path.Combine(modsDirectory, target));
            if (directory is not null && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
                jobContext.Log($"Created {directory}");
            }
        }

        jobContext.BeginStep($"Applying {TextFormatting.Count(rules.Count, "rule")}", rules.Count);

        foreach (var rule in rules)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ApplyRule(rule, modsDirectory, jobContext);
            jobContext.Advance();
        }

        if (File.Exists(ArchivePath))
            ExtractArchive(modsDirectory, jobContext, cancellationToken);
        else
            jobContext.Log($"No {ArchiveName} was uploaded, so no new files were added.");

        jobContext.BeginStep("Setting the dates of added files");
        foreach (var rule in rules.Where(rule => rule.Kind == TransferRuleKind.Add && rule.ModifiedDate.HasValue))
            TrySetLastWriteTime(Path.Combine(modsDirectory, rule.Path), rule.ModifiedDate!.Value, jobContext);

        await File.WriteAllTextAsync(AppliedMarkerPath, DateTime.UtcNow.ToString("O"), cancellationToken);
        TryDelete(ApplyingMarkerPath);
        jobContext.Log("Done.");
    }

    private void ApplyRule(TransferRule rule, string modsDirectory, JobContext jobContext)
    {
        string source = Path.Combine(modsDirectory, rule.Path);
        string? destination = rule.DestinationPath is null ? null : Path.Combine(modsDirectory, rule.DestinationPath);

        switch (rule.Kind)
        {
            case TransferRuleKind.Move when destination is not null:
                if (File.Exists(destination))
                    jobContext.Log($"ERROR: cannot move {rule.Path}, something is already at {rule.DestinationPath}");
                else if (!File.Exists(source))
                    jobContext.Log($"ERROR: cannot move {rule.Path}, it is not there");
                else
                    Move(source, destination, rule, jobContext);
                break;

            case TransferRuleKind.Copy when destination is not null:
                if (File.Exists(destination))
                    jobContext.Log($"ERROR: cannot copy {rule.Path}, something is already at {rule.DestinationPath}");
                else if (!File.Exists(source))
                    jobContext.Log($"ERROR: cannot copy {rule.Path}, it is not there");
                else
                    Copy(source, destination, rule, jobContext);
                break;

            case TransferRuleKind.Delete:
                if (!File.Exists(source))
                    jobContext.Log($"ERROR: cannot delete {rule.Path}, it is not there");
                else
                    Delete(source, rule, jobContext);
                break;

            case TransferRuleKind.ChangeModifiedDate when rule.ModifiedDate.HasValue:
                TrySetLastWriteTime(source, rule.ModifiedDate.Value, jobContext);
                break;

            case TransferRuleKind.Add:
                // Added files come out of the archive, which is unpacked after the rules.
                break;

            case TransferRuleKind.Unknown:
                jobContext.Log($"ERROR: unknown rule '{rule.RawKind}' for {rule.Path}, skipped");
                break;
        }
    }

    private void Move(string source, string destination, TransferRule rule, JobContext jobContext)
    {
        try
        {
            File.Move(source, destination);
            jobContext.Log($"Moved {rule.Path} to {rule.DestinationPath}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not move {Source} to {Destination}", source, destination);
            jobContext.Log($"ERROR: cannot move {rule.Path} to {rule.DestinationPath}: {ex.Message}");
        }
    }

    private void Copy(string source, string destination, TransferRule rule, JobContext jobContext)
    {
        try
        {
            File.Copy(source, destination);
            File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
            jobContext.Log($"Copied {rule.Path} to {rule.DestinationPath}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not copy {Source} to {Destination}", source, destination);
            jobContext.Log($"ERROR: cannot copy {rule.Path} to {rule.DestinationPath}: {ex.Message}");
        }
    }

    private void Delete(string path, TransferRule rule, JobContext jobContext)
    {
        try
        {
            File.Delete(path);
            jobContext.Log($"Deleted {rule.Path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete {Path}", path);
            jobContext.Log($"ERROR: cannot delete {rule.Path}: {ex.Message}");
        }
    }

    private void TrySetLastWriteTime(string path, DateTime modified, JobContext jobContext)
    {
        try
        {
            if (File.Exists(path))
                File.SetLastWriteTime(path, modified);
            else
                jobContext.Log($"ERROR: cannot set the date of {path}, it is not there");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            logger.LogWarning(ex, "Could not set the modified date of {Path}", path);
        }
    }

    /// <summary>
    /// Unpacks the uploaded archive over the collection. Each entry's date is taken from the
    /// archive, which is the closest thing to the file's real date that a zip carries.
    /// </summary>
    private void ExtractArchive(string modsDirectory, JobContext jobContext, CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(ArchivePath);
        jobContext.BeginStep($"Unpacking {TextFormatting.Count(archive.Entries.Count, "file")}", archive.Entries.Count);

        string root = Path.GetFullPath(modsDirectory);

        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (entry.FullName.EndsWith('/'))
            {
                jobContext.Advance();
                continue;
            }

            string destination = Path.GetFullPath(Path.Combine(root, entry.FullName));

            // An archive entry naming a path outside the collection would write anywhere on the
            // server, so it is refused rather than followed.
            if (!destination.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                jobContext.Log($"ERROR: refused {entry.FullName}, it points outside the mods directory");
                jobContext.Advance();
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            Extract(entry, destination, jobContext);

            jobContext.Advance();
        }
    }

    /// <summary>
    /// Unpacks one entry over whatever is in its place.
    ///
    /// The entry's contents are copied into a file created here rather than unpacked with
    /// <see cref="ZipFileExtensions.ExtractToFile(ZipArchiveEntry, string, bool)"/>, which gives the
    /// new file the permissions the archive recorded for it. An archive built on Windows can carry a
    /// mode with no write bit, and on a network share that becomes a read-only file: unwritable, so
    /// every later transfer fails on it as well. A file created here is writable like any other.
    ///
    /// A file that cannot be written is reported and the rest of the archive is unpacked anyway, the
    /// same way a rule that cannot be applied is: one file among thousands is no reason to abandon
    /// the transfer halfway.
    /// </summary>
    private void Extract(ZipArchiveEntry entry, string destination, JobContext jobContext)
    {
        try
        {
            using (var source = entry.Open())
            using (var target = File.Create(destination))
                source.CopyTo(target);

            File.SetLastWriteTime(destination, entry.LastWriteTime.DateTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not unpack {Entry} to {Destination}", entry.FullName, destination);
            jobContext.Log($"ERROR: cannot unpack {entry.FullName}: {ex.Message}");
        }
    }

    private async Task<List<TransferRule>> ReadRulesAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(RulesPath))
            return [];

        await using var stream = File.OpenRead(RulesPath);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"'{RulesName}' does not contain a list of rules.");

        return [.. document.RootElement.EnumerateArray().Select(ParseRule)];
    }

    /// <summary>
    /// Parses one rule. Paths are written as lists of path segments, which keeps them free of any
    /// question about which separator the two sides use.
    /// </summary>
    private static TransferRule ParseRule(JsonElement element)
    {
        // Something that is not a rule at all is kept as an unknown one, so that it is reported
        // rather than silently left out.
        TransferRule NotARule()
        {
            string text = element.GetRawText();
            return new TransferRule(TransferRuleKind.Unknown, text.Length > 120 ? text[..120] + "..." : text, null, null) { RawKind = "not a rule" };
        }

        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() < 2 || element[0].ValueKind != JsonValueKind.String)
            return NotARule();

        string rawKind = element[0].GetString() ?? "";
        string? path = ReadPath(element[1]);
        if (path is null)
            return NotARule();

        // A part a rule is missing reads as nothing, and is reported for that rule by the check, which
        // says what is missing rather than that the whole rule is not understood.
        T? Part<T>(int position, Func<JsonElement, T?> read) => element.GetArrayLength() > position ? read(element[position]) : default;

        return rawKind switch
        {
            "delete" => new TransferRule(TransferRuleKind.Delete, path, null, null) { RawKind = rawKind },
            "move" => new TransferRule(TransferRuleKind.Move, path, Part(2, ReadPath), null) { RawKind = rawKind },
            "copy" => new TransferRule(TransferRuleKind.Copy, path, Part(2, ReadPath), null) { RawKind = rawKind },
            "change modified date" => new TransferRule(TransferRuleKind.ChangeModifiedDate, path, null, Part(2, ReadDate)) { RawKind = rawKind },
            "add" => new TransferRule(TransferRuleKind.Add, path, null, Part(2, ReadDate)) { RawKind = rawKind },
            _ => new TransferRule(TransferRuleKind.Unknown, path, null, null) { RawKind = rawKind },
        };
    }

    private static string? ReadPath(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array)
            return element.ValueKind == JsonValueKind.String ? element.GetString() : null;

        var segments = element.EnumerateArray().Select(segment => segment.GetString()).ToList();
        return segments.Any(segment => segment is null) ? null : string.Join('/', segments);
    }

    private static DateTime? ReadDate(JsonElement element) =>
        element.ValueKind == JsonValueKind.Number
            ? DateTimeOffset.FromUnixTimeSeconds((long)element.GetDouble()).LocalDateTime
            : null;

    /// <summary>
    /// What the uploaded archive holds, or that it is not there or cannot be read.
    /// </summary>
    private TransferArchive ReadArchive()
    {
        if (!File.Exists(ArchivePath))
            return TransferArchive.NotUploaded;

        try
        {
            using var archive = ZipFile.OpenRead(ArchivePath);
            return new TransferArchive(
                true,
                null,
                archive.Entries
                    .Where(entry => !entry.FullName.EndsWith('/') && !entry.FullName.EndsWith('\\'))
                    .Select(entry => entry.FullName.Replace('\\', '/'))
                    .ToHashSet(StringComparer.Ordinal),
                new System.IO.FileInfo(ArchivePath).Length);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            logger.LogWarning(ex, "Could not read the uploaded archive");
            return new TransferArchive(true, ex.Message, new HashSet<string>());
        }
    }

    private static System.IO.FileInfo? ToFileInfo(string path) => File.Exists(path) ? new System.IO.FileInfo(path) : null;

    private static long ToUnixSeconds(DateTime value) => new DateTimeOffset(value).ToUnixTimeSeconds();

    /// <summary>
    /// One file in the list stage 1 writes.
    /// </summary>
    private sealed record FileTreeFile(string Name, string Crc, long Size, long ModifiedUnixSeconds)
    {
        public object?[] ToJson() => [Name, Crc, Size, ModifiedUnixSeconds];
    }

    /// <summary>
    /// One folder in the list stage 1 writes. The format is the one the workstation's own tooling
    /// reads: <c>[name, files, folders]</c>, with a null name at the root.
    /// </summary>
    private sealed class FileTreeFolder(string? name)
    {
        private readonly Dictionary<string, FileTreeFolder> _folders = new(StringComparer.Ordinal);

        public List<FileTreeFile> Files { get; } = [];

        public FileTreeFolder GetOrAddFolder(string? relativeDirectory)
        {
            if (string.IsNullOrEmpty(relativeDirectory) || relativeDirectory == ".")
                return this;

            var current = this;
            foreach (var segment in relativeDirectory.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (segment.Length == 0)
                    continue;

                if (!current._folders.TryGetValue(segment, out var child))
                {
                    child = new FileTreeFolder(segment);
                    current._folders[segment] = child;
                }

                current = child;
            }

            return current;
        }

        public object?[] ToJson() =>
        [
            name,
            Files.Select(file => file.ToJson()).ToList(),
            _folders.Values.Select(folder => folder.ToJson()).ToList(),
        ];
    }
}
