using Ariadne.Movement;
using System.Numerics;

namespace Ariadne.Tests;

public class PathProgressTests
{
    private static List<Vector3> Path(params (float x, float y, float z)[] pts)
        => [.. pts.Select(p => new Vector3(p.x, p.y, p.z))];

    [Fact]
    public void FarFromFirstWaypoint_NothingPopped()
    {
        var path = Path((10, 0, 0), (20, 0, 0));
        var done = PathProgress.Advance(path, new Vector3(0, 0, 0), null, 0.25f, 0, false);
        Assert.False(done);
        Assert.Equal(2, path.Count);
    }

    [Fact]
    public void PassingThroughWaypoint_PopsIt()
    {
        var path = Path((10, 0, 0), (20, 0, 0));
        // player moved from x=9 to x=11 this frame — the waypoint at x=10 lies on that segment
        var done = PathProgress.Advance(path, new Vector3(11, 0, 0), new Vector3(9, 0, 0), 0.25f, 0, false);
        Assert.False(done);
        Assert.Single(path);
        Assert.Equal(new Vector3(20, 0, 0), path[0]);
    }

    [Fact]
    public void ReachingLastWaypoint_Finishes()
    {
        var path = Path((10, 0, 0));
        var done = PathProgress.Advance(path, new Vector3(10.1f, 0, 0), new Vector3(9.9f, 0, 0), 0.25f, 0, false);
        Assert.True(done);
        Assert.Empty(path);
    }

    [Fact]
    public void WithinDestinationTolerance_FinishesEarly()
    {
        var path = Path((10, 0, 0), (12, 0, 0), (14, 0, 0));
        // 1.5 from the final waypoint with tolerance 2 → done regardless of intermediate points
        var done = PathProgress.Advance(path, new Vector3(12.5f, 0, 0), null, 0.25f, 2f, false);
        Assert.True(done);
        Assert.Empty(path);
    }

    [Fact]
    public void IgnoreDeltaY_TreatsHeightAsIrrelevant()
    {
        var path = Path((10, 5, 0), (20, 5, 0));
        // walking underneath the waypoint at a different Y still counts when ignoring Y
        var doneIgnoring = PathProgress.Advance(path, new Vector3(11, 0, 0), new Vector3(9, 0, 0), 0.25f, 0, true);
        Assert.False(doneIgnoring);
        Assert.Single(path);

        var path2 = Path((10, 5, 0), (20, 5, 0));
        var doneStrict = PathProgress.Advance(path2, new Vector3(11, 0, 0), new Vector3(9, 0, 0), 0.25f, 0, false);
        Assert.False(doneStrict);
        Assert.Equal(2, path2.Count); // 5 yalms below → not passed
    }

    [Fact]
    public void FinalTolerance_AppliesToTheLastWaypointOnly()
    {
        // a corner 2 y off the player's track passes on the generous tolerance...
        var path = Path((10, 0, 2), (20, 0, 0));
        var done = PathProgress.Advance(path, new Vector3(11, 0, 0), new Vector3(9, 0, 0), 3f, 0, false, finalTolerance: 0.25f);
        Assert.False(done);
        Assert.Single(path);

        // ...but the end of the route, 2 y away, does not: it is only passed when we are on it
        done = PathProgress.Advance(path, new Vector3(18, 0, 0), new Vector3(17, 0, 0), 3f, 0, false, finalTolerance: 0.25f);
        Assert.False(done);
        Assert.Single(path);

        done = PathProgress.Advance(path, new Vector3(20.1f, 0, 0), new Vector3(19.9f, 0, 0), 3f, 0, false, finalTolerance: 0.25f);
        Assert.True(done);
    }

    [Fact]
    public void AClimbStraightAboveTheWalksEnd_IsNotPassedWithIt()
    {
        // Coerthas Western Highlands, 2026-12-31: walk out, climb 32, cross over the rock
        List<Vector3> Route() => Path((-226.8f, 80.8f, -247.7f), (-233.5f, 79.8f, -256f), (-233.5f, 111.8f, -255.9f), (-161.3f, 123.5f, -352.1f), (-161.3f, 91.5f, -352.1f));
        PathLeg[] legs = [new(LegMode.Walk, null, 0, 0, 2), new(LegMode.Fly, LegTransition.Mount, 0, 2, 3)];
        Vector3 now = new(-233.4f, 80f, -255.9f), before = new(-232.8f, 80f, -255.2f);

        // the walk's rule, heights ignored, on the frame its last waypoint is reached
        var route = Route();
        route.RemoveAt(0);
        PathProgress.Advance(route, now, before, 0.25f, 0, true, null, PathLegs.LeftInLeg(legs, 1));
        Assert.Equal(new Vector3(-233.5f, 111.8f, -255.9f), route[0]);

        // the flight's own rule: not passed from the ground, passed once up there
        PathProgress.Advance(route, now, before, 0.25f, 0, false, null, PathLegs.LeftInLeg(legs, 2));
        Assert.Equal(3, route.Count);
        PathProgress.Advance(route, new(-233.5f, 112f, -255.9f), new(-233.5f, 111f, -255.9f), 0.25f, 0, false, null, PathLegs.LeftInLeg(legs, 2));
        Assert.Equal(2, route.Count);
    }

    [Fact]
    public void WaypointsNoLegCovers_ArePassedWithoutLimit()
    {
        Assert.Equal(int.MaxValue, PathLegs.LeftInLeg([], 0));
        Assert.Equal(int.MaxValue, PathLegs.LeftInLeg([new(LegMode.Walk, null, 0, 0, 2)], 5));
    }

    [Fact]
    public void NoFinalTolerance_KeepsTheOldRule()
    {
        // externally supplied paths: the last waypoint passes on the same tolerance as any other
        var path = Path((20, 0, 0));
        Assert.True(PathProgress.Advance(path, new Vector3(18, 0, 0), new Vector3(17, 0, 0), 3f, 0, false));
    }

    [Theory]
    [InlineData(0, 0, 0, 0, 0, 0, 10, 0, 0, 0)]      // v == a
    [InlineData(5, 0, 0, 0, 0, 0, 10, 0, 0, 0)]      // on the segment
    [InlineData(5, 3, 0, 0, 0, 0, 10, 0, 0, 3)]      // perpendicular offset
    [InlineData(-4, 0, 0, 0, 0, 0, 10, 0, 0, 4)]     // before a → distance to a
    [InlineData(13, 0, 0, 0, 0, 0, 10, 0, 0, 3)]     // beyond b → distance to b
    [InlineData(3, 4, 0, 0, 0, 0, 0, 0, 0, 5)]       // degenerate segment (a == b)
    public void DistanceToLineSegment(float vx, float vy, float vz, float ax, float ay, float az, float bx, float by, float bz, float expected)
    {
        var d = PathProgress.DistanceToLineSegment(new(vx, vy, vz), new(ax, ay, az), new(bx, by, bz));
        Assert.Equal(expected, d, precision: 4);
    }
}
