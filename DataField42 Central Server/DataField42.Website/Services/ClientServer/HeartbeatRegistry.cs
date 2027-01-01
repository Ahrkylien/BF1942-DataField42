using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DataField42.Website.Configuration;
using Microsoft.Extensions.Options;

namespace DataField42.Website.Services.ClientServer;

/// <summary>
/// The DataField42 servers that have said they are there. A server sends a heartbeat every minute,
/// and is listed for three minutes after the last.
/// </summary>
/// <remarks>
/// The list is kept in <c>heartbeat_records.json</c> next to the file transfer's working files, in the
/// format the earlier central server wrote, since something else may read it.
/// </remarks>
public sealed partial class HeartbeatRegistry(IOptions<WebsiteOptions> options, ILogger<HeartbeatRegistry> logger)
{
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(3);

    private readonly Lock _lock = new();
    private readonly JsonFile<List<Record>> _file = new(Path.Combine(options.Value.FileTransferDirectory, "heartbeat_records.json"), logger);

    /// <summary>
    /// Notes that a server is there. What it calls its version is kept only if it looks like one, since
    /// anyone can send a heartbeat and the list is read by other programs.
    /// </summary>
    public void Store(string ip, string version)
    {
        if (!VersionPattern().IsMatch(version))
        {
            logger.LogInformation("{Ip} sent a heartbeat whose version is not a version", ip);
            return;
        }

        using (_lock.EnterScope())
        {
            var now = DateTime.Now;
            var records = _file.Value;

            // One record per server, the latest, and none that has gone quiet.
            records.RemoveAll(record => record.Ip == ip || now - ParseTime(record) > Lifetime);
            records.Add(new Record(ip, version, now.ToString(TimeFormat, CultureInfo.InvariantCulture)));

            _file.Save(records);
        }
    }

    [GeneratedRegex(@"^[0-9]{1,5}(\.[0-9]{1,5}){0,3}\z")]
    private static partial Regex VersionPattern();

    private static DateTime ParseTime(Record record) =>
        DateTime.TryParseExact(record.DateTime, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : DateTime.MinValue;

    private sealed record Record(
        [property: JsonPropertyName("ip")] string Ip,
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("datetime")] string DateTime
    );
}
