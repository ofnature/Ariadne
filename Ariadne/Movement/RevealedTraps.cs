using FFXIVClientStructs.FFXIV.Client.Game.Event;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Ariadne.Movement;

/// <summary>
/// Keeps every walking route Ariadne plans in a deep dungeon off the traps that are revealed
/// (2026-11-21, Pilgrim's Traverse). A trap is server-side until a Pomander of Sight reveals it, or
/// it is sprung: only then is it an object in the table, so only those count. Charon's community
/// trap spots are history, not fact, and stay Charon's.
///
/// <para>The traps go to the service as findPath <c>obstacles</c>: padded round like the solids the
/// mesh never carved, so a route bends round a trap inside the one corridor poly it shares with
/// it. Every consumer's route gets this (Charon's follow, Theseus, Odysseus, anything on the
/// vnavmesh gates), since they all plan through the broker.</para>
/// </summary>
internal sealed class RevealedTraps(Action<string> log)
{
    /// <summary>The trap objects, as Charon's DeepDungeonIds lists them. Recent deep dungeons use one
    /// id for every trap kind; Pilgrim's Traverse shows 2007182 (Landmine) and 2014939.</summary>
    public static readonly HashSet<uint> TrapIds =
    [
        2007182, // Landmine
        2007183, // Luring Trap
        2007184, // Enfeebling Trap
        2007185, // Impeding Trap
        2007186, // Toad Trap
        2009504, // Odder Trap
        2013284, // Owlet Trap
        2014939, // Fae Trap (Pilgrim's Traverse)
    ];

    /// <summary>How wide a trap is treated. Charon draws traps 1.7 y across, and the service adds
    /// its usual 1 y of clearance on top, which also clears Charon's own 2.5 y check.</summary>
    public const float Radius = 1.7f;

    private const float ScanRange = 80f;
    private static readonly TimeSpan ScanInterval = TimeSpan.FromMilliseconds(250);

    private DateTime _nextScan;

    /// <summary>Revealed traps near the player, refreshed from the framework thread.</summary>
    public volatile Vector3[] Nearby = [];

    public unsafe void Tick(Vector3? player)
    {
        var now = DateTime.UtcNow;
        if (now < _nextScan)
            return;
        _nextScan = now + ScanInterval;

        var ef = EventFramework.Instance();
        if (player is not { } here || ef == null || ef->GetInstanceContentDeepDungeon() == null)
        {
            if (Nearby.Length > 0)
                Nearby = [];
            return;
        }

        var found = new List<Vector3>();
        foreach (var obj in Service.ObjectTable)
        {
            if (obj.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventObj || !TrapIds.Contains(obj.BaseId))
                continue;
            if (Vector3.Distance(obj.Position, here) <= ScanRange)
                found.Add(obj.Position);
        }
        if (found.Count != Nearby.Length)
            log(found.Count == 0
                ? "[Traps] no revealed traps nearby"
                : $"[Traps] routes now keep clear of {found.Count} revealed trap(s)");
        Nearby = [.. found];
    }
}
