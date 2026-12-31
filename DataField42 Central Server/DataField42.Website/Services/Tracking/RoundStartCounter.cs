using System.Collections.Concurrent;

namespace DataField42.Website.Services.Tracking;

/// <summary>
/// Remembers when each server recently started a round, which is how a server that keeps crashing is recognised: every restart starts one.
/// </summary>
/// <remarks>
/// It also counts the rounds of an unhealthy server, which are not recorded, so the server becomes healthy again once it stops restarting.
/// </remarks>
public sealed class RoundStartCounter(TimeProvider timeProvider)
{
    private readonly ConcurrentDictionary<(string Ip, int GamePort), DateTime[]> _startsByServer = [];

    public bool Knows(string ip, int gamePort) => _startsByServer.ContainsKey((ip, gamePort));

    /// <summary>
    /// Adds round starts of a server, of which the ones already known are ignored, and forgets those before <paramref name="window"/>.
    /// </summary>
    public void Add(string ip, int gamePort, IEnumerable<DateTime> starts, TimeSpan window)
    {
        var windowStart = WindowStart(window);
        _startsByServer[(ip, gamePort)] = [.. _startsByServer.GetValueOrDefault((ip, gamePort), []).Union(starts).Where(start => start >= windowStart)];
    }

    public int Count(string ip, int gamePort, TimeSpan window)
    {
        var windowStart = WindowStart(window);
        return _startsByServer.GetValueOrDefault((ip, gamePort), []).Count(start => start >= windowStart);
    }

    private DateTime WindowStart(TimeSpan window) => timeProvider.GetLocalNow().DateTime - window;
}
