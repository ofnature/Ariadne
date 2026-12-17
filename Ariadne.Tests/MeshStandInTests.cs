using Ariadne.Ipc;
using Ariadne.Mnemosyne;
using Ariadne.Seeding;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Numerics;
using System.Text.Json;

namespace Ariadne.Tests;

/// <summary>Another season's mesh answering for a town until this season's is built.</summary>
public class MeshStandInTests : IDisposable
{
    private const string Limsa = "ffxiv_sea_s1_twn_s1t1_level_s1t1__11F93__102__0";
    private const string LimsaLast = "ffxiv_sea_s1_twn_s1t1_level_s1t1__11F93__54__0";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ariadne-standin-" + Guid.NewGuid().ToString("N")[..8]);
    private string Captured => Path.Combine(_root, "captured");
    private string Cache => Path.Combine(_root, "cache");

    public MeshStandInTests()
    {
        Directory.CreateDirectory(Captured);
        Directory.CreateDirectory(Cache);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static string Mesh(string directory, string key, DateTime written, uint version = NavmeshHeader.CurrentVersion)
    {
        var path = Path.Combine(directory, key + ".navmesh");
        File.WriteAllBytes(path, [.. BitConverter.GetBytes(NavmeshHeader.ExpectedMagic), .. BitConverter.GetBytes(version),
            .. BitConverter.GetBytes(0), 0xAB]);
        File.SetLastWriteTimeUtc(path, written);
        return path;
    }

    private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(Limsa, LimsaLast, true)]
    [InlineData(Limsa, "ffxiv_sea_s1_twn_s1t1_level_s1t1__11F93____0", true)] // no season at all
    [InlineData(Limsa, Limsa, false)]
    [InlineData(Limsa, "ffxiv_sea_s1_twn_s1t1_level_s1t1__1BEEB__54__0", false)] // another filter
    [InlineData(Limsa, "ffxiv_sea_s1_twn_s1t1_level_s1t1__11F93__54__1.3", false)] // another shared-group state
    [InlineData(Limsa, "ffxiv_sea_s1_twn_s1t2_level_s1t2__11F93__54__0", false)] // another zone
    [InlineData(Limsa, "ffxiv_sea_s1_twn_s1t1_level_s1t1", false)] // an offline build of the bare zone
    [InlineData("ffxiv_fst_f1_fld_f1f1_level_f1f1__10944__102__0", "ffxiv_fst_f1_fld_f1f1_level_f1f1__10944__54__0", true)]
    // there the "season" is the stop the boat is at, or how far the star is built
    [InlineData("ffxiv_ocn_o1_ang_o1a1_level_o1a1__3D9A4__10065__0", "ffxiv_ocn_o1_ang_o1a1_level_o1a1__3D9A4__30065__0", false)]
    [InlineData("ffxiv_cos_c1_cos_c1w1_level_c1w1__1__36009E__0", "ffxiv_cos_c1_cos_c1w1_level_c1w1__1__35009E__0", false)]
    // two islands are two places
    [InlineData("ffxiv_hou_xx_hou_h1m2_level_h1m2__40CB5__102__0__mji-aaaaaaaa", "ffxiv_hou_xx_hou_h1m2_level_h1m2__40CB5____0__mji-bbbbbbbb", false)]
    public void OnlyTheSeasonMayDiffer_AndOnlyWhereItIsDecoration(string wanted, string candidate, bool matches)
        => Assert.Equal(matches, MeshStandIn.Matches(wanted, candidate));

    [Fact]
    public void LiveCapturesComeFirst_ThenTheNewest_AndOldFormatsNotAtAll()
    {
        Mesh(Cache, "ffxiv_sea_s1_twn_s1t1_level_s1t1__11F93__AE__0", T0.AddDays(9)); // newest, but not a live capture
        Mesh(Captured, "ffxiv_sea_s1_twn_s1t1_level_s1t1__11F93__AF__0", T0);
        Mesh(Captured, LimsaLast, T0.AddDays(2));
        Mesh(Captured, "ffxiv_sea_s1_twn_s1t1_level_s1t1__11F93__1E__0", T0.AddDays(5), version: 24); // would start a build

        Assert.Equal([LimsaLast, "ffxiv_sea_s1_twn_s1t1_level_s1t1__11F93__AF__0", "ffxiv_sea_s1_twn_s1t1_level_s1t1__11F93__AE__0"],
            MeshStandIn.Find(Limsa, [Captured, Cache, Path.Combine(_root, "absent")]));
    }

    [Fact]
    public async Task ATownWithNoMeshYet_RoutesOnLastSeasons_ThenOnItsOwn()
    {
        var standInPath = Mesh(Captured, LimsaLast, T0);
        var ownPath = Path.Combine(Captured, Limsa + ".navmesh");
        var built = false;
        var routedOn = new ConcurrentQueue<string>();
        using var rig = new Rig(this, req =>
        {
            var id = req.GetProperty("id").GetInt32();
            var key = req.TryGetProperty("cacheKey", out var k) ? k.GetString() : null;
            switch (req.GetProperty("op").GetString())
            {
                case "zoneStatus":
                    return new { id, ok = true, status = Volatile.Read(ref built) || key != Limsa ? "cached" : "missing", version = 25, progress = -1f };
                case "getMesh":
                    var path = key == LimsaLast ? standInPath : key == Limsa && Volatile.Read(ref built) ? ownPath : null;
                    return path != null ? new { id, ok = true, path, version = 25 } : new { id, ok = false, error = "missing" };
                case "findPath":
                    routedOn.Enqueue(key!);
                    return new { id, ok = true, result = "ok", waypoints = new[] { new[] { 0f, 0f, 0f }, new[] { 1f, 0f, 1f } } };
                default:
                    return new { id, ok = false, error = "unknown op" };
            }
        });

        rig.Broker.OnZoneChanged(Limsa);
        await Until(() => rig.Broker.NavIsReady, 2000); // sooner than the 3 s the retries alone take
        Assert.Equal(LimsaLast, rig.Broker.Current.StandInKey);
        Assert.Null(rig.Broker.Current.MeshPath);
        Assert.Equal("", await rig.Broker.RequestMeshAsync()); // never handed out as this zone's mesh
        Assert.Equal(2, (await rig.Broker.FindPathDetailedAsync(Vector3.Zero, Vector3.One, false)).Waypoints.Count);

        Mesh(Captured, Limsa, T0.AddDays(1));
        Volatile.Write(ref built, true);
        await Until(() => rig.Broker.Current.StandInKey == null, 12_000);
        Assert.True(rig.Broker.NavIsReady);
        Assert.Equal(ownPath, rig.Broker.Current.MeshPath);
        await rig.Broker.FindPathDetailedAsync(Vector3.Zero, Vector3.One, false);
        Assert.Equal([LimsaLast, Limsa], routedOn);
    }

    [Fact]
    public async Task WithNoOtherSeason_TheZoneStaysNotReady()
    {
        using var rig = new Rig(this, req =>
        {
            var id = req.GetProperty("id").GetInt32();
            return req.GetProperty("op").GetString() == "zoneStatus"
                ? new { id, ok = true, status = "missing", version = 0, progress = -1f }
                : new { id, ok = false, error = "missing" };
        });

        rig.Broker.OnZoneChanged(Limsa);
        await Until(() => rig.Broker.Current.Status == ZoneMeshStatus.Missing, 8000);
        Assert.False(rig.Broker.NavIsReady);
        Assert.Null(rig.Broker.Current.StandInKey);
    }

    private static async Task Until(Func<bool> condition, int timeoutMs)
    {
        for (var waited = 0; !condition(); waited += 25)
        {
            Assert.True(waited < timeoutMs, $"not within {timeoutMs} ms");
            await Task.Delay(25);
        }
    }

    /// <summary>The real broker and client against a pipe server in this process.</summary>
    private sealed class Rig : IDisposable
    {
        public MeshBroker Broker { get; }

        public Rig(MeshStandInTests test, Func<JsonElement, object> handler)
        {
            var pipe = $"ariadne-test-{Guid.NewGuid():N}";
            _ = Serve(pipe, handler);
            // vnavmesh counts as absent while the compat layer owns its gates, so this needs no Dalamud
            Broker = new MeshBroker(new MnemosyneClient(_ => { }, _ => { }, pipe), new CacheSeeder(Path.Combine(test._root, "client")),
                new VnavIpc(null!, () => true), () => false, () => false,
                _ => Task.FromResult<Zone.SceneCaptureDto?>(null), _ => { }, [test.Captured, test.Cache]);
        }

        public void Dispose() => Broker.Dispose();

        private static async Task Serve(string pipe, Func<JsonElement, object> handler)
        {
            await using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await server.WaitForConnectionAsync();
            try
            {
                using var reader = new StreamReader(server, leaveOpen: true);
                await using var writer = new StreamWriter(server, leaveOpen: true) { NewLine = "\n", AutoFlush = true };
                while (await reader.ReadLineAsync() is { } line)
                {
                    var req = JsonDocument.Parse(line).RootElement;
                    await writer.WriteLineAsync(JsonSerializer.Serialize(req.GetProperty("op").GetString() == "hello"
                        ? new { id = req.GetProperty("id").GetInt32(), ok = true, protocol = 1, app = "test", version = "0", meshVersion = 25 }
                        : handler(req)));
                }
            }
            catch (IOException)
            {
                // the client went away: the test is over
            }
        }
    }
}
