using System.Text.Json;
using DataField42.Website.Configuration;
using Microsoft.Extensions.Options;

namespace DataField42.Website.Services.Tracking;

/// <summary>
/// Keeps the <see cref="TrackerSettings"/> in <c>tracker_settings.json</c>, next to the file transfer's working files. Without that file the defaults apply.
/// </summary>
public sealed class TrackerSettingsStore
{
    private readonly string _path;

    /// <exception cref="JsonException">The file is there but cannot be read as settings.</exception>
    public TrackerSettingsStore(IOptions<WebsiteOptions> options)
    {
        _path = Path.Combine(options.Value.FileTransferDirectory, "tracker_settings.json");
        Current = File.Exists(_path) ? JsonSerializer.Deserialize<TrackerSettings>(File.ReadAllText(_path))! : new TrackerSettings();
    }

    public TrackerSettings Current { get; private set; }

    /// <exception cref="IOException">The file cannot be written; the settings are then left as they were.</exception>
    public void Save(TrackerSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, JsonSerializer.Serialize(settings));
        Current = settings;
    }
}
