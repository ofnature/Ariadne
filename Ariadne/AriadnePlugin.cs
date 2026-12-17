using Ariadne.Config;
using Ariadne.Ipc;
using Ariadne.Mnemosyne;
using Ariadne.Movement;
using Ariadne.Seeding;
using Ariadne.Travel;
using Ariadne.Windows;
using Ariadne.Zone;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using static Ariadne.Service;

namespace Ariadne;

/// <summary>
/// Ariadne — bridge between the game session and Mnemosyne's out-of-process navmesh cache.
///
/// <para>Zone changes flow: ZoneWatcher → MeshBroker (Mnemosyne query → auto-seed →
/// vnavmesh reload nudge). Consumers use the <c>Ariadne.*</c> IPC surface. Design and
/// phased scope live in <c>PLAN.md</c> at the repo root (local-only).</para>
/// </summary>
public sealed class AriadnePlugin : IDalamudPlugin
{
    private const string CommandMain = "/ariadne";
    private const string CommandShort = "/aria";

    public static string PluginVersion { get; } =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    private readonly WindowSystem _windowSystem = new("Ariadne");
    private readonly Windows.Dock.EdgeDockWindow _edgeDock;
    private readonly Windows.Dock.DockLayoutShare _dockLayout;
    private readonly AriadneConfig _config;
    private readonly ZoneWatcher _zoneWatcher;
    private readonly DeepDungeonFloorLog _deepDungeonLog;
    private readonly RevealedTraps _traps;
    private readonly AvoidCircles _avoidCircles;
    private readonly MeshBroker _broker;
    private readonly ReadyTracker _tracker;
    private readonly GameStatePusher _pusher;
    private readonly PathIsRunningSignal _signal;
    private readonly PathFollower _follower;
    private readonly MoveRequest _move;
    private readonly TeleportService _teleports;
    private readonly DtrProvider _dtr;
    private readonly WaypointOverlay _overlay;
    private readonly CollisionOverlay _collision;
    private readonly MeshOverlay _meshOverlay;
    private readonly HuntMarks _hunts;
    private readonly AriadneIpc _ipc;
    private readonly VnavCompatIpc _vnavCompat;
    private readonly MainWindow _mainWindow;
    private readonly bool[] _navReadyShared;

    public AriadnePlugin(IDalamudPluginInterface pluginInterface)
    {
        pluginInterface.Create<Service>();

        _config = PluginInterface.GetPluginConfig() as AriadneConfig ?? new AriadneConfig();
        MainThreadTrace.Start(PluginInterface.ConfigDirectory.FullName);

        // vnavmesh's meshcache is a sibling of our own config directory
        var vnavCacheDir = Path.Combine(
            PluginInterface.ConfigDirectory.Parent!.FullName, "vnavmesh", "meshcache");

        var client = new MnemosyneClient(m => Log.Information(m), m => Log.Warning(m),
            serviceExePath: () => _config.AutoStartMnemosyne ? _config.MnemosyneServicePath : null);
        // _vnavCompat is assigned below; the lambda only runs on ticks, after the constructor
        var vnav = new VnavIpc(PluginInterface, () => _vnavCompat?.Owned == true, m => Log.Information(m));
        _broker = new MeshBroker(client, new CacheSeeder(vnavCacheDir), vnav,
            () => _config.AutoSeed, () => _config.BuildOnMiss,
            cacheKey => Framework.RunOnFrameworkThread(() =>
            {
                using var trace = MainThreadTrace.Enter("scene capture");
                try { return SceneCapture.CaptureActive(cacheKey); }
                catch (Exception ex) { Log.Warning($"Scene capture failed: {ex.Message}"); return null; }
            }),
            m => { Log.Information(m); MainThreadTrace.Note(m); },
            // where the service finds meshes, live captures first (MeshStandIn). Always under the
            // real %APPDATA%, whichever data folder this client runs from: the service is shared.
            [
                Path.Combine(ServiceLauncher.AppDataRoot, "Mnemosyne", "captured"),
                Path.Combine(ServiceLauncher.AppDataRoot, "XIVLauncher", "pluginConfigs", "vnavmesh", "meshcache"),
                Path.Combine(ServiceLauncher.AppDataRoot, "Mnemosyne", "built"),
            ]);

        // Two pipelines can be measured now, and each is recorded when it answers: vnavmesh's own
        // build or cache load (the milestone-5 comparison) and Ariadne's, whose number is the one
        // that survives vnavmesh being uninstalled. A pipeline that is not present simply does not
        // hold the measurement open.
        _tracker = new ReadyTracker(
            () => new MeshReadiness(vnav.IsAvailable, vnav.IsReady, vnav.BuildProgress),
            () => new MeshReadiness(client.IsConnected, _broker.NavIsReady, _broker.NavBuildProgress),
            () => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency);

        _zoneWatcher = new ZoneWatcher(Framework);
        _deepDungeonLog = new DeepDungeonFloorLog(PluginInterface.ConfigDirectory.FullName, () => _zoneWatcher.CurrentCacheKey);

        _pusher = new GameStatePusher(SampleGameState,
            s => client.UpdateGameStateAsync(s.CacheKey, s.TerritoryId, [s.Pos.X, s.Pos.Y, s.Pos.Z], s.Rotation, s.Flying,
                s.Character));

        _signal = new PathIsRunningSignal(PluginInterface, () => _config.MirrorVnavPathIsRunning);
        _follower = new PathFollower(_config, _signal);
        // Teleport legs: Lifestream executes, the aetheryte sheet places, the character's own
        // attunements gate. Blocked wherever a teleport is impossible or unwanted.
        _teleports = new TeleportService(
            new LifestreamIpc(PluginInterface, m => Log.Information(m)),
            AetheryteCatalog.FromSheet(DataManager, m => Log.Warning(m)),
            _config,
            () => ClientState.TerritoryType,
            () => Condition[ConditionFlag.BoundByDuty] || Condition[ConditionFlag.InCombat]
                || Condition[ConditionFlag.RidingPillion] || Condition[ConditionFlag.BetweenAreas],
            () => Condition[ConditionFlag.Casting] || Condition[ConditionFlag.BetweenAreas]
                || Condition[ConditionFlag.BetweenAreas51],
            ReadAttunedAetherytes);
        _move = new MoveRequest(_broker, _follower, _config, () => ObjectTable.LocalPlayer?.Position,
            id => ObjectTable.SearchById(id) is { } o ? (o.Position, o.HitboxRadius) : null,
            _teleports, new FlightControl(), m => { Log.Information(m); MainThreadTrace.Note(m); });

        _hunts = new HuntMarks(_config, m => Log.Information(m));
        _broker.AvoidMarks = () => _hunts.Nearby;
        _traps = new RevealedTraps(m => Log.Information(m));
        _avoidCircles = new AvoidCircles(m => Log.Information(m));
        _broker.Obstacles = () =>
        {
            var traps = _traps.Nearby;
            var circles = _avoidCircles.Current;
            var stalls = _move.StallCircles; // what the move in progress has stalled against
            return [.. traps.Select(t => new[] { t.X, t.Y, t.Z, RevealedTraps.Radius }),
                .. circles.Select(c => new[] { c.X, c.Y, c.Z, c.W }),
                .. stalls.Select(c => new[] { c.X, c.Y, c.Z, c.W })];
        };
        _move.Hunts = _hunts;
        _ipc = new AriadneIpc(PluginInterface, _broker, () => _zoneWatcher.CurrentCacheKey, _follower, _move,
            () => _config.SyncGateBudgetMs, () => _vnavCompat?.Owned == true, _hunts, _avoidCircles);

        // Registers nothing until its first Tick, so the window lambdas never run before
        // _mainWindow is assigned.
        _vnavCompat = new VnavCompatIpc(PluginInterface, _config, SaveConfig, _broker, _follower, _move,
            () => _mainWindow!.IsOpen, v => _mainWindow!.IsOpen = v, m => Log.Information(m));

        _overlay = new WaypointOverlay(_config, _follower, () => ObjectTable.LocalPlayer?.Position);
        _collision = new CollisionOverlay(_config, () => ObjectTable.LocalPlayer?.Position);
        _meshOverlay = new MeshOverlay(_config, _broker, () => ObjectTable.LocalPlayer?.Position);
        _mainWindow = new MainWindow(
            _config, SaveConfig, _broker, vnav, _vnavCompat, _zoneWatcher, _tracker, _pusher, _follower, _move, _overlay, _collision, _meshOverlay, _hunts,
            () => ObjectTable.LocalPlayer?.Position);
        _windowSystem.AddWindow(_mainWindow);

        // The edge dock: the main window's body behind a tab on a screen edge, with its own edge and spot
        // along it (dragging stores new ones). The layout is shared with Daedalus's and Charon's tabs so
        // none cover each other; tabs wanting the same spot put Daedalus first (order 10, Charon 20).
        if (_config.MigrateEdgeDock())
            SaveConfig();
        _dockLayout = new Windows.Dock.DockLayoutShare(PluginInterface, "Ariadne", order: 30);
        _edgeDock = new Windows.Dock.EdgeDockWindow(
            [new Windows.Dock.EdgeDockWindow.Tab("main", "Ariadne", () => true, () => _mainWindow.Draw(), 560f)],
            _ => (_config.EdgeDockEdge, _config.EdgeDockAlong),
            (_, edge, along) =>
            {
                (_config.EdgeDockEdge, _config.EdgeDockAlong) = (edge, along);
                SaveConfig();
            },
            _dockLayout);
        _windowSystem.AddWindow(_edgeDock);

        _dtr = new DtrProvider(_config, _broker, _follower, _move, _zoneWatcher, OpenMain);

        // exception-free readiness for per-frame consumers (Minerva probes once a second and
        // eats a try/catch because gate calls throw when a plugin is absent; shared data doesn't)
        _navReadyShared = PluginInterface.GetOrCreateData<bool[]>("ariadne.NavReady", () => [false]);

        PluginInterface.UiBuilder.Draw += Draw;
        PluginInterface.UiBuilder.OpenMainUi += OpenMain;
        PluginInterface.UiBuilder.OpenConfigUi += OpenMain;

        CommandManager.AddHandler(CommandMain, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the Ariadne status window. '/ariadne capture' rebuilds this zone from the live layout; '/ariadne aetherytes' lists the zone's crystals as the teleport planner sees them; '/ariadne trace' prints the version and the trace file.",
        });
        CommandManager.AddHandler(CommandShort, new CommandInfo(OnCommand)
        {
            HelpMessage = "Short alias for /ariadne.",
        });

        // Framework subscriptions go last, deliberately. Dalamud constructs plugins off the
        // framework thread, so a tick can land in the middle of this constructor - and both
        // handlers read fields assigned further down. Subscribing early threw a
        // NullReferenceException out of IFramework::Update on load, every load, because
        // ZoneWatcher fires KeyChanged on its first poll and _overlay was still null.
        _zoneWatcher.KeyChanged += _ =>
        {
            var cacheKey = _zoneWatcher.CurrentCacheKey;
            _broker.OnZoneChanged(cacheKey);
            _tracker.OnZoneChanged(cacheKey);
            _overlay.PreviewPath = null; // world coordinates from the old zone are meaningless
            _move.OnZoneChanged(cacheKey); // ... and so are a running path's
        };
        Framework.Update += OnFrameworkTick;
        // Only now: its first poll announces the zone we are already standing in, and the
        // subscription above has to exist to hear it. Started any earlier, a reload left
        // navigation dead until the next zone change.
        _zoneWatcher.Start();

        Log.Information($"Ariadne v{PluginVersion} loaded (vnav cache: {vnavCacheDir}).");
        Log.Information($"plugin folder: {ServiceLauncher.PluginDir} (assembly location: '{typeof(AriadnePlugin).Assembly.Location}'); "
            + $"bundled service: {Mnemosyne.BundledService.PayloadDir(ServiceLauncher.PluginDir) ?? "none in this package"}");
    }

    // Runs on the game's main thread (the manifest does not allow an async unload), so anything
    // that blocks here freezes the game - and an update unloads the plugin whatever it is doing.
    // A client froze during an update while it was pathing (2026-09-28) and left no record of
    // where. Each step names itself now: the heartbeat stops with the first one, so a step that
    // does not return within a second is written to the trace by name.
    public void Dispose()
    {
        MainThreadTrace.Note($"unloading (path running: {_follower.IsRunning}, request in flight: {_move.TaskInProgress})");
        using (Unload("commands and subscriptions"))
        {
            CommandManager.RemoveHandler(CommandMain);
            CommandManager.RemoveHandler(CommandShort);
            Framework.Update -= OnFrameworkTick;
            PluginInterface.UiBuilder.Draw -= Draw;
            PluginInterface.UiBuilder.OpenMainUi -= OpenMain;
            PluginInterface.UiBuilder.OpenConfigUi -= OpenMain;
        }
        using (Unload("dtr entry and windows"))
        {
            _dtr.Dispose();
            _windowSystem.RemoveAllWindows();
            _dockLayout.Dispose();
        }
        using (Unload("vnavmesh.* gates")) _vnavCompat.Dispose();
        using (Unload("Ariadne.* gates")) _ipc.Dispose();
        using (Unload("move request")) _move.Dispose();
        using (Unload("path follower and its hooks")) _follower.Dispose();
        using (Unload("shared flags"))
        {
            _signal.Dispose();
            _navReadyShared[0] = false;
            PluginInterface.RelinquishData("ariadne.NavReady");
        }
        using (Unload("zone watcher")) _zoneWatcher.Dispose();
        using (Unload("broker and pipe client")) _broker.Dispose();
        MainThreadTrace.Note("unloaded");
        MainThreadTrace.Stop();
    }

    private static MainThreadTrace.Scope Unload(string step) => MainThreadTrace.Enter("unload: " + step, anyThread: true);

    private void OnFrameworkTick(Dalamud.Plugin.Services.IFramework fwk)
    {
        MainThreadTrace.Heartbeat();
        using (MainThreadTrace.Enter("ready tracker")) _tracker.Tick();
        using (MainThreadTrace.Enter("compat gate policy")) _vnavCompat.Tick();
        using (MainThreadTrace.Enter("hunt marks")) _hunts.Tick(ClientState.TerritoryType, ObjectTable.LocalPlayer?.Position);
        using (MainThreadTrace.Enter("revealed traps")) _traps.Tick(ObjectTable.LocalPlayer?.Position);
        using (MainThreadTrace.Enter("game state push")) _pusher.Tick();
        using (MainThreadTrace.Enter("path follower")) _follower.Update(fwk);
        using (MainThreadTrace.Enter("move request update")) _move.Update();
        using (MainThreadTrace.Enter("dtr entry")) _dtr.Update();
        using (MainThreadTrace.Enter("deep dungeon floor log")) _deepDungeonLog.Tick();
        _navReadyShared[0] = _broker.MnemosyneConnected && _broker.NavIsReady;
    }

    private void Draw()
    {
        using (MainThreadTrace.Enter("collision overlay")) _collision.Draw();
        using (MainThreadTrace.Enter("mesh overlay")) _meshOverlay.Draw();
        using (MainThreadTrace.Enter("waypoint overlay")) _overlay.Draw();
        _edgeDock.IsOpen = _config.EdgeDockEnabled && _edgeDock.AnyTab();
        using (MainThreadTrace.Enter("window")) _windowSystem.Draw();
    }

    // The character's attuned aetherytes, with ONE rebuild of the game's teleport list.
    // Dalamud's IAetheryteList rebuilds it on every Length read, and its enumerator reads
    // Length per entry: a foreach over 108 crystals made the game rebuild the list over two
    // hundred times, on the main thread, for every single move request (found 2026-09-28,
    // when one client kept freezing during moves). TeleportService caches what this returns.
    private static unsafe IReadOnlyCollection<uint> ReadAttunedAetherytes()
    {
        var ids = new List<uint>();
        var telepo = FFXIVClientStructs.FFXIV.Client.Game.UI.Telepo.Instance();
        if (telepo == null || ObjectTable.LocalPlayer == null)
            return ids; // reading the list without a character crashes the game
        telepo->UpdateAetheryteList();
        var count = telepo->TeleportList.Count;
        for (var i = 0; i < count; i++)
            ids.Add(telepo->TeleportList[i].AetheryteId);
        return ids;
    }

    // Runs on the framework thread (safe to touch game state); null while loading or logged out.
    private GameStateSample? SampleGameState()
    {
        var cacheKey = _zoneWatcher.CurrentCacheKey;
        if (cacheKey.Length == 0)
            return null;
        var player = ObjectTable.LocalPlayer;
        if (player == null)
            return null;
        return new GameStateSample(cacheKey, ClientState.TerritoryType, player.Position, player.Rotation,
            Condition[ConditionFlag.InFlight] || Condition[ConditionFlag.Diving],
            $"{player.Name.TextValue}@{player.HomeWorld.Value.Name}");
    }

    private void OnCommand(string command, string args)
    {
        // "/ariadne capture" ships the live layout to Mnemosyne and rebuilds this zone even
        // when a mesh already exists - the only way to capture a festival or shared-group
        // variant, since the automatic path only fires on a cache miss.
        if (args.Trim().Equals("capture", StringComparison.OrdinalIgnoreCase))
        {
            _ = _broker.CaptureCurrentZoneAsync();
            Log.Information("[Ariadne] capture requested for the current zone");
            return;
        }
        // "/ariadne trace": which version this is and where it writes its trace
        if (args.Trim().Equals("trace", StringComparison.OrdinalIgnoreCase))
        {
            var where = MainThreadTrace.FilePath
                ?? (MainThreadTrace.StartError.Length > 0 ? $"not recording — {MainThreadTrace.StartError}" : "not recording");
            ChatGui.Print($"[Ariadne] v{PluginVersion}, trace: {where}");
            Log.Information($"[Ariadne] v{PluginVersion}, trace: {where}");
            return;
        }
        // "/ariadne where": the position and zone key, logged, so a spot the mesh gets wrong can be
        // probed offline (Mnemosyne.Cli probe/trace) without guessing coordinates from a screenshot
        if (args.Trim().Equals("where", StringComparison.OrdinalIgnoreCase))
        {
            var p = ObjectTable.LocalPlayer?.Position;
            var line = p is { } at
                ? $"at ({at.X:f1}, {at.Y:f1}, {at.Z:f1}) in '{_broker.CurrentKey}'"
                : "no player";
            ChatGui.Print("[Ariadne] " + line);
            Log.Information("[Ariadne] where: " + line);
            return;
        }
        // "/ariadne aetherytes": the zone's crystals as the teleport planner sees them
        if (args.Trim().Equals("aetherytes", StringComparison.OrdinalIgnoreCase))
        {
            var here = ObjectTable.LocalPlayer?.Position ?? default;
            foreach (var line in _teleports.Describe(here))
            {
                Log.Information("[Aetherytes] " + line);
                ChatGui.Print("[Ariadne] " + line);
            }
            // the live objects in range, to check the catalog's placement against reality
            foreach (var o in ObjectTable)
            {
                if (o.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Aetheryte)
                    continue;
                var line = $"  live object '{o.Name.TextValue}' (base id {o.BaseId}) at {o.Position:f1}";
                Log.Information("[Aetherytes] " + line);
                ChatGui.Print("[Ariadne] " + line);
            }
            return;
        }
        OpenMain();
    }

    private void OpenMain() => _mainWindow.IsOpen = true;

    private void SaveConfig() => PluginInterface.SavePluginConfig(_config);
}
