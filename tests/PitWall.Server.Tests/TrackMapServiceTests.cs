using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using PitWall.Core.LiveTiming;
using PitWall.Server;
using PitWall.Server.Archive;
using PitWall.Server.Auth;
using PitWall.Server.Services;

namespace PitWall.Server.Tests;

public sealed class TrackMapServiceTests : IDisposable
{
    private const int Circuit = 150;
    private const string SessionPath = "2025/2025-11-30_Qatar_Grand_Prix/2025-11-30_Race/";

    private readonly string _data = Path.Combine(Path.GetTempPath(), "pitwall-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeArchive _handler = new();
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 11, 28, 23, 0, 0, TimeSpan.Zero));
    private readonly TrackMapService _tracks;

    public TrackMapServiceTests()
    {
        var options = new PitWallOptions { DataDirectory = _data };
        var archive = new ArchiveClient(new HttpClient(_handler), new TokenStore(_data), options);
        _tracks = new TrackMapService(archive, options, _clock, NullLogger<TrackMapService>.Instance);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_data, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Builds_the_outline_from_an_archived_session()
    {
        var map = await PollAsync(TimeSpan.FromSeconds(1));

        Assert.NotNull(map);
        Assert.Equal(Circuit, map.CircuitKey);
        Assert.Equal(600, map.Points.Length);
        Assert.True(File.Exists(Path.Combine(_data, "tracks", $"{Circuit}.json")));
    }

    [Fact]
    public async Task A_failed_download_keeps_the_panel_waiting_and_retries_soon()
    {
        _handler.Offline = true;

        // While the archive cannot be reached, the panel must keep saying "drawing" (202),
        // never "nothing to build from" (204), and nothing must be built.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            Assert.Null(_tracks.TryGet(SessionPath, Circuit, out var building));
            Assert.True(building);
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Assert.True(_handler.Requests > 0);

        // Back online: within a few minutes of backoff the outline arrives — not 15 minutes.
        _handler.Offline = false;
        var map = await PollAsync(TimeSpan.FromSeconds(10), advance: TimeSpan.FromSeconds(10), limit: TimeSpan.FromMinutes(6));
        Assert.NotNull(map);
    }

    [Fact]
    public async Task A_circuit_with_no_archived_sessions_says_so()
    {
        _handler.Sessions = false;

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        bool building;
        do
        {
            Assert.Null(_tracks.TryGet(SessionPath, Circuit, out building));
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        while (building && DateTime.UtcNow < deadline);

        Assert.False(building);
    }

    /// <summary>Asks like the dashboard does, moving the clock on between asks.</summary>
    private async Task<TrackMap?> PollAsync(TimeSpan wall, TimeSpan? advance = null, TimeSpan? limit = null)
    {
        var deadline = DateTime.UtcNow + wall + TimeSpan.FromSeconds(10);
        var moved = TimeSpan.Zero;
        while (DateTime.UtcNow < deadline)
        {
            if (_tracks.TryGet(SessionPath, Circuit, out _) is { } map)
            {
                return map;
            }
            await Task.Delay(20, TestContext.Current.CancellationToken);
            if (advance is { } step && moved < (limit ?? TimeSpan.MaxValue))
            {
                _clock.Advance(step);
                moved += step;
            }
        }
        return null;
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>A stand-in for livetiming.formula1.com/static with one archived Lusail race.</summary>
    private sealed class FakeArchive : HttpMessageHandler
    {
        private int _requests;

        public volatile bool Offline;
        public volatile bool Sessions = true;

        public int Requests => _requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            if (Offline)
            {
                throw new HttpRequestException("No such host is known.");
            }

            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/2025/Index.json", StringComparison.Ordinal) && Sessions)
            {
                return Ok(Index);
            }
            if (path.EndsWith("/Index.json", StringComparison.Ordinal))
            {
                return Ok("""{"Year":0,"Meetings":[]}""");
            }
            if (path.EndsWith($"/{SessionPath}Position.z.jsonStream", StringComparison.Ordinal))
            {
                return Ok(PositionStream.Value);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        }

        private static Task<HttpResponseMessage> Ok(string body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("﻿" + body, Encoding.UTF8) });

        private static readonly string Index = $$"""
            {"Year":2025,"Meetings":[{"Key":1275,"Name":"Qatar Grand Prix","Location":"Lusail",
              "Country":{"Code":"QAT"},"Circuit":{"Key":{{Circuit}},"ShortName":"Lusail"},
              "Sessions":[{"Key":9999,"Type":"Race","Name":"Race","StartDate":"2025-11-30T19:00:00",
                "EndDate":"2025-11-30T21:00:00","GmtOffset":"03:00:00","Path":"{{SessionPath}}"}]}]}
            """;

        /// <summary>Two cars lapping an oval five times, as Position.z lines.</summary>
        private static readonly Lazy<string> PositionStream = new(() =>
        {
            const int perLap = 400;
            var lines = new StringBuilder();
            for (var i = 0; i < perLap * 5; i++)
            {
                var angle = 2 * Math.PI * i / perLap;
                var x = (int)(12000 * Math.Cos(angle));
                var y = (int)(6000 * Math.Sin(angle));
                var json = """{"Position":[{"Timestamp":"2025-11-30T17:00:00Z","Entries":{"""
                    + $$"""
                        "1":{"Status":"OnTrack","X":{{x}},"Y":{{y}},"Z":0},
                        "4":{"Status":"OnTrack","X":{{-x}},"Y":{{-y}},"Z":0}
                        """
                    + "}}]}";
                var offset = TimeSpan.FromMilliseconds(i * 250).ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);
                lines.Append(offset).Append('"').Append(Compression.Deflate(json)).Append('"').Append("\r\n");
            }
            return lines.ToString();
        });
    }
}
