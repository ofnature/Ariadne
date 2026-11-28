using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Ariadne.Mnemosyne;

// Named-pipe JSON client for Mnemosyne (spec: docs/mnemosyne-protocol.md). One request in
// flight at a time — traffic is a couple of ops per zone change, so a semaphore beats
// correlation bookkeeping. All ops degrade to null when Mnemosyne is unreachable; callers
// treat null as "unavailable", never as an error the user must see.
//
// Log delegates are injected instead of using Service so tests can run this against an
// in-process pipe server without loading Dalamud.
internal sealed class MnemosyneClient : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    public bool IsConnected => _pipe?.IsConnected == true;
    public string? ServerApp { get; private set; }

    /// <summary>Which build of the service is answering: the exe path and its write time, from
    /// `hello` (spec 2026-09-20). Null on a service older than that, and null while disconnected —
    /// absent means unknown, never a fault. Kept here as well as logged, because the machine ran a
    /// week-old build for a week with a log line as the only evidence.</summary>
    public string? ServerExePath { get; private set; }
    public string? ServerBuiltAt { get; private set; }

    /// <summary>The process on the other end of the pipe, from Windows rather than from `hello`:
    /// whatever answers, under whatever name. On the roommate's PC (2026-10-04) something answered
    /// without saying which build it was, and stopping every Mnemosyne.Service did not remove it.
    /// Null while disconnected or when Windows will not say.</summary>
    public int? ServerProcessId { get; private set; }
    public string? ServerProcessPath { get; private set; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);

    private readonly string _pipeName;
    private readonly Action<string> _logInfo;
    private readonly Action<string> _logWarning;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private int _nextId;
    private DateTime _nextConnectAttempt = DateTime.MinValue;
    private TimeSpan _backoff = InitialBackoff;

    /// <summary><paramref name="serviceExePath"/> supplies the configured Mnemosyne.Service
    /// path (null/empty = auto-discover); pass null to disable autostart entirely.</summary>
    public MnemosyneClient(Action<string> logInfo, Action<string> logWarning, string pipeName = Protocol.PipeName,
        Func<string?>? serviceExePath = null)
    {
        _pipeName = pipeName;
        _logInfo = logInfo;
        _logWarning = logWarning;
        _serviceExePath = serviceExePath;
    }

    private readonly Func<string?>? _serviceExePath;

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _disposeCts.Cancel();
        Drop();
        _disposeCts.Dispose();
    }

    public Task<ZoneStatusResponse?> ZoneStatusAsync(string cacheKey, CancellationToken cancel = default)
        => SendAsync<ZoneStatusResponse>(new Request { Op = "zoneStatus", CacheKey = cacheKey }, cancel);

    public Task<GetMeshResponse?> GetMeshAsync(string cacheKey, CancellationToken cancel = default)
        => SendAsync<GetMeshResponse>(new Request { Op = "getMesh", CacheKey = cacheKey }, cancel);

    public Task<FindPathResponse?> FindPathAsync(string cacheKey, float[] from, float[] to, bool fly, CancellationToken cancel = default)
        => SendAsync<FindPathResponse>(new Request { Op = "findPath", CacheKey = cacheKey, From = from, To = to, Fly = fly }, cancel);

    public Task<Response?> NotifyMeshBuiltAsync(string cacheKey, string path, CancellationToken cancel = default)
        => SendAsync<Response>(new Request { Op = "notifyMeshBuilt", CacheKey = cacheKey, Path = path }, cancel);

    /// <summary>Ship a live scene capture for an out-of-process build of the exact zone
    /// variant. Server must ack immediately (build runs async; poll zoneStatus).</summary>
    public Task<Response?> BuildZoneAsync(Zone.SceneCaptureDto scene, CancellationToken cancel = default)
        => SendAsync<Response>(new Request { Op = "buildZone", CacheKey = scene.CacheKey, Scene = scene }, cancel);

    /// <summary>Feedback into the mesh-learning channel: a traversal that succeeded where
    /// the mesh said no ("direct"), or a planned leg that failed. Fire-and-forget.</summary>
    public Task<Response?> ReportTraversalAsync(string cacheKey, float[] from, float[] to, string mode, bool success, CancellationToken cancel = default)
        => SendAsync<Response>(new Request { Op = "reportTraversal", CacheKey = cacheKey, From = from, To = to, Mode = mode, Success = success }, cancel);

    /// <summary>Best-effort ~10 Hz player-position push for Mnemosyne's viewer; dropped
    /// samples are harmless (server keeps only the latest).</summary>
    public Task<Response?> UpdateGameStateAsync(string cacheKey, uint territoryId, float[] pos, float rotation, bool flying,
        string? character = null, ulong contentId = 0, CancellationToken cancel = default)
        => SendAsync<Response>(new Request
        {
            Op = "updateGameState",
            CacheKey = cacheKey,
            TerritoryId = territoryId,
            Pos = pos,
            Rotation = rotation,
            Flying = flying,
            // fleet identity: one service serves every game client on this PC, so say who we are
            Character = character,
            ContentId = contentId == 0 ? null : contentId,
        }, cancel);

    // ---- vnavmesh gate parity (added 2026-08-24) --------------------------------------
    // These back the Ariadne.Nav.* / Ariadne.Query.Mesh.* IPC gates so consumers can be
    // pointed at Mnemosyne while vnavmesh is still installed, and the two compared.

    public Task<FindPathResponse?> FindPathAsync(string cacheKey, float[] from, float[] to, bool fly,
        float? tolerance, float[]? avoidCenter, float avoidRadius, CancellationToken cancel = default,
        float[][]? avoid = null, float[][]? obstacles = null)
        => SendAsync<FindPathResponse>(new Request
        {
            Op = "findPath", CacheKey = cacheKey, From = from, To = to, Fly = fly,
            Tolerance = tolerance,
            AvoidCenter = avoidCenter,
            AvoidRadius = avoidCenter == null ? null : avoidRadius,
            Avoid = avoid,
            Obstacles = obstacles,
        }, cancel);

    public Task<PointResponse?> NearestPointAsync(string cacheKey, float[] point, float halfExtentXZ, float halfExtentY,
        bool reachableOnly, CancellationToken cancel = default)
        => SendAsync<PointResponse>(new Request
        {
            Op = "nearestPoint", CacheKey = cacheKey, Point = point,
            HalfExtentXZ = halfExtentXZ, HalfExtentY = halfExtentY, ReachableOnly = reachableOnly,
        }, cancel);

    public Task<OnMeshResponse?> IsPointOnMeshAsync(string cacheKey, float[] point, float halfExtentY,
        bool allowUnreachable, CancellationToken cancel = default)
        => SendAsync<OnMeshResponse>(new Request
        {
            Op = "isPointOnMesh", CacheKey = cacheKey, Point = point,
            HalfExtentY = halfExtentY, AllowUnreachable = allowUnreachable,
        }, cancel);

    public Task<PointResponse?> PointOnFloorAsync(string cacheKey, float[] point, float halfExtentXZ,
        bool allowUnreachable, CancellationToken cancel = default)
        => SendAsync<PointResponse>(new Request
        {
            Op = "pointOnFloor", CacheKey = cacheKey, Point = point,
            HalfExtentXZ = halfExtentXZ, AllowUnreachable = allowUnreachable,
        }, cancel);

    public Task<BitmapResponse?> BuildBitmapAsync(string cacheKey, float[][] startingPoints, string filename,
        float pixelSize, float[]? minBounds, float[]? maxBounds, CancellationToken cancel = default)
        => SendAsync<BitmapResponse>(new Request
        {
            Op = "buildBitmap", CacheKey = cacheKey, StartingPoints = startingPoints, Filename = filename,
            PixelSize = pixelSize, MinBounds = minBounds, MaxBounds = maxBounds,
        }, cancel);

    /// <summary>Grid-reachability window ("where can I walk from here?") for exploration
    /// consumers. Additive op (spec'd 2026-09-14): a server that predates it answers unknown-op,
    /// which the broker reports as `failed` — never as a plausible empty grid. minY/maxY NaN
    /// means "no height band" and is omitted from the request.</summary>
    public Task<ReachableCellsResponse?> ReachableCellsAsync(string cacheKey, float[] from, float radius,
        float cellSize, float minY, float maxY, CancellationToken cancel = default)
        => SendAsync<ReachableCellsResponse>(new Request
        {
            Op = "reachableCells",
            CacheKey = cacheKey,
            From = from,
            Radius = radius,
            CellSize = cellSize,
            MinY = float.IsNaN(minY) ? null : minY,
            MaxY = float.IsNaN(maxY) ? null : maxY,
        }, cancel);

    /// <summary>The served mesh around a point, for the in-game overlay (spec'd 2026-10-04). A
    /// server that predates it answers unknown-op.</summary>
    public Task<MeshNearResponse?> MeshNearAsync(string cacheKey, float[] point, float radius, CancellationToken cancel = default)
        => SendAsync<MeshNearResponse>(new Request { Op = "meshNear", CacheKey = cacheKey, Point = point, Radius = radius }, cancel);

    private async Task<TResp?> SendAsync<TResp>(Request request, CancellationToken cancel) where TResp : Response
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancel);
        await _gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (!await EnsureConnectedAsync(linked.Token).ConfigureAwait(false))
                return null;
            request.Id = ++_nextId;
            return await ExchangeAsync<TResp>(request, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // A request timeout usually means the server went away but the pipe handle is a
            // zombie (IsConnected stays true until an I/O op fails, and writes can buffer
            // silently) - without dropping, every later request hangs for the full timeout
            // and the client never reconnects. Drop is idempotent, so the dispose path is fine.
            Drop();
            return null;
        }
        catch (Exception ex)
        {
            _logWarning($"[Mnemosyne] Request '{request.Op}' failed, dropping connection: {ex.Message}");
            Drop();
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    // Caller holds _gate.
    private async Task<TResp?> ExchangeAsync<TResp>(Request request, CancellationToken cancel) where TResp : Response
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(RequestTimeout);

        await _writer!.WriteLineAsync(JsonSerializer.Serialize(request, Protocol.JsonOptions).AsMemory(), timeout.Token).ConfigureAwait(false);
        await _writer.FlushAsync(timeout.Token).ConfigureAwait(false);

        while (true)
        {
            var line = await _reader!.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (line == null)
                throw new IOException("pipe closed by server");
            var resp = JsonSerializer.Deserialize<TResp>(line, Protocol.JsonOptions);
            if (resp != null && resp.Id == request.Id)
                return resp;
            // stale answer to a request that timed out earlier — skip and keep reading
        }
    }

    // Caller holds _gate.
    private async Task<bool> EnsureConnectedAsync(CancellationToken cancel)
    {
        if (IsConnected)
            return true;
        Drop();

        if (DateTime.UtcNow < _nextConnectAttempt)
            return false;

        // No pipe at all means nobody is serving meshes. Start the service rather than
        // making the user remember to; the connect below will still fail this cycle (the
        // server needs a moment to listen) and the normal backoff retry picks it up.
        // Named pipes surface in the filesystem namespace, so this is an exact test and
        // costs nothing — much better than eating the 2s connect timeout to find out.
        // null from the provider means autostart is off; "" means "find it yourself"
        if (_serviceExePath?.Invoke() is { } exeHint && !File.Exists($@"\\.\pipe\{_pipeName}"))
            ServiceLauncher.TryLaunch(exeHint, _logInfo);

        try
        {
            var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                await pipe.ConnectAsync(connectTimeout.Token).ConfigureAwait(false);
            }
            _pipe = pipe;
            if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverPid))
            {
                ServerProcessId = (int)serverPid;
                ServerProcessPath = ProcessPath((int)serverPid);
            }
            _reader = new StreamReader(pipe, leaveOpen: true);
            _writer = new StreamWriter(pipe, leaveOpen: true) { NewLine = "\n" };

            var hello = await ExchangeAsync<HelloResponse>(new Request { Id = ++_nextId, Op = "hello" }, cancel).ConfigureAwait(false);
            if (hello is not { Ok: true } || hello.Protocol != Protocol.Version)
            {
                _logWarning($"[Mnemosyne] Incompatible server (protocol {hello?.Protocol.ToString() ?? "none"}, expected {Protocol.Version})");
                Drop();
                _nextConnectAttempt = DateTime.UtcNow + MaxBackoff; // wrong server won't fix itself quickly
                return false;
            }

            ServerApp = $"{hello.App} {hello.Version}";
            ServerExePath = hello.ExePath is { Length: > 0 } ? hello.ExePath : null;
            ServerBuiltAt = hello.BuiltAt is { Length: > 0 } ? hello.BuiltAt : null;

            // A service that is not the one this package ships, and that nothing chose: stop it,
            // and the reconnect finds the pipe absent and starts the bundle (ServiceLauncher.WhyReplace).
            if (_serviceExePath?.Invoke() is { } configured
                && ServiceLauncher.WhyReplace(ServiceLauncher.Resolve(configured), ServerExePath,
                    BundledService.PayloadDir(ServiceLauncher.PluginDir) != null) is { } why
                && ServiceLauncher.Replace(why, _logWarning, ServerProcessId))
            {
                Drop();
                _nextConnectAttempt = DateTime.UtcNow + TimeSpan.FromSeconds(3);
                return false;
            }
            _backoff = InitialBackoff;
            _nextConnectAttempt = DateTime.MinValue;
            _logInfo($"[Mnemosyne] Connected to {ServerApp} (protocol {hello.Protocol}, mesh v{hello.MeshVersion})");
            if (ServerProcessId is { } servedBy)
                _logInfo($"[Mnemosyne] Pipe served by pid {servedBy}: {ServerProcessPath ?? "path unknown"}");
            // Which *build* is answering, not just which app. The machine ran a service built
            // 2026-09-12 for a week while the tree moved on and nothing said so — not the window,
            // not the log. Both ends name it now, and a service that is not the build the marker
            // points at gets called out, because that is what a half-finished restart looks like
            // from here (and what "the fix isn't in yet" looks like when it is).
            if (hello.ExePath is { Length: > 0 } runningBuild)
            {
                _logInfo($"[Mnemosyne] Running build: {runningBuild} ({hello.BuiltAt ?? "unknown"})");
                if (ServiceLauncher.ResolveExe(null) is { } expected
                    && !string.Equals(expected.TrimEnd('\\'), runningBuild.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    _logWarning($"[Mnemosyne] Running service is not the marker's build — running {runningBuild}, marker {expected}; `run-service.ps1 -Restart` fixes it");
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancel.IsCancellationRequested)
        {
            Drop();
            _nextConnectAttempt = DateTime.UtcNow + _backoff;
            _logInfo($"[Mnemosyne] Connect failed ({ex.GetType().Name}), next attempt in {_backoff.TotalSeconds:0}s");
            _backoff = _backoff + _backoff <= MaxBackoff ? _backoff + _backoff : MaxBackoff;
            return false;
        }
    }

    // Simulates connection loss (e.g. server restart) without waiting for an IO error.
    internal void DropForTest() => Drop();

    private static string? ProcessPath(int pid)
    {
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(pid);
            return proc.MainModule?.FileName ?? proc.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null; // gone already, or not ours to inspect
        }
    }

    private void Drop()
    {
        // Every disposal here can itself throw on a broken pipe — StreamWriter.Dispose
        // flushes, and flushing a dead pipe raises IOException. Drop runs precisely when
        // the connection is broken, so swallowing these is correct, and letting them out
        // was a real bug: it faulted the pusher's fire-and-forget task at 10 Hz and made
        // plugin Dispose fail ("unload error") when the client was torn down mid-outage.
        ServerApp = null;
        ServerExePath = null;
        ServerBuiltAt = null;
        ServerProcessId = null;
        ServerProcessPath = null;
        // The pipe first. Disposing the writer flushes it, and a flush is a synchronous write:
        // with the handle still open and the service slow to read (it is mid-build, or gone
        // quiet), that write waits - on the game's main thread, when this runs from the
        // plugin's unload. With the handle closed the flush fails at once, which is swallowed.
        try { _pipe?.Dispose(); } catch { }
        try { _writer?.Dispose(); } catch { }
        try { _reader?.Dispose(); } catch { }
        _reader = null;
        _writer = null;
        _pipe = null;
    }
}
