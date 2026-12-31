using System.Diagnostics;
using DataField42.Website.Data;
using DataField42.Website.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DataField42.Website.Services.Tracking;

/// <summary>
/// Writes one look at the master server's list into the history: which servers exist, the rounds
/// they play, and how many players were on them.
/// </summary>
/// <remarks>
/// Times are stored in the local time of the machine this runs on, which is how the existing history
/// was written and how it is read back.
/// </remarks>
public sealed class TrackingRecorder(DataField42DbContext context, TrackerSettingsStore settingsStore, RoundStartCounter roundStarts, TimeProvider timeProvider, ILogger<TrackingRecorder> logger)
{
    private static readonly TimeSpan SlowServerThreshold = TimeSpan.FromSeconds(1);

    public async Task Record(IReadOnlyList<TrackedServer> servers, CancellationToken cancellationToken)
    {
        DateTime now = timeProvider.GetLocalNow().DateTime;
        var pass = Stopwatch.StartNew();

        var settings = settingsStore.Current;

        foreach (var server in servers)
        {
            var timer = Stopwatch.StartNew();

            try
            {
                await RecordServer(server, settings, now, cancellationToken);

                // A pass should take seconds. A server that takes longer than this names the query
                // that is slow, which is how a missing index or a bad plan shows itself.
                if (timer.Elapsed > SlowServerThreshold)
                    logger.LogWarning("Recording {Ip}:{Port} took {Seconds:0.0} s", server.Ip, server.Current.HostPort, timer.Elapsed.TotalSeconds);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One server's data must not cost every other server its sample.
                logger.LogWarning(ex, "Could not record {Ip}:{Port}", server.Ip, server.Current.HostPort);
                context.ChangeTracker.Clear();
            }
        }

        await RecordSample(
            context.PlayerNumbers.Where(sample => sample.RoundId == null),
            now,
            servers.Sum(server => server.Current.PlayerCount),
            playersRaw: null,
            roundId: null,
            cancellationToken);

        logger.LogInformation("Recorded {Count} servers in {Seconds:0.0} s", servers.Count, pass.Elapsed.TotalSeconds);
    }

    private async Task RecordServer(TrackedServer tracked, TrackerSettings settings, DateTime now, CancellationToken cancellationToken)
    {
        var server = await FindOrCreateServer(tracked, cancellationToken);
        var current = tracked.Current;

        if (!roundStarts.Knows(tracked.Ip, current.HostPort))
            roundStarts.Add(tracked.Ip, current.HostPort, await LoadRoundStarts(server, tracked.RoundStartedAt, settings.Window, now, cancellationToken), settings.Window);

        if (tracked.RoundStartedAt is { } roundStart)
            roundStarts.Add(tracked.Ip, current.HostPort, [roundStart], settings.Window);

        if (settings.IsUnhealthy(roundStarts.Count(tracked.Ip, current.HostPort, settings.Window)))
        {
            await EndLastRound(server, now, cancellationToken);
            return;
        }

        if (tracked.RoundStartedAt is { } startedAt)
        {
            var round = await FindOrCreateRound(server, tracked, startedAt, cancellationToken);

            if ((round.HasHadPlayers ?? 0) == 0 && current.RealPlayerCount > 0)
            {
                round.HasHadPlayers = 1;
                await context.SaveChangesAsync(cancellationToken);
            }

            await RecordSample(
                context.PlayerNumbers.Where(sample => sample.Round != null && sample.Round.ServerId == server.Id),
                now,
                current.PlayerCount,
                current.PlayerCountNew,
                round.Id,
                cancellationToken);
        }

        if (tracked.LastFinished is { } finished)
            await FinishRound(server, finished, cancellationToken);
    }

    /// <summary>
    /// The recent round starts of a server as the history has them, for after a restart of the site.
    /// The rounds of an unhealthy server are not recorded, so its starts are taken from before it became unhealthy
    /// and moved up to the start of the round in progress, which is the last restart that is known.
    /// </summary>
    private async Task<IEnumerable<DateTime>> LoadRoundStarts(Server server, DateTime? roundStartedAt, TimeSpan window, DateTime now, CancellationToken cancellationToken)
    {
        var rounds = context.Rounds.Where(round => round.ServerId == server.Id && round.StartTime != null);
        var last = await rounds.OrderByDescending(round => round.StartTime).Select(round => new { round.EndTime, round.WinningTeamNumber }).FirstOrDefaultAsync(cancellationToken);

        // Only EndLastRound ends a round without a winner.
        var until = last is { EndTime: { } unhealthySince, WinningTeamNumber: null } ? unhealthySince : now;
        var from = until - window;
        var starts = await rounds.Where(round => round.StartTime >= from).Select(round => round.StartTime!.Value).ToListAsync(cancellationToken);

        var shift = roundStartedAt > until ? roundStartedAt.Value - until : TimeSpan.Zero;
        return starts.Select(start => start + shift);
    }

    private async Task<Server> FindOrCreateServer(TrackedServer tracked, CancellationToken cancellationToken)
    {
        int gamePort = tracked.Current.HostPort;
        var server = await context.Servers.FirstOrDefaultAsync(s => s.Ip == tracked.Ip && s.GamePort == gamePort, cancellationToken);

        if (server is null)
        {
            server = new Server { Ip = tracked.Ip, GamePort = gamePort, QueryPort = tracked.QueryPort, Name = tracked.Current.HostName };
            context.Servers.Add(server);
            await context.SaveChangesAsync(cancellationToken);
        }
        else if (server.QueryPort is null && tracked.QueryPort is not null)
        {
            server.QueryPort = tracked.QueryPort;
            await context.SaveChangesAsync(cancellationToken);
        }

        return server;
    }

    private async Task<Round> FindOrCreateRound(Server server, TrackedServer tracked, DateTime startedAt, CancellationToken cancellationToken)
    {
        var round = await context.Rounds.FirstOrDefaultAsync(r => r.ServerId == server.Id && r.StartTime == startedAt, cancellationToken);
        if (round is not null)
            return round;

        var current = tracked.Current;
        round = new Round
        {
            ServerIp = tracked.Ip,
            ServerGamePort = current.HostPort,
            ServerId = server.Id,
            StartTime = startedAt,
            MapName = current.MapName,
            ModName = current.ModName,
            GameplayMode = current.GameType,
            Team1StartTickets = tracked.StartTickets1,
            Team2StartTickets = tracked.StartTickets2,
            GameStartDelay = current.GameStartDelay,
            RoundTime = current.RoundTime,
        };
        context.Rounds.Add(round);
        await context.SaveChangesAsync(cancellationToken);
        return round;
    }

    /// <summary>
    /// Records the final figures of a round the server has completed, once. A round is finished
    /// when it has no winner yet, so seeing the same finished round again changes nothing.
    /// </summary>
    private async Task FinishRound(Server server, FinishedRound finished, CancellationToken cancellationToken)
    {
        var snapshot = finished.Snapshot;
        if (snapshot.Tickets1 is not { } tickets1 || snapshot.Tickets2 is not { } tickets2)
        {
            logger.LogDebug("The finished round of {Ip}:{Port} has no tickets; not recording it", server.Ip, server.GamePort);
            return;
        }

        var matches = await context.Rounds
            .Where(r => r.ServerId == server.Id && r.StartTime == finished.StartedAt && r.WinningTeamNumber == null)
            .OrderBy(r => r.Id)
            .Take(2)
            .ToListAsync(cancellationToken);

        // Nothing to finish, or a start time that does not name one round: leave it alone.
        if (matches.Count != 1)
            return;

        var round = matches[0];

        round.EndTime = finished.QueriedAt;
        round.Team1EndTickets = tickets1;
        round.Team2EndTickets = tickets2;
        round.RoundTime = snapshot.RoundTime;
        round.RoundTimeRemaining = snapshot.RoundTimeRemaining;
        round.WinningTeamNumber = RoundStatistics.WinningTeam(tickets1, tickets2);
        round.PlayerStats = snapshot.PlayersJson;

        await FillPlayerCounts(round, finished.QueriedAt, snapshot.RealPlayerCount, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Ends the last recorded round of a server that became unhealthy, if it is still open, since nothing else will.
    /// It gets no winner, which is how <see cref="LoadRoundStarts"/> recognises an unhealthy server.
    /// </summary>
    private async Task EndLastRound(Server server, DateTime now, CancellationToken cancellationToken)
    {
        var round = await context.Rounds.Where(r => r.ServerId == server.Id).OrderByDescending(r => r.StartTime).FirstOrDefaultAsync(cancellationToken);
        if (round is null || round.EndTime is not null)
            return;

        logger.LogInformation("{Ip}:{Port} keeps restarting; not recording its rounds", server.Ip, server.GamePort);
        round.EndTime = now;
        await FillPlayerCounts(round, now, atEnd: 0, cancellationToken);

        // Nothing is counted from here on, so the player graph must not carry the last count forward. This also saves the round.
        await RecordSample(
            context.PlayerNumbers.Where(sample => sample.Round != null && sample.Round.ServerId == server.Id),
            now,
            players: 0,
            playersRaw: null,
            round.Id,
            cancellationToken);
    }

    /// <summary>
    /// Works out how many players a round that has just ended had, from the samples taken during it
    /// and the one taken before it started.
    /// </summary>
    /// <param name="atEnd">The number of players the server reported when the round ended.</param>
    private async Task FillPlayerCounts(Round round, DateTime endedAt, int atEnd, CancellationToken cancellationToken)
    {
        var before = await context.PlayerNumbers
            .Where(sample => sample.Round != null && sample.Round.ServerId == round.ServerId && sample.RoundId < round.Id)
            .OrderByDescending(sample => sample.Id)
            .FirstOrDefaultAsync(cancellationToken);
        var during = await context.PlayerNumbers
            .Where(sample => sample.RoundId == round.Id)
            .OrderBy(sample => sample.Id)
            .ToListAsync(cancellationToken);

        int? playersBefore = before is null ? null : EffectivePlayers(before);

        round.MaximumNumberOfPlayers = RoundStatistics.MaximumPlayers([.. during.Select(EffectivePlayers)], playersBefore, atEnd);

        if (round.StartTime is { } startTime
            && RoundStatistics.AveragePlayers(startTime, endedAt, playersBefore, [.. during.Where(sample => sample.Date is not null).Select(sample => (sample.Date!.Value, EffectivePlayers(sample)))]) is { } average)
            round.AverageNumberOfPlayers = (float)average;
    }

    /// <summary>
    /// Records how many players there are, unless that is what the last two samples already say, in
    /// which case the latest is moved forward to now. A server that sits at the same number for an
    /// hour therefore costs two rows, the first and the latest, rather than sixty, and the two still
    /// say exactly when the number held.
    /// </summary>
    private async Task RecordSample(
        IQueryable<PlayerNumber> series,
        DateTime now,
        int players,
        int? playersRaw,
        int? roundId,
        CancellationToken cancellationToken)
    {
        var latest = await series.OrderByDescending(sample => sample.Id).Take(2).ToListAsync(cancellationToken);

        bool unchanged = latest.Count == 2 && latest.All(sample => sample.Players == players && EffectivePlayers(sample) == (playersRaw ?? players));

        if (unchanged)
            latest[0].Date = now;
        else
            context.PlayerNumbers.Add(new PlayerNumber { Date = now, Players = players, PlayersRaw = playersRaw, RoundId = roundId });

        await context.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// The number of players a sample stands for: the real count when it recorded one.
    /// </summary>
    private static int EffectivePlayers(PlayerNumber sample) => sample.PlayersRaw ?? sample.Players ?? 0;
}
