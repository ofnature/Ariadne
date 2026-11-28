using Ariadne.Movement;
using System.Numerics;

namespace Ariadne.Tests;

/// <summary>
/// What a move remembers from stalling. The positions are Calypso's from 2026-11-28: wedged
/// against an island gathering node the mesh does not have, with the route's first leg through it.
/// </summary>
public class StallMemoryTests
{
    private static readonly Vector3 Wedge = new(560.3f, 20.6f, 172.4f);
    private static readonly Vector3 NextWaypoint = new(561.0f, 20.9f, 173.7f);
    private static readonly Vector3 Rock = new(560.9f, 20.8f, 173.1f);

    private static float Horizontal(Vector3 a, Vector3 b) => new Vector2(a.X - b.X, a.Z - b.Z).Length();

    [Fact]
    public void TheFirstStall_IsRemembered_ButDoesNotBackOff()
    {
        var memory = new StallMemory();

        Assert.False(memory.Record(Wedge, NextWaypoint));

        var circle = Assert.Single(memory.Circles);
        Assert.Equal(StallMemory.Radius, circle.W);
        // a yalm ahead of the stall on the heading that stalled: on the rock, as it turns out
        Assert.Equal(StallMemory.Ahead, Horizontal(Wedge, new Vector3(circle.X, circle.Y, circle.Z)), 3);
        Assert.True(Horizontal(Rock, new Vector3(circle.X, circle.Y, circle.Z)) < 0.3f);
        Assert.Equal(Wedge.Y, circle.Y);
    }

    [Fact]
    public void AStallWhereTheLastOneWas_BacksOff()
    {
        var memory = new StallMemory();
        memory.Record(Wedge, NextWaypoint);

        // the re-path was identical and she has not moved
        Assert.True(memory.Record(Wedge + new Vector3(0.1f, 0, 0.1f), NextWaypoint));
        Assert.Single(memory.Circles); // the same obstacle, not a second circle
    }

    [Fact]
    public void AStallSomewhereElse_IsANewObstacle_NotARepeat()
    {
        var memory = new StallMemory();
        memory.Record(Wedge, NextWaypoint);
        var elsewhere = Wedge + new Vector3(12, 0, 5);

        Assert.False(memory.Record(elsewhere, elsewhere + new Vector3(3, 0, 0)));
        Assert.Equal(2, memory.Circles.Length);

        // and stalling there again is a repeat of THAT one
        Assert.True(memory.Record(elsewhere, elsewhere + new Vector3(3, 0, 0)));
    }

    [Fact]
    public void TheBackOffPoint_IsStraightBehindTheStalledHeading_AtTheSameHeight()
    {
        var back = StallMemory.BackOffPoint(Wedge, NextWaypoint)!.Value;

        Assert.Equal(StallMemory.BackOff, Horizontal(Wedge, back), 3);
        Assert.Equal(Wedge.Y, back.Y);
        // behind: further from the waypoint than the stall was, on the same line
        Assert.Equal(Horizontal(Wedge, NextWaypoint) + StallMemory.BackOff, Horizontal(back, NextWaypoint), 3);
    }

    [Fact]
    public void FromTheBackOffPoint_TheCircleKeepsItsWholeRadius()
    {
        // the planner shrinks an obstacle to (distance from the start - 1.25): pad 1.0 + 0.25
        const float plannerStartMargin = 1.25f;
        Assert.True(StallMemory.BackOff + StallMemory.Ahead - plannerStartMargin >= StallMemory.Radius);
    }

    [Fact]
    public void StandingOnTheWaypoint_ThereIsNoHeading()
    {
        var memory = new StallMemory();

        Assert.Null(StallMemory.BackOffPoint(Wedge, Wedge with { Y = Wedge.Y + 0.3f }));
        Assert.False(memory.Record(Wedge, Wedge));
        Assert.Empty(memory.Circles);
        Assert.True(memory.Record(Wedge, Wedge)); // still the same place: a repeat, with nowhere to back off to
    }

    [Fact]
    public void ANewMove_StartsWithNothingRemembered()
    {
        var memory = new StallMemory();
        memory.Record(Wedge, NextWaypoint);

        memory.Clear();

        Assert.Empty(memory.Circles);
        Assert.False(memory.Record(Wedge, NextWaypoint));
    }

    [Fact]
    public void TheCirclesAreCapped()
    {
        var memory = new StallMemory();
        for (var i = 0; i < 20; i++)
        {
            var at = new Vector3(i * 10, 0, 0);
            memory.Record(at, at + new Vector3(0, 0, 3));
        }
        Assert.Equal(StallMemory.MaxCircles, memory.Circles.Length);
    }
}
