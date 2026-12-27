using Ariadne.Ipc;
using Ariadne.Mnemosyne;
using Ariadne.Movement;
using Ariadne.Seeding;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace Ariadne;

internal enum ZoneMeshStatus
{
    NotReady,             // zone loading / layout not ready
    MnemosyneUnavailable, // no local mesh and Mnemosyne unreachable
    LocalCurrent,         // vnavmesh's own meshcache already has a current file
    MnemosyneCached,      // Mnemosyne has it; local cache lacks it (seed candidate)
    Missing,              // nobody has a current mesh — vnavmesh will build
}

// Coordinates the pipeline: zone change → local check → Mnemosyne query → (auto-)seed →
// vnavmesh reload nudge. The window, the consumer IPC surface, and the zone watcher all
// talk to this, never to the client/seeder directly.
internal sealed class MeshBroker : IDisposable
{
    /// <param name="StandInKey">Set while this zone has no mesh of its own yet and another season's
    /// mesh answers for it (<see cref="MeshStandIn"/>). The status then reads MnemosyneCached, so
    /// consumers walk, and MeshPath stays null: the file is not this zone's and must not be
    /// seeded or handed out as if it were.</param>
    public sealed record Snapshot(string CacheKey, ZoneMeshStatus Status, string? MeshPath, DateTime AsOfUtc,
        string? StandInKey = null)
    {
        public static readonly Snapshot Empty = new("", ZoneMeshStatus.NotReady, null, DateTime.MinValue);
    }

    public Snapshot Current { get; private set; } = Snapshot.Empty;

    /// <summary>Why a live capture would change this zone's mesh (the service's zoneStatus
    /// `recapture`), or null when it would not. Lights the window's "Capture zone" button.</summary>
    public string? RecaptureReason { get; private set; }

    /// <summary>Circles every walking route keeps clear of: the hunt marks near the player while
    /// a consumer holds avoidance on (empty otherwise). Set by the plugin.</summary>
    public Func<Movement.HuntMarks.Mark[]>? AvoidMarks { get; set; }
    /// <summary>What walk routes are padded round, as [x, y, z, radius]: revealed deep-dungeon traps
    /// (Movement.RevealedTraps) and consumers' Avoid.Circles leases (Movement.AvoidCircles).</summary>
    public Func<float[][]>? Obstacles { get; set; }

    /// <summary>What the service is building right now, as of the last poll: a build of any zone
    /// (it builds one at a time, for the whole fleet), its 0..1 progress, and whether it is this
    /// client's zone. Null until the first answer or while nothing is building.</summary>
    public ServiceBuildState? ServiceBuild { get; private set; }

    public sealed record ServiceBuildState(float Progress, bool ThisZone);

    private long _lastBuildPoll;
    private int _buildPollBusy;

    /// <summary>Ask the service whether it is building, at most every 2 s; the window calls this
    /// each frame. A build started by another client, or by a capture, would not show otherwise -
    /// this client only polls while it is waiting on a build of its own.</summary>
    public void PollServiceBuild()
    {
        var key = _currentKey;
        var now = Environment.TickCount64;
        if (key.Length == 0 || !_client.IsConnected || now - _lastBuildPoll < 2000
            || Interlocked.Exchange(ref _buildPollBusy, 1) == 1)
            return;
        _lastBuildPoll = now;
        _ = Task.Run(async () =>
        {
            try
            {
                var status = await _client.ZoneStatusAsync(key).ConfigureAwait(false);
                // the same answer says whether a capture would change this zone's mesh, so the
                // button follows a rebuilt service or a new customization without a zone change
                if (status is { Ok: true } && _currentKey == key)
                    RecaptureReason = status.Status == "cached" ? status.Recapture : null;
                if (status is { Ok: true })
                    ServiceBuild = status.Building || status.Status == "building"
                        ? new ServiceBuildState(Math.Clamp(status.Progress, 0f, 1f), status.Status == "building")
                        : null;
            }
            catch (Exception e) when (e is System.IO.IOException or TimeoutException or OperationCanceledException or ObjectDisposedException)
            {
                // no answer this time; the next poll tries again
            }
            finally
            {
                Interlocked.Exchange(ref _buildPollBusy, 0);
            }
        });
    }
    public bool MnemosyneConnected => _client.IsConnected;
    public string? MnemosyneApp => _client.ServerApp;

    /// <summary>The build of the service answering the pipe, so the window can name it beside the
    /// app: a log line alone let a week-old service go unnoticed for a week.</summary>
    public string? MnemosyneBuildPath => _client.ServerExePath;
    public int? MnemosyneProcessId => _client.ServerProcessId;
    public string? MnemosyneProcessPath => _client.ServerProcessPath;
    public string? MnemosyneBuiltAt => _client.ServerBuiltAt;

    private readonly MnemosyneClient _client;
    private readonly CacheSeeder _seeder;
    private readonly VnavIpc _vnav;
    private readonly Func<bool> _autoSeed;
    private readonly Func<bool> _buildOnMiss;
    private readonly Func<string, Task<Zone.SceneCaptureDto?>> _captureScene; // marshals to framework thread
    private readonly Action<string> _log;
    // Tasks started by a zone change outlive a dev reload: a zone query can be mid-retry, and a
    // build poll runs for up to five minutes. Cancelling on dispose stops both; the source is
    // deliberately not disposed, because the tasks still unwinding register against its token and
    // registering against a disposed source throws.
    private readonly CancellationTokenSource _disposeCts = new();

    private readonly object _activityLock = new();
    private readonly Queue<string> _activity = new();
    private readonly HashSet<string> _watching = []; // one watcher per key at a time
    private const int MaxActivity = 100;

    private volatile string _currentKey = "";

    /// <summary>The zone key the broker is serving now; empty before the first zone.</summary>
    public string CurrentKey => _currentKey;

    /// <summary>The key to ask the service about: the zone's own, or its stand-in's while the
    /// zone's own mesh is being built.</summary>
    private string ServeKey
    {
        get
        {
            var key = _currentKey;
            return Current is { StandInKey: { } standIn } current && current.CacheKey == key ? standIn : key;
        }
    }

    private readonly IReadOnlyList<string> _standInDirectories;

    public MeshBroker(MnemosyneClient client, CacheSeeder seeder, VnavIpc vnav,
        Func<bool> autoSeed, Func<bool> buildOnMiss, Func<string, Task<Zone.SceneCaptureDto?>> captureScene,
        Action<string> log, IReadOnlyList<string>? standInDirectories = null)
    {
        _standInDirectories = standInDirectories ?? [];
        _client = client;
        _seeder = seeder;
        _vnav = vnav;
        _autoSeed = autoSeed;
        _buildOnMiss = buildOnMiss;
        _captureScene = captureScene;
        _log = log;
    }

    /// <summary>Cancels the zone-query retry and the build poll, so a dev reload does not leave
    /// either one asking a disposed client for the rest of its budget.</summary>
    public void Dispose()
    {
        _disposeCts.Cancel();
        _client.Dispose();
    }

    public string[] RecentActivity
    {
        get { lock (_activityLock) return _activity.ToArray(); }
    }

    /// <summary>Called on the framework thread by the zone watcher; work happens off-thread.</summary>
    public void OnZoneChanged(string cacheKey)
    {
        _currentKey = cacheKey;
        RecaptureReason = null;
        _buildProgress = -1; // left mid-build: the old zone's watch no longer clears it
        Current = cacheKey.Length == 0
            ? Snapshot.Empty
            : new Snapshot(cacheKey, ZoneMeshStatus.NotReady, null, DateTime.UtcNow);
        if (cacheKey.Length > 0)
        {
            _ = Task.Run(() => QueryAsync(cacheKey));
            _ = Task.Run(() => RefreshRecaptureAsync(cacheKey));
            _ = Task.Run(() => RefreshLocalCopyAsync(cacheKey));
        }
    }

    public Task RefreshAsync()
    {
        var key = _currentKey;
        return key.Length == 0 ? Task.CompletedTask : QueryAsync(key);
    }

    /// <summary>Ensure a current mesh file for the current zone exists on disk somewhere;
    /// returns its path, or "" when neither the local cache nor Mnemosyne has one.</summary>
    public async Task<string> RequestMeshAsync()
    {
        var key = _currentKey;
        if (key.Length == 0)
            return "";
        if (_seeder.LocalStatus(key) == LocalMeshStatus.Current)
            return _seeder.TargetPath(key);
        var mesh = await _client.GetMeshAsync(key).ConfigureAwait(false);
        if (mesh is { Ok: true, Path: { } path } && NavmeshHeader.TryRead(path, out var header) && header.IsCurrent)
            return path;
        return "";
    }

    /// <summary>Seed vnavmesh's meshcache for the current zone (nudging a reload if vnavmesh
    /// already started building) and report whether a current file is in place.</summary>
    public async Task<bool> SeedVnavCacheAsync()
    {
        var key = _currentKey;
        if (key.Length == 0)
            return false;
        return await SeedAsync(key).ConfigureAwait(false);
    }

    /// <summary>A route plus the server's own account of it. `Result` is never empty: a
    /// legacy server that says nothing is reported as "ok" when waypoints came back and
    /// "unreachable" when they did not, per the protocol doc's legacy rule.</summary>
    /// <param name="Legs">The server's multi-modal plan for the same waypoints (null/empty =
    /// single mode, or a legacy server). The follower executes the mode switches and the `land`
    /// transition; a consumer that ignores legs still gets the flat list.</param>
    /// <param name="StraightTail">The last waypoint is the target itself, added by Ariadne past
    /// the end of the planner's route (RouteCompletion): the stretch to it is not on the mesh.</param>
    public sealed record PathAnswer(string Result, List<Vector3> Waypoints, Vector3? Nearest, bool Partial,
        IReadOnlyList<PathLeg>? Legs = null, bool StraightTail = false);

    /// <summary>A reachability window plus the server's account of it (vnavmesh has no
    /// equivalent of this query). `Result` is never empty; the grid arrays are empty unless the
    /// flood ran, and `States` is the byte form the consumer tuple carries.</summary>
    public sealed record ReachableCellsAnswer(string Result, Vector3 Start, Vector2 Origin, float CellSize,
        int Width, int Depth, int[] Columns, float[] Heights, byte[] States, bool ReachableOutside,
        Vector3? Nearest = null, int ReachablePolys = 0, int WalkablePolys = 0)
    {
        /// <summary>No grid at all: the zone is not ready, nothing answered, the server does
        /// not know the op, or what it sent could not be indexed safely. `from` stands in as
        /// Start so the caller always has a usable point.</summary>
        public static ReachableCellsAnswer Failed(string result, Vector3 from) =>
            new(result, from, default, 0, 0, 0, [], [], [], false);
    }

    public async Task<List<Vector3>> FindPathAsync(Vector3 from, Vector3 to, bool fly,
        float? tolerance = null, Vector3? avoidCenter = null, float avoidRadius = 0)
        => (await FindPathDetailedAsync(from, to, fly, tolerance, avoidCenter, avoidRadius).ConfigureAwait(false)).Waypoints;

    public async Task<PathAnswer> FindPathDetailedAsync(Vector3 from, Vector3 to, bool fly,
        float? tolerance = null, Vector3? avoidCenter = null, float avoidRadius = 0)
    {
        var key = ServeKey;
        if (key.Length == 0)
        {
            Activity("findPath rejected: zone not ready");
            return new PathAnswer("meshNotReady", [], null, false);
        }

        var sw = Stopwatch.StartNew();
        Interlocked.Increment(ref _pathfindQueued);
        FindPathResponse? resp;
        try
        {
            // walk legs only: a flying mount is not aggroed, and the service ignores them for fly
            var marks = fly ? null : AvoidMarks?.Invoke();
            var obstacles = fly ? null : Obstacles?.Invoke();
            resp = await _client.FindPathAsync(key, [from.X, from.Y, from.Z], [to.X, to.Y, to.Z], fly,
                tolerance,
                avoidCenter is { } c ? [c.X, c.Y, c.Z] : null,
                avoidRadius,
                avoid: marks is { Length: > 0 } ? [.. marks.Select(m => new[] { m.Center.X, m.Center.Y, m.Center.Z, m.Radius })] : null,
                obstacles: obstacles is { Length: > 0 } ? obstacles : null).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _pathfindQueued);
        }
        var nearest = resp?.Nearest is { Length: >= 3 } n ? new Vector3(n[0], n[1], n[2]) : (Vector3?)null;
        if (resp is not { Ok: true, Waypoints: { } waypoints })
        {
            // The whole point of the classified answers: say *why*, so the caller acts once.
            // A null response means nothing answered the pipe at all - not running, still in
            // backoff, or a timeout that dropped the connection. That is "serviceUnavailable",
            // never "meshNotReady": the latter tells a consumer to wait and retry, which is
            // exactly wrong when there is no service to wait for.
            var why = resp?.Result ?? (resp == null ? "serviceUnavailable" : "unreachable");
            var near = nearest is { } np ? $" nearest {np:0.0}" : "";
            Activity($"findPath [{why}]{near}: {resp?.Error ?? "Mnemosyne unavailable"}");
            return new PathAnswer(why, [], nearest, false);
        }

        var result = resp.Result ?? (waypoints.Length > 0 ? "ok" : "unreachable"); // legacy server
        var qualifiers = (resp.Partial ? " partial" : "") + (result is not "ok" ? $" [{result}]" : "");
        var points = waypoints.Where(w => w.Length >= 3).Select(w => new Vector3(w[0], w[1], w[2])).ToList();
        var legs = ParseLegs(resp.Legs, points.Count, waypoints.Length);
        var legSummary = legs is { Count: > 0 } ? $" ({string.Join("→", legs.Select(l => PathLeg.Name(l.Mode)))})" : "";
        Activity($"findPath: {points.Count} waypoints{qualifiers}{legSummary} ({sw.Elapsed.TotalMilliseconds:0.0}ms)");
        return new PathAnswer(result, points, nearest, resp.Partial, legs);
    }

    // Legs index into the waypoint array the server sent, so if a malformed entry had to be
    // dropped the indices would point at the wrong waypoints: drop the legs instead. The path
    // still follows, just mode-naive — exactly a legacy server's behaviour.
    private IReadOnlyList<PathLeg>? ParseLegs(FindPathLegResponse[]? wire, int pointsKept, int pointsServed)
    {
        if (wire is not { Length: > 0 })
            return null;
        if (pointsKept != pointsServed)
        {
            Activity($"findPath: {pointsServed - pointsKept} malformed waypoint(s) dropped — legs ignored");
            return null;
        }
        return PathLegs.Parse(wire, pointsKept);
    }

    // ---- reachableCells (Theseus auto-solver's exploration query) ----------------------

    /// <summary>Grid-reachability window: "where can I walk from here?" (spec:
    /// docs/mnemosyne-protocol.md → reachableCells). Task-shaped and never throwing, so a
    /// consumer can await it off the framework thread. Degrades honestly: `meshNotReady` before
    /// the zone is ready, `serviceUnavailable` when nothing answers the pipe, `failed` when the
    /// server does not know the op (an older Mnemosyne) or sent a grid that cannot be indexed
    /// safely — an empty grid would read as "no walkable ground here", which is a different and
    /// much more dangerous claim.</summary>
    public async Task<ReachableCellsAnswer> ReachableCellsAsync(Vector3 from, float radius, float cellSize,
        float minY, float maxY)
    {
        var key = ServeKey;
        if (key.Length == 0)
        {
            Activity("reachableCells rejected: zone not ready");
            return ReachableCellsAnswer.Failed("meshNotReady", from);
        }

        var sw = Stopwatch.StartNew();
        var resp = await _client.ReachableCellsAsync(key, [from.X, from.Y, from.Z], radius, cellSize, minY, maxY)
            .ConfigureAwait(false);
        if (resp is not { Ok: true })
        {
            var why = resp == null ? "serviceUnavailable" : resp.Result ?? "failed";
            Activity($"reachableCells [{why}]: {resp?.Error ?? "Mnemosyne unavailable"}");
            return ReachableCellsAnswer.Failed(why, from);
        }

        var result = resp.Result ?? "ok"; // a legacy server that says nothing and sent a grid
        var columns = resp.Columns ?? [];
        var heights = resp.Heights ?? [];
        var states = resp.States ?? [];
        var start = Point(resp.Start) ?? from; // no snap reported: the caller's own point back

        if (columns.Length > 0 && !ReachableGrid.TryValidate(columns, heights, states, resp.Width, resp.Depth, out var whyNot))
        {
            Activity($"reachableCells: unusable grid {whyNot} — refusing it");
            return ReachableCellsAnswer.Failed("failed", start);
        }
        if (columns.Length == 0 && result == "ok")
            Activity($"reachableCells: empty window {resp.Width}×{resp.Depth} — no walkable surface in it");

        var origin = resp.Origin is { Length: >= 2 } o ? new Vector2(o[0], o[1]) : default;
        var nearest = Point(resp.Nearest); // only startOffMesh carries one, and it is the useful part of that answer
        var near = nearest is { } np ? $" nearest {np:0.0}" : "";
        Activity($"reachableCells: {columns.Length} surfaces on {resp.Width}×{resp.Depth} @ {resp.CellSize:0.##}y "
            + $"[{result}{near}{(resp.ReachableOutside ? ", reachable outside" : "")}] ({sw.Elapsed.TotalMilliseconds:0.0}ms)");

        return new ReachableCellsAnswer(result, start, origin, resp.CellSize, resp.Width, resp.Depth,
            columns, heights, ReachableGrid.ToStates(states), resp.ReachableOutside,
            nearest, resp.Stats?.ReachablePolys ?? 0, resp.Stats?.WalkablePolys ?? 0);
    }

    private static Vector3? Point(float[]? v) => v is { Length: >= 3 } ? new Vector3(v[0], v[1], v[2]) : null;

    /// <summary>The served mesh around a point, for the mesh overlay, or why there is none to
    /// draw. An overlay that silently drew nothing on a PC still running a service from before
    /// meshNear (2026-10-04) looked exactly like a broken overlay.</summary>
    internal async Task<(MeshNearResponse? Mesh, string? Problem)> MeshNearAsync(Vector3 point, float radius)
    {
        var key = ServeKey;
        if (key.Length == 0)
            return (null, "no mesh for this zone yet");
        var resp = await _client.MeshNearAsync(key, [point.X, point.Y, point.Z], radius).ConfigureAwait(false);
        if (resp is { Ok: true })
            return (resp, null);
        var problem = resp == null ? "Mnemosyne is not answering"
            : resp.Error?.Contains("unknown op", StringComparison.OrdinalIgnoreCase) == true
                ? $"the running service is too old for this view ({_client.ServerExePath ?? _client.ServerProcessPath ?? "unknown build"}) - restart the game, or the service"
                : $"{resp.Result ?? "failed"}: {resp.Error}";
        Activity($"meshNear: {problem}");
        return (null, problem);
    }

    // ---- vnavmesh gate parity (added 2026-08-24) --------------------------------------
    // Backs the Ariadne.Nav.* / Ariadne.Query.Mesh.* IPC gates. These exist so a consumer
    // can be pointed at Mnemosyne while vnavmesh is still installed and the answers
    // compared side by side, before Ariadne claims the vnavmesh.* names.

    private int _pathfindQueued;
    private volatile float _buildProgress = -1;

    /// <summary>vnavmesh's Nav.IsReady: a usable mesh for the current zone is in hand.</summary>
    public bool NavIsReady => Current.Status is ZoneMeshStatus.LocalCurrent or ZoneMeshStatus.MnemosyneCached;

    /// <summary>vnavmesh's Nav.BuildProgress: 0..1 while building, -1 when idle. Refreshed
    /// by the zone poll, so it lags a build by at most one poll interval.</summary>
    public float NavBuildProgress => _buildProgress;

    public bool PathfindInProgress => Volatile.Read(ref _pathfindQueued) > 0;
    public int PathfindNumQueued => Volatile.Read(ref _pathfindQueued);

    public async Task<Vector3?> NearestPointAsync(Vector3 p, float halfExtentXZ, float halfExtentY, bool reachableOnly)
    {
        var key = ServeKey;
        if (key.Length == 0)
            return null;
        var resp = await _client.NearestPointAsync(key, [p.X, p.Y, p.Z], halfExtentXZ, halfExtentY, reachableOnly).ConfigureAwait(false);
        return resp is { Ok: true, Found: true, Point: { Length: >= 3 } pt } ? new Vector3(pt[0], pt[1], pt[2]) : null;
    }

    public async Task<bool> IsPointOnMeshAsync(Vector3 p, float halfExtentY, bool allowUnreachable)
    {
        var key = ServeKey;
        if (key.Length == 0)
            return false;
        var resp = await _client.IsPointOnMeshAsync(key, [p.X, p.Y, p.Z], halfExtentY, allowUnreachable).ConfigureAwait(false);
        return resp is { Ok: true, OnMesh: true };
    }

    public async Task<Vector3?> PointOnFloorAsync(Vector3 p, float halfExtentXZ, bool allowUnreachable)
    {
        var key = ServeKey;
        if (key.Length == 0)
            return null;
        var resp = await _client.PointOnFloorAsync(key, [p.X, p.Y, p.Z], halfExtentXZ, allowUnreachable).ConfigureAwait(false);
        return resp is { Ok: true, Found: true, Point: { Length: >= 3 } pt } ? new Vector3(pt[0], pt[1], pt[2]) : null;
    }

    /// <summary>Returns the written path (Mnemosyne owns the output directory), or "" on
    /// failure. vnavmesh returns void here; the path is strictly more useful.</summary>
    public async Task<string> BuildBitmapAsync(List<Vector3> startingPoints, string filename, float pixelSize,
        Vector3? minBounds = null, Vector3? maxBounds = null)
    {
        var resp = await BuildBitmapCoreAsync(startingPoints, filename, pixelSize, minBounds, maxBounds).ConfigureAwait(false);
        return resp is { Ok: true, Path: { } outPath } ? outPath : "";
    }

    /// <summary>vnavmesh's BuildBitmap return shape: the rasterized (min,max) bounds. A server that
    /// answered without reporting bounds still means the region the caller asked about — it passed
    /// those in because it knows them — and anything else is no answer at all: the old
    /// <c>default</c> fallback was <c>(0,0,0)</c>, which reads as a real place in a zone and
    /// described a file nobody wrote. See <see cref="BitmapBounds"/>.</summary>
    public async Task<(Vector3 min, Vector3 max)> BuildBitmapBoundsAsync(List<Vector3> startingPoints, string filename, float pixelSize,
        Vector3? minBounds = null, Vector3? maxBounds = null)
    {
        var resp = await BuildBitmapCoreAsync(startingPoints, filename, pixelSize, minBounds, maxBounds).ConfigureAwait(false);
        if (resp is { Ok: true, Min: { Length: >= 3 } lo, Max: { Length: >= 3 } hi })
            return (new Vector3(lo[0], lo[1], lo[2]), new Vector3(hi[0], hi[1], hi[2]));
        return resp is { Ok: true } && minBounds is { } askedLo && maxBounds is { } askedHi
            ? (askedLo, askedHi)
            : BitmapBounds.NoAnswer;
    }

    private async Task<BitmapResponse?> BuildBitmapCoreAsync(List<Vector3> startingPoints, string filename, float pixelSize,
        Vector3? minBounds, Vector3? maxBounds)
    {
        var key = ServeKey;
        if (key.Length == 0 || startingPoints.Count == 0)
            return null;
        var starts = new float[startingPoints.Count][];
        for (var i = 0; i < startingPoints.Count; ++i)
            starts[i] = [startingPoints[i].X, startingPoints[i].Y, startingPoints[i].Z];
        var resp = await _client.BuildBitmapAsync(key, starts, filename, pixelSize,
            minBounds is { } lo ? [lo.X, lo.Y, lo.Z] : null,
            maxBounds is { } hi ? [hi.X, hi.Y, hi.Z] : null).ConfigureAwait(false);
        Activity($"buildBitmap '{filename}': {(resp is { Ok: true } ? resp.Path : resp?.Error ?? "unavailable")}");
        return resp;
    }

    /// <summary>Forward execution feedback (traversal succeeded off-mesh / planned leg
    /// failed) into Mnemosyne's learning channel. Best-effort; no-op when zone not ready.</summary>
    public async Task<bool> ReportTraversalAsync(Vector3 from, Vector3 to, string mode, bool success)
    {
        var key = _currentKey;
        if (key.Length == 0)
            return false;
        var resp = await _client.ReportTraversalAsync(key, [from.X, from.Y, from.Z], [to.X, to.Y, to.Z], mode, success).ConfigureAwait(false);
        Activity($"reportTraversal {mode} {(success ? "success" : "failure")}: {(resp is { Ok: true } ? "recorded" : resp?.Error ?? "unavailable")}");
        return resp is { Ok: true };
    }

    private async Task QueryAsync(string cacheKey)
    {
        var sw = Stopwatch.StartNew();
        var retry = new MeshRetryPolicy();
        Snapshot snapshot;
        string? standIn = null;
        while (true)
        {
            snapshot = await BuildSnapshotAsync(cacheKey).ConfigureAwait(false);
            if (_currentKey != cacheKey)
                return; // zone changed while we were querying — stale result, drop it

            // Before the retries, not after: they alone are 3 s of refused path requests.
            if (snapshot.Status == ZoneMeshStatus.Missing && standIn == null
                && (standIn = await FindStandInAsync(cacheKey).ConfigureAwait(false)) != null)
            {
                if (_currentKey != cacheKey)
                    return;
                Current = StandingIn(snapshot, standIn);
                Activity($"no mesh for '{cacheKey}' yet — using '{standIn}' until it is built");
            }

            // Negative answers are retried on MeshRetryPolicy's terms: zone entry is peak
            // contention on the mesh file, and while vnavmesh is building a seed stays profitable
            // for the whole build (the Nav.Reload nudge converts it into a cache load).
            var buildRunning = _vnav.IsAvailable && _vnav.BuildProgress >= 0;
            if (!retry.Record(snapshot.Status, buildRunning))
                break;

            try
            {
                await Task.Delay(retry.Delay, _disposeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return; // unloading: nothing is waiting for this answer any more
            }
            if (_currentKey != cacheKey)
                return;
        }

        Current = snapshot.Status == ZoneMeshStatus.Missing && standIn != null ? StandingIn(snapshot, standIn) : snapshot;
        Activity($"zone '{cacheKey}': {snapshot.Status} ({sw.Elapsed.TotalMilliseconds:0.0}ms"
            + (retry.Attempts > 1 ? $", attempt {retry.Attempts}" : "") + ")");

        if (snapshot.Status == ZoneMeshStatus.MnemosyneCached
            && BuildWatchPolicy.IsOfflineBaseline(snapshot.MeshPath) && _buildOnMiss())
        {
            // Serve the baseline meanwhile (Nav.IsReady stays true), but do not seed it: copied
            // into vnavmesh's cache it would pass for a live build on every later visit, and the
            // zone would never be captured. The watch re-queries when the capture has landed,
            // and that pass seeds the real one.
            Activity($"'{cacheKey}' only has Mnemosyne's offline baseline — capturing the live zone to replace it");
            await WatchUntilReadyAsync(cacheKey, WatchMode.Upgrade).ConfigureAwait(false);
        }
        else if (snapshot.Status == ZoneMeshStatus.MnemosyneCached && _autoSeed())
            await SeedAsync(cacheKey).ConfigureAwait(false);
        else if (snapshot.Status is ZoneMeshStatus.Missing or ZoneMeshStatus.MnemosyneUnavailable)
            await WatchUntilReadyAsync(cacheKey, WatchMode.Missing).ConfigureAwait(false);
    }

    private static Snapshot StandingIn(Snapshot missing, string standIn)
        => missing with { Status = ZoneMeshStatus.MnemosyneCached, MeshPath = null, StandInKey = standIn };

    /// <summary>Another season's mesh of this zone that the service can serve now, or null.</summary>
    private async Task<string?> FindStandInAsync(string cacheKey)
    {
        foreach (var key in MeshStandIn.Find(cacheKey, _standInDirectories).Take(3))
        {
            var mesh = await _client.GetMeshAsync(key).ConfigureAwait(false);
            if (mesh is { Ok: true, Path: { } path } && NavmeshHeader.TryRead(path, out var header) && header.IsCurrent)
                return key;
        }
        return null;
    }

    // The vnavmesh-replacement path: nobody has a mesh, so capture the live scene (only
    // the game process sees active festival layers / SG states / live instances) and let
    // Mnemosyne build the exact variant out of process. vnavmesh may be building in-game
    // at the same time — whoever finishes first wins, the other becomes the cache.
    /// <summary>Capture the live scene and rebuild this zone even though a mesh already
    /// exists. The automatic path only fires on a cache miss, which means a zone vnavmesh has
    /// cached can never be captured - and the cached copy may be the wrong variant. Festival
    /// layers and shared-group states only exist in the game process, so this is the only way
    /// to get the exact variant a player is standing in.</summary>
    public async Task<bool> CaptureCurrentZoneAsync()
    {
        var key = _currentKey;
        if (key.Length == 0)
        {
            Activity("capture rejected: zone not ready");
            return false;
        }
        Activity($"capturing '{key}' on request");
        await WatchUntilReadyAsync(key, WatchMode.Forced).ConfigureAwait(false);
        await RefreshRecaptureAsync(key).ConfigureAwait(false);
        await RefreshLocalCopyAsync(key).ConfigureAwait(false);
        return true;
    }

    /// <summary>When this client already has a copy of the zone in vnavmesh's cache and the
    /// service's mesh is newer (a recapture, a rebuild), replace the copy and have vnavmesh load it.
    /// Ariadne's own moves always ask the service; this keeps vnavmesh, its viewer and anything
    /// that falls back to it on the same mesh.</summary>
    private async Task RefreshLocalCopyAsync(string cacheKey)
    {
        try
        {
            if (_seeder.LocalStatus(cacheKey) != LocalMeshStatus.Current)
                return; // nothing to replace: the normal seed path handles a missing copy
            var mesh = await _client.GetMeshAsync(cacheKey).ConfigureAwait(false);
            if (mesh is not { Ok: true, Path: { } source } || _currentKey != cacheKey)
                return;
            var result = _seeder.Refresh(cacheKey, source);
            if (result != SeedResult.Seeded)
                return;
            Activity($"local copy of '{cacheKey}' replaced with Mnemosyne's newer mesh");
            if (_vnav.IsAvailable)
            {
                _vnav.Reload();
                Activity("vnavmesh reloaded to pick it up");
            }
        }
        catch (Exception e) when (e is System.IO.IOException or TimeoutException or OperationCanceledException or ObjectDisposedException)
        {
            // no answer or the file is busy: the next zone change or capture tries again
        }
    }

    /// <summary>Ask the service whether a capture would change this zone's mesh. Asked on its
    /// own because a locally cached zone never calls zoneStatus.</summary>
    private async Task RefreshRecaptureAsync(string cacheKey)
    {
        try
        {
            var status = await _client.ZoneStatusAsync(cacheKey).ConfigureAwait(false);
            if (_currentKey == cacheKey)
                RecaptureReason = status is { Ok: true, Status: "cached" } ? status.Recapture : null;
        }
        catch (Exception e) when (e is System.IO.IOException or TimeoutException or OperationCanceledException or ObjectDisposedException)
        {
            // no answer: leave the button as it is
        }
    }

    private const int WatchPollMs = 3000;
    private const int MaxCaptureFailures = 3; // empty captures (a zone mid-reload) before building is given up for the visit
    private const int WatchBudgetMs = 600_000; // a large field zone builds in minutes, and may wait its turn first

    /// <summary>The current zone has no usable mesh: watch until one appears, building it if
    /// we may. Every poll looks at vnavmesh's cache (its own in-game build may land first — in
    /// takeover mode its IPC is ours, so the file is the only way to see that) and at the
    /// service, and follows <see cref="BuildWatchPolicy"/>. Consumers see Nav.BuildProgress
    /// >= 0 for as long as a mesh is on its way.</summary>
    /// <param name="mode">What ends the watch. Missing: any current mesh. Forced (an explicit
    /// capture): the build we asked for, seen to finish, since a mesh exists already. Upgrade:
    /// a mesh that is not the offline baseline — asked of the service each poll, so that with
    /// several clients in one zone the first capture to land ends everyone's watch, instead of
    /// each client rebuilding the zone in turn.</param>
    private async Task WatchUntilReadyAsync(string cacheKey, WatchMode mode)
    {
        // The re-query runs once this watch has let go of the zone. Run inside it, a mesh that
        // landed as Mnemosyne's offline baseline asked for an upgrade watch on the same key, found
        // this one still holding it, and returned without capturing: every Pilgrim's Traverse floor
        // set kept its game-files mesh (2026-11-21), because the service builds one in seconds.
        if (await WatchCoreAsync(cacheKey, mode).ConfigureAwait(false))
            await QueryAsync(cacheKey).ConfigureAwait(false);
    }

    /// <summary>The watch itself. True when a mesh is there and the zone should be queried again.</summary>
    private async Task<bool> WatchCoreAsync(string cacheKey, WatchMode mode)
    {
        var force = mode == WatchMode.Forced;
        lock (_activityLock)
        {
            if (!_watching.Add(cacheKey))
                return false; // already being watched; a second poller would only double the asks
        }
        try
        {
            Zone.SceneCaptureDto? capture = null;
            var wantBuild = force || _buildOnMiss();
            var sends = 0;
            var captureFailures = 0;
            var sawBuilding = false;
            var idlePolls = 0;
            var started = Stopwatch.StartNew();

            for (var waited = 0; waited < WatchBudgetMs && _currentKey == cacheKey; waited += WatchPollMs)
            {
                var status = await _client.ZoneStatusAsync(cacheKey).ConfigureAwait(false);
                var reachable = status is { Ok: true };
                var building = status is { Ok: true, Building: true };
                sawBuilding |= building;
                idlePolls = building ? 0 : idlePolls + 1;

                var meshThere = _seeder.LocalStatus(cacheKey) == LocalMeshStatus.Current
                    || status is { Ok: true, Status: "cached" };
                // forced: the mesh that is there is the one being replaced, until our build has
                // run (or two idle polls after sending say it came and went between polls)
                var ready = mode switch
                {
                    WatchMode.Forced => sends > 0 && !building && (sawBuilding || idlePolls >= 2),
                    WatchMode.Upgrade => _seeder.LocalStatus(cacheKey) == LocalMeshStatus.Current
                        || (!building && await _client.GetMeshAsync(cacheKey).ConfigureAwait(false)
                            is { Ok: true, Path: { } served } && !BuildWatchPolicy.IsOfflineBaseline(served)),
                    _ => meshThere,
                };

                switch (BuildWatchPolicy.Decide(ready, reachable, building, wantBuild, sends))
                {
                    case WatchAction.Requery:
                        SetProgress(cacheKey, -1);
                        Activity($"mesh for '{cacheKey}' is there (~{started.Elapsed.TotalSeconds:0}s)");
                        return true;

                    case WatchAction.SendCapture:
                        capture ??= await SettledCaptureAsync(cacheKey).ConfigureAwait(false);
                        if (capture == null || capture.CacheKey != cacheKey)
                        {
                            // A board change reloads the zone under the same key (The Unbroken's second
                            // board, 2026-10-24): one empty capture there is the layout mid-reload, not
                            // gone. Giving up on the first one left the zone without a mesh for the visit.
                            capture = null;
                            if (++captureFailures < MaxCaptureFailures && _currentKey == cacheKey)
                            {
                                Activity($"build capture came back empty ({captureFailures}/{MaxCaptureFailures}) — the zone is still loading; trying again");
                                break;
                            }
                            wantBuild = false;
                            Activity("build capture failed (layout gone?) — watching for a mesh from elsewhere");
                            break;
                        }
                        Activity($"requesting out-of-process build{(sends > 0 ? $" (again, {sends + 1}/{BuildWatchPolicy.MaxSends})" : "")}: "
                            + $"{capture.InstanceCount} instances, {capture.Terrains.Length} terrains, {capture.MeshPaths.Length} collision meshes");
                        var resp = await _client.BuildZoneAsync(capture).ConfigureAwait(false);
                        if (resp is { Ok: true })
                        {
                            ++sends;
                            idlePolls = 0;
                        }
                        else if (resp != null)
                        {
                            wantBuild = false; // the service refused this zone; asking again will not change its mind
                            Activity($"buildZone declined: {resp.Error}");
                        }
                        break;

                    case WatchAction.StopBuilding:
                        wantBuild = false;
                        Activity($"no mesh after {sends} build requests — not asking again this visit");
                        break;
                }

                SetProgress(cacheKey, BuildWatchPolicy.Progress(reachable, building, status?.Progress ?? -1, wantBuild, sends));

                try
                {
                    await Task.Delay(WatchPollMs, _disposeCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return false; // unloading: a build carries on server-side, and the next visit re-queries it
                }
            }

            if (_currentKey == cacheKey)
                Activity($"no mesh for '{cacheKey}' within {WatchBudgetMs / 60_000}min — giving up for this visit");
            return false;
        }
        finally
        {
            SetProgress(cacheKey, -1);
            lock (_activityLock)
                _watching.Remove(cacheKey);
        }
    }

    /// <summary>A capture of the zone once its layout has stopped growing (<see cref="CaptureSettle"/>):
    /// one a second, each on the framework thread, until the counts hold. Null when the layout is
    /// gone or the zone changed meanwhile.</summary>
    private async Task<Zone.SceneCaptureDto?> SettledCaptureAsync(string cacheKey)
    {
        var settle = new CaptureSettle();
        var started = Stopwatch.StartNew();
        while (true)
        {
            var capture = await _captureScene(cacheKey).ConfigureAwait(false);
            if (_currentKey.Length > 0 && _currentKey != cacheKey)
                return null; // moved on to another zone
            if (capture == null || capture.CacheKey != cacheKey || _currentKey != cacheKey)
            {
                // the zone is reloading under the same key (a board change): wait it out
                if (started.Elapsed >= CaptureSettle.MaxWait)
                    return null;
                if (!await DelayAsync(1000).ConfigureAwait(false))
                    return null;
                continue;
            }
            if (settle.Observe(capture.InstanceCount, capture.MeshPaths.Length, DateTime.UtcNow))
            {
                if (settle.First is { } first && first != (capture.InstanceCount, capture.MeshPaths.Length))
                    Activity($"capture settled after {started.Elapsed.TotalSeconds:0}s: {first.Instances} -> {capture.InstanceCount} instances, "
                        + $"{first.Meshes} -> {capture.MeshPaths.Length} collision meshes still streaming in");
                return capture;
            }
            if (!await DelayAsync(1000).ConfigureAwait(false))
                return null;
        }
    }

    /// <summary>False when the broker is unloading.</summary>
    private async Task<bool> DelayAsync(int ms)
    {
        try
        {
            await Task.Delay(ms, _disposeCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    // a watcher outlives its zone by up to one poll; it must not write the next zone's progress
    private void SetProgress(string cacheKey, float value)
    {
        if (_currentKey == cacheKey)
            _buildProgress = value;
    }

    private async Task<Snapshot> BuildSnapshotAsync(string cacheKey)
    {
        if (_seeder.LocalStatus(cacheKey) == LocalMeshStatus.Current)
        {
            // This path doesn't poll, so clear what the last poll left behind: a stale 0..1
            // otherwise keeps answering Nav.BuildProgress for as long as this zone stays cached
            // while Nav.IsReady is already true — reporting a build that is demonstrably over.
            _buildProgress = -1;
            return new Snapshot(cacheKey, ZoneMeshStatus.LocalCurrent, _seeder.TargetPath(cacheKey), DateTime.UtcNow);
        }

        var status = await _client.ZoneStatusAsync(cacheKey).ConfigureAwait(false);
        _buildProgress = status?.Progress ?? -1;
        if (status == null)
            return new Snapshot(cacheKey, ZoneMeshStatus.MnemosyneUnavailable, null, DateTime.UtcNow);
        if (status is not { Ok: true, Status: "cached" })
            return new Snapshot(cacheKey, ZoneMeshStatus.Missing, null, DateTime.UtcNow);

        var mesh = await _client.GetMeshAsync(cacheKey).ConfigureAwait(false);
        if (mesh is { Ok: true, Path: { } path } && NavmeshHeader.TryRead(path, out var header) && header.IsCurrent)
            return new Snapshot(cacheKey, ZoneMeshStatus.MnemosyneCached, path, DateTime.UtcNow);

        return new Snapshot(cacheKey, ZoneMeshStatus.Missing, null, DateTime.UtcNow);
    }

    private async Task<bool> SeedAsync(string cacheKey)
    {
        var sw = Stopwatch.StartNew();
        var sourcePath = Current is { MeshPath: { } p, Status: ZoneMeshStatus.MnemosyneCached } ? p : null;
        if (sourcePath == null)
        {
            var mesh = await _client.GetMeshAsync(cacheKey).ConfigureAwait(false);
            if (mesh is { Ok: true, Path: { } path })
                sourcePath = path;
        }
        if (sourcePath == null)
        {
            Activity("seed failed: no mesh available from Mnemosyne");
            return _seeder.LocalStatus(cacheKey) == LocalMeshStatus.Current;
        }

        // Warn before seeding, not after: vnavmesh silently rejects a file whose customization
        // version is not the one it expects, so a mismatch means this copy is about to
        // accomplish nothing at all. Not fatal - the seed still goes ahead, since our version
        // may be the newer one and vnavmesh may be the thing that is behind.
        var compatibility = _seeder.CheckCustomization(cacheKey, sourcePath, out var ours, out var theirs);
        if (compatibility == SeedCompatibility.Differs)
            Activity($"WARNING customization drift: seeding v{ours} where vnavmesh built v{theirs}. "
                + "vnavmesh will reject this file and rebuild. Re-vendor the customizations.");

        var result = _seeder.Seed(cacheKey, sourcePath);
        Activity($"seed '{cacheKey}': {result} ({sw.Elapsed.TotalMilliseconds:0.0}ms"
            + (compatibility == SeedCompatibility.Matches ? $", customization v{ours}" : "") + ")");

        if (result == SeedResult.Seeded)
        {
            // only nudge when the seed actually delivered something vnavmesh lacked —
            // Reload discards partial build progress, so a gratuitous call is a regression
            if (_vnav.IsAvailable && !_vnav.IsReady)
            {
                _vnav.Reload();
                Activity("vnavmesh reload nudged (build was not finished)");
            }
            if (_currentKey == cacheKey)
                Current = new Snapshot(cacheKey, ZoneMeshStatus.LocalCurrent, _seeder.TargetPath(cacheKey), DateTime.UtcNow);
        }

        return result is SeedResult.Seeded or SeedResult.AlreadyCurrent;
    }

    private readonly RepeatFilter _repeats = new();

    // Every line goes through the repeat filter: a consumer that polls sends the same question
    // many times a minute, and one line per answer buried both the log and the window's list.
    private void Activity(string message)
    {
        string[] lines;
        lock (_activityLock)
        {
            lines = _repeats.Admit(message, DateTime.UtcNow);
            foreach (var line in lines)
            {
                _activity.Enqueue($"{DateTime.Now:HH:mm:ss} {line}");
                while (_activity.Count > MaxActivity)
                    _activity.Dequeue();
            }
        }
        foreach (var line in lines)
            _log($"[Broker] {line}");
    }
}
