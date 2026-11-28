using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Ariadne.Movement;

/// <summary>
/// Circles a consumer asks every walking route to keep off, on a lease per owner
/// (<c>Ariadne.Avoid.Circles</c>, 2026-11-22). First user: Charon's likely deep-dungeon trap spots,
/// history rather than fact, so they must never cost a route.
///
/// <para>They go to the service as padded <c>obstacles</c>, like the revealed traps, not as soft
/// <c>avoid</c> circles. Measured on Pilgrim's Traverse (n6c3): a 2.5 y soft circle in a corridor
/// changed nothing, because the corridor is one poly and the cost is paid per poly, while padding
/// bent the route round it. Padding already gives way where there is no room to pass, and the
/// service shrinks each circle off the start and the goal, so a circle can bend a route but never
/// seal it.</para>
/// </summary>
internal sealed class AvoidCircles(Action<string> log)
{
    /// <summary>Most circles one owner may hold; the nearest come first, so the rest are dropped.</summary>
    public const int MaxPerOwner = 64;

    private readonly object _lock = new();
    private readonly Dictionary<string, (Vector4[] Circles, DateTime Until)> _leases = [];

    /// <summary>Replace <paramref name="owner"/>'s circles (x, y, z, radius each) for
    /// <paramref name="seconds"/>; an empty set or 0 seconds releases them. Returns whether that
    /// owner's circles are now in force.</summary>
    public bool Hold(string owner, float[]? circles, int seconds)
    {
        if (string.IsNullOrEmpty(owner) || circles is { Length: > 0 } && circles.Length % 4 != 0)
            return false;
        var set = new List<Vector4>();
        for (var i = 0; circles != null && i + 3 < circles.Length && set.Count < MaxPerOwner; i += 4)
            if (circles[i + 3] > 0 && float.IsFinite(circles[i]) && float.IsFinite(circles[i + 1]) && float.IsFinite(circles[i + 2]))
                set.Add(new(circles[i], circles[i + 1], circles[i + 2], circles[i + 3]));

        lock (_lock)
        {
            var had = _leases.TryGetValue(owner, out var old) && old.Until > DateTime.UtcNow ? old.Circles.Length : 0;
            if (seconds <= 0 || set.Count == 0)
            {
                _leases.Remove(owner);
                if (had > 0)
                    log($"[Avoid] {owner} released its circles");
                return false;
            }
            _leases[owner] = ([.. set], DateTime.UtcNow.AddSeconds(seconds));
            if (had == 0)
                log($"[Avoid] routes keep off {set.Count} circle(s) for {owner}");
            return true;
        }
    }

    /// <summary>Every live circle, all owners together; read from path requests on any thread.</summary>
    public Vector4[] Current
    {
        get
        {
            lock (_lock)
            {
                var now = DateTime.UtcNow;
                foreach (var owner in _leases.Where(l => l.Value.Until <= now).Select(l => l.Key).ToList())
                {
                    _leases.Remove(owner);
                    log($"[Avoid] {owner}'s circles lapsed");
                }
                return _leases.Count == 0 ? [] : [.. _leases.Values.SelectMany(l => l.Circles)];
            }
        }
    }
}
