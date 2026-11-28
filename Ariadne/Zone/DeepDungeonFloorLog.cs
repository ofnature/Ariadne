using FFXIVClientStructs.FFXIV.Client.Game.Event;
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Ariadne.Zone;

/// <summary>
/// What tells one deep-dungeon floor from another, logged so a floor tag for the zone key can be built
/// from what actually changes. Pilgrim's Traverse, 2026-11-21: every floor of a set shares one key
/// (bg, filter, festivals, zone SGs do not move), so a capture taken on one floor would be served on
/// the next, whose corridors are walled differently.
///
/// <para>On each floor, a few seconds after arrival and again later (walls may be set after the
/// layout loads), logs the floor, ActiveLayoutIndex, LayoutInitializationType and the 5x5 room flags,
/// with a fingerprint of the collision that is switched on. Each snapshot also writes the full list of
/// active collision pieces to <c>dd-floors/</c> in the plugin config folder, to diff floor against
/// floor.</para>
/// </summary>
internal sealed unsafe class DeepDungeonFloorLog(string configDir, Func<string> currentKey)
{
    private static readonly TimeSpan[] SnapshotsAfter = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(15)];

    private string _key = "";
    private int _floor = -1;
    private DateTime _arrived;
    private int _taken;

    public void Tick()
    {
        var key = currentKey();
        var dd = EventFramework.Instance() is var ef && ef != null ? ef->GetInstanceContentDeepDungeon() : null;
        if (dd == null || key.Length == 0)
        {
            if (key.Length == 0)
                _key = ""; // a floor change passes through an empty key: the next floor is new even if its number repeats
            return;
        }
        if (key != _key || dd->Floor != _floor)
        {
            _key = key;
            _floor = dd->Floor;
            _arrived = DateTime.UtcNow;
            _taken = 0;
        }
        if (_taken >= SnapshotsAfter.Length || DateTime.UtcNow - _arrived < SnapshotsAfter[_taken])
            return;
        _taken++;
        try
        {
            Snapshot(dd, key);
        }
        catch (Exception e)
        {
            Service.Log.Warning($"[DeepDungeon] floor snapshot failed: {e.Message}");
        }
    }

    private void Snapshot(FFXIVClientStructs.FFXIV.Client.Game.InstanceContent.InstanceContentDeepDungeon* dd, string key)
    {
        var rooms = new StringBuilder(25 * 3);
        foreach (var r in dd->MapData)
            rooms.Append(((byte)r).ToString("X2")).Append(' ');

        var scene = new SceneDefinition();
        scene.FillFromActiveLayout();
        var pieces = scene.BgParts
            .Select(p => $"bg  {p.key:X16} {(p.analytic ? "analytic" : scene.MeshPaths.GetValueOrDefault(p.crc, "?"))} ({p.transform.Translation.X:f1}, {p.transform.Translation.Y:f1}, {p.transform.Translation.Z:f1})")
            .Concat(scene.Colliders.Select(c => $"col {c.key:X16} {c.type} {scene.MeshPaths.GetValueOrDefault(c.crc, "")} ({c.transform.Translation.X:f1}, {c.transform.Translation.Y:f1}, {c.transform.Translation.Z:f1})"))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();
        var walls = pieces.Count(p => p.Contains("wall", StringComparison.OrdinalIgnoreCase));
        var hash = IslandLayout.Hash(Encoding.UTF8.GetBytes(string.Join('\n', pieces)));
        var wallHash = IslandLayout.Hash(Encoding.UTF8.GetBytes(string.Join('\n', pieces.Where(p => p.Contains("wall", StringComparison.OrdinalIgnoreCase)))));

        var when = $"{(DateTime.UtcNow - _arrived).TotalSeconds:0}s";
        Service.Log.Information($"[DeepDungeon] floor {dd->Floor} (dungeon {dd->DeepDungeonId}) +{when}: layout index {dd->ActiveLayoutIndex}, "
            + $"init type {dd->LayoutInitializationType}, rooms [{rooms.ToString().TrimEnd()}]; active collision {pieces.Count} pieces "
            + $"(hash {hash}), {walls} wall pieces (hash {wallHash}) in '{key}'");

        var dir = Path.Combine(configDir, "dd-floors");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-f{dd->Floor:D3}-{when}.txt");
        File.WriteAllLines(file, new[]
        {
            $"key {key}",
            $"floor {dd->Floor} dungeon {dd->DeepDungeonId} layout index {dd->ActiveLayoutIndex} init type {dd->LayoutInitializationType}",
            $"rooms {rooms.ToString().TrimEnd()}",
            $"hash {hash} walls {wallHash}",
        }.Concat(pieces));
    }
}
