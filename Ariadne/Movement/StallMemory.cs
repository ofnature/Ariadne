using System;
using System.Numerics;

namespace Ariadne.Movement;

/// <summary>
/// What a move has learned from stalling, so the next recovery is not the one that just failed.
///
/// <para>A stall recovery used to re-plan from where the character stood with nothing new known,
/// so against something solid the mesh does not have, the plan came back identical and failed
/// identically. Calypso, 2026-11-28: an island gathering node (an event object, not in the
/// zone's geometry) sat on the first leg of a route; 45 identical re-paths in 75 seconds, no
/// movement. Two things change that:</para>
///
/// <para><b>What is ahead is remembered</b> as a circle a little ahead of the stall on the heading
/// that stalled, for the rest of the move. It goes to the planner as a padded obstacle, like a
/// revealed trap.</para>
///
/// <para><b>A stall where the last one happened backs off first.</b> The planner shrinks every
/// obstacle off the start, so a circle the character is pressed against does nothing. Measured
/// on the island mesh with that node: planned from the stall position, the route passed 0.2 to
/// 0.9 y from the node's centre whatever the circle; planned from <see cref="BackOff"/> behind it
/// with this circle, 2.3 y, for 3 y of extra route.</para>
///
/// Pure but for the clock-free state it keeps. <see cref="Circles"/> is read from path requests
/// on any thread; the rest is the framework thread's.
/// </summary>
internal sealed class StallMemory
{
    /// <summary>How far ahead of the stall the circle's centre sits: what stopped the character
    /// is touching its front, and its middle is further in.</summary>
    public const float Ahead = 1.0f;

    /// <summary>The circle's radius. With <see cref="Ahead"/> it covers from a yalm behind the
    /// stall to three ahead.</summary>
    public const float Radius = 2.0f;

    /// <summary>How far back to step before planning again. From here the circle clears the
    /// planner's start margin (1.25 y) with its whole radius.</summary>
    public const float BackOff = 2.5f;

    /// <summary>Two stalls this close together are the same stall: the recovery between them
    /// gained nothing.</summary>
    public const float SamePlace = 1.5f;

    public const int MaxCircles = 8;

    private static readonly Vector4[] None = [];
    private volatile Vector4[] _circles = None;
    private Vector3? _last;

    /// <summary>The circles to plan round, x, y, z, radius each.</summary>
    public Vector4[] Circles => _circles;

    public void Clear()
    {
        _circles = None;
        _last = null;
    }

    /// <summary>Where a character stalled at <paramref name="position"/> while heading for
    /// <paramref name="toward"/> should step back to, or null when the heading is unknown (it is
    /// standing on the point it was heading for).</summary>
    public static Vector3? BackOffPoint(Vector3 position, Vector3 toward)
        => Heading(position, toward) is { } h ? position - h * BackOff : null;

    /// <summary>Record a stall. Returns true when it is where the previous one was, so the
    /// recovery in between gained nothing and this one should back off before it plans.</summary>
    public bool Record(Vector3 position, Vector3 toward)
    {
        var repeat = _last is { } last && Horizontal(last, position) <= SamePlace;
        _last = position;
        if (Heading(position, toward) is not { } h)
            return repeat;

        var centre = position + h * Ahead;
        var circles = _circles;
        foreach (var c in circles)
        {
            if (Horizontal(new Vector3(c.X, c.Y, c.Z), centre) <= SamePlace)
                return repeat; // already known
        }
        if (circles.Length < MaxCircles)
            _circles = [.. circles, new Vector4(centre, Radius)];
        return repeat;
    }

    private static Vector3? Heading(Vector3 from, Vector3 to)
    {
        var d = new Vector3(to.X - from.X, 0, to.Z - from.Z);
        return d.LengthSquared() < 0.01f ? null : Vector3.Normalize(d);
    }

    private static float Horizontal(Vector3 a, Vector3 b)
        => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
}
