using DataField42.Website.Configuration;
using Microsoft.Extensions.Options;

namespace DataField42.Website.Services.Tracking;

/// <summary>
/// Remembers when each server started a round in the past 24 hours, which is how a server that keeps crashing is recognised: every restart starts one.
/// </summary>
/// <remarks>
/// The rounds of an unhealthy server are not in the history, so the starts are kept in <c>round_starts.json</c>, next to the file transfer's working files,
/// for after a restart of the site. Only the tracker adds to it, so there is one writer.
/// </remarks>
public sealed class RoundStartCounter(IOptions<WebsiteOptions> options, TimeProvider timeProvider, ILogger<RoundStartCounter> logger)
{
    /// <summary>
    /// The longest window <see cref="TrackerSettings.WindowMinutes"/> allows, so that a changed window counts right at once.
    /// </summary>
    private static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    private readonly JsonFile<Dictionary<string, DateTime[]>> _startsByServer = new(Path.Combine(options.Value.FileTransferDirectory, "round_starts.json"), logger);

    /// <summary>
    /// Adds the start of the round each server is playing, of which the ones already known are ignored, and forgets those older than 24 hours.
    /// </summary>
    public void Add(IEnumerable<TrackedServer> servers)
    {
        var oldest = StartOf(Retention);
        var current = servers.Where(server => server.RoundStartedAt is not null).Select(server => (Key: Key(server.Ip, server.Current.HostPort), Start: server.RoundStartedAt!.Value));

        _startsByServer.Save(_startsByServer.Value
            .SelectMany(server => server.Value.Select(start => (server.Key, Start: start)))
            .Union(current)
            .Where(entry => entry.Start >= oldest)
            .GroupBy(entry => entry.Key, entry => entry.Start)
            .ToDictionary(server => server.Key, server => server.ToArray()));
    }

    public int Count(string ip, int gamePort, TimeSpan window)
    {
        var windowStart = StartOf(window);
        return _startsByServer.Value.GetValueOrDefault(Key(ip, gamePort), []).Count(start => start >= windowStart);
    }

    private DateTime StartOf(TimeSpan window) => timeProvider.GetLocalNow().DateTime - window;

    private static string Key(string ip, int gamePort) => $"{ip}:{gamePort}";
}
