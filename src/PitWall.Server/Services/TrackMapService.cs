using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PitWall.Core.LiveTiming;
using PitWall.Core.Track;
using PitWall.Server.Archive;

namespace PitWall.Server.Services;

public sealed record TrackMap(int CircuitKey, string BuiltFrom, int[][] Points, double Length);

/// <summary>
/// Circuit outlines, built from archived car positions and cached per circuit forever
/// (circuits change rarely; delete <c>tracks/</c> in the data folder to rebuild).
/// </summary>
public sealed class TrackMapService(ArchiveClient archive, PitWallOptions options, TimeProvider clock, ILogger<TrackMapService> logger)
{
    private readonly ConcurrentDictionary<int, Lazy<Task<BuildResult>>> _byCircuit = new();
    private readonly ConcurrentDictionary<int, Backoff> _retryAfter = new();
    private readonly ConcurrentDictionary<string, byte> _resolving = new();

    /// <summary>How long to wait before looking again when Formula 1 has nothing to build from.</summary>
    private static readonly TimeSpan NoDataCooldown = TimeSpan.FromMinutes(15);

    /// <summary>First and longest wait after a build that failed for a reason worth retrying.</summary>
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LongestRetry = TimeSpan.FromMinutes(5);

    /// <summary>How many archived sessions to try before giving up on a circuit for now.</summary>
    private const int MaxSources = 6;

    internal enum Outcome { Built, NoData, Failed }

    internal sealed record BuildResult(Outcome Outcome, TrackMap? Map = null);

    private sealed record Backoff(DateTimeOffset Until, bool Retrying, int Failures);

    /// <summary>
    /// The finished outline, or null with <paramref name="building"/> set while one is being
    /// made or is about to be retried. The first build of a circuit downloads a whole session's
    /// positions and can take minutes, so this never holds the request open: callers poll.
    /// <paramref name="building"/> false with no map means Formula 1 has nothing to build from yet.
    /// </summary>
    /// <param name="circuitKey">
    /// The circuit from the feed's own SessionInfo when known. A live session is not in the
    /// archive index until it has been archived, so looking it up by path would fail mid-session.
    /// </param>
    public TrackMap? TryGet(string sessionPath, int circuitKey, out bool building)
    {
        building = false;
        if (!int.TryParse(sessionPath.Split('/')[0], out var year))
        {
            return null;
        }

        if (circuitKey == 0)
        {
            // Resolving it needs the archive index; fetch that in the background and let the
            // caller poll, rather than blocking on the network inside a request.
            building = true;
            StartResolve(sessionPath, year);
            return null;
        }

        if (_retryAfter.TryGetValue(circuitKey, out var wait) && wait.Until > clock.GetUtcNow())
        {
            // A failed download is retried shortly, so the panel keeps saying "drawing"; an
            // archive with nothing in it is only checked again every quarter of an hour.
            building = wait.Retrying;
            return null;
        }

        var task = StartBuild(circuitKey, year);
        if (!task.IsCompleted)
        {
            building = true;
            return null;
        }

        var result = task.IsCompletedSuccessfully ? task.Result : new BuildResult(Outcome.Failed);
        if (task.Exception is { } error)
        {
            logger.LogWarning(error.GetBaseException(), "Track map for circuit {Circuit} failed", circuitKey);
        }

        if (result is { Outcome: Outcome.Built, Map: { } map })
        {
            _retryAfter.TryRemove(circuitKey, out _);
            return map;
        }

        _byCircuit.TryRemove(circuitKey, out _);
        if (result.Outcome == Outcome.NoData)
        {
            // A session gets archived a few hours after it runs: look again later, not on every poll.
            _retryAfter[circuitKey] = new Backoff(clock.GetUtcNow() + NoDataCooldown, Retrying: false, Failures: 0);
            return null;
        }

        // Offline for a moment, the archive slow to answer, a sign-in not loaded yet: retry soon,
        // backing off 15 s, 30 s, 1 min … up to 5 min.
        var failures = _retryAfter.TryGetValue(circuitKey, out var previous) ? previous.Failures + 1 : 1;
        var delay = TimeSpan.FromTicks(Math.Min(LongestRetry.Ticks, FirstRetry.Ticks << Math.Min(failures - 1, 8)));
        _retryAfter[circuitKey] = new Backoff(clock.GetUtcNow() + delay, Retrying: true, failures);
        building = true;
        return null;
    }

    /// <summary>Warms the cache in the background so the map is ready when the dashboard asks.</summary>
    public void Prefetch(string? sessionPath, int circuitKey)
    {
        if (sessionPath is not null)
        {
            TryGet(sessionPath, circuitKey, out _);
        }
    }

    private Task<BuildResult> StartBuild(int circuitKey, int year) =>
        _byCircuit.GetOrAdd(circuitKey, key => new Lazy<Task<BuildResult>>(() => BuildAsync(key, year))).Value;

    private void StartResolve(string sessionPath, int year)
    {
        if (!_resolving.TryAdd(sessionPath, 0))
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var key = (await archive.FindSessionAsync(sessionPath, CancellationToken.None))?.CircuitKey ?? 0;
                if (key != 0)
                {
                    _ = StartBuild(key, year);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not resolve the circuit for {Path}", sessionPath);
            }
            finally
            {
                _resolving.TryRemove(sessionPath, out _);
            }
        });
    }

    private async Task<BuildResult> BuildAsync(int circuitKey, int year)
    {
        var cacheFile = Path.Combine(options.DataDirectory, "tracks", $"{circuitKey}.json");
        if (File.Exists(cacheFile))
        {
            try
            {
                if (JsonSerializer.Deserialize<TrackMap>(await File.ReadAllTextAsync(cacheFile), JsonSerializerOptions.Web) is { Points.Length: > 0 } cached)
                {
                    return new BuildResult(Outcome.Built, cached);
                }
            }
            catch (JsonException)
            {
            }
            File.Delete(cacheFile);
        }

        var now = clock.GetUtcNow();
        var candidates = new List<ArchiveSession>();
        var unreachable = false;
        foreach (var y in new[] { year, year - 1, year - 2 })
        {
            var season = await archive.TryGetSeasonAsync(y, CancellationToken.None);
            if (season is null)
            {
                unreachable = true;
                continue;
            }
            candidates.AddRange(season.Where(s =>
                s.CircuitKey == circuitKey && s.Path is not null && s.EndUtc < now - TimeSpan.FromMinutes(30)));
        }

        // Newest first, and races before practice: more cars, more laps, cleaner loops.
        // One session failing to download is no reason not to try the next.
        foreach (var source in candidates
                     .OrderByDescending(s => s.StartUtc.Year)
                     .ThenByDescending(s => s.Type == "Race")
                     .ThenByDescending(s => s.StartUtc)
                     .Take(MaxSources))
        {
            IReadOnlyList<StreamLine>? lines;
            try
            {
                lines = await archive.TryGetStreamAsync(source.Path!, Topics.Position, CancellationToken.None);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                logger.LogWarning("Could not download positions for {Path}: {Message}", source.Path, ex.Message);
                lines = null;
            }
            if (lines is null)
            {
                unreachable = true;
                continue;
            }
            if (lines.Count == 0)
            {
                continue;
            }

            var traces = new PositionTraces();
            foreach (var line in lines)
            {
                try
                {
                    traces.AddCompressed(line.Json);
                }
                catch (Exception ex) when (ex is FormatException or JsonException or InvalidDataException)
                {
                }
            }

            var outline = traces.BuildOutline();
            if (outline is null)
            {
                logger.LogInformation("No clean lap in {Path}; trying the next session", source.Path);
                continue;
            }

            var map = new TrackMap(
                circuitKey,
                $"{source.MeetingName} {source.StartUtc.Year} · {source.Name}",
                outline.Points.Select(p => new[] { (int)Math.Round(p.X), (int)Math.Round(p.Y) }).ToArray(),
                Math.Round(outline.Length));

            Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
            await File.WriteAllTextAsync(cacheFile, JsonSerializer.Serialize(map, JsonSerializerOptions.Web));
            logger.LogInformation("Built track map for circuit {Circuit} from {Source}", circuitKey, map.BuiltFrom);
            return new BuildResult(Outcome.Built, map);
        }

        if (unreachable)
        {
            logger.LogWarning("Track map for circuit {Circuit} not built: the archive could not be reached{SignIn}; retrying",
                circuitKey, archive.NeedsSignIn ? " (it asks for an F1 TV sign-in)" : "");
            return new BuildResult(Outcome.Failed);
        }

        logger.LogInformation("No archived positions yet for circuit {Circuit} ({Count} sessions looked at)", circuitKey, candidates.Count);
        return new BuildResult(Outcome.NoData);
    }
}
