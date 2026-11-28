using Ariadne.Movement;
using System.Numerics;

namespace Ariadne.Tests;

/// <summary>
/// A Cosmoliner ride: carried is told from where the character goes, a line that does not carry
/// within the boarding budget is reported as such, and the landing ends it. Positions from Sinus
/// Ardorum's hub-to-east line (trigger (64, 4.5, 4.5), landing (377, 43, 5), 314 y).
/// </summary>
public class RideAttemptTests
{
    private static readonly DateTime T0 = new(2026, 11, 14, 20, 0, 0, DateTimeKind.Utc);
    private static readonly Vector3 Entry = new(64.1f, 4.5f, 4.5f);
    private static readonly Vector3 Landing = new(377f, 43f, 5f);

    private static DateTime At(double s) => T0.AddSeconds(s);

    [Fact]
    public void ALineThatCarries_IsRiddenToTheLanding()
    {
        var ride = new RideAttempt(Entry, Landing, 314f, At(0));
        Assert.Equal(RideState.Boarding, ride.Update(Entry, At(0.5)));
        Assert.Equal(RideState.Carried, ride.Update(new Vector3(90f, 8f, 4.6f), At(2)));
        Assert.Equal(RideState.Carried, ride.Update(new Vector3(250f, 28f, 4.8f), At(9)));
        Assert.Equal(RideState.Landed, ride.Update(new Vector3(373f, 43f, 5f), At(14.5)));
        Assert.Equal(12.5, ride.Duration.TotalSeconds, 1);
    }

    [Fact]
    public void ALineThatDoesNotCarry_IsReportedAfterTheBudget()
    {
        var ride = new RideAttempt(Entry, Landing, 314f, At(0));
        // standing in the box, shuffling about: nothing takes the character anywhere
        Assert.Equal(RideState.Boarding, ride.Update(Entry + new Vector3(1, 0, 0), At(3)));
        Assert.Equal(RideState.Boarding, ride.Update(Entry, At(5.9)));
        Assert.Equal(RideState.NotCarried, ride.Update(Entry, At(6)));
    }

    [Fact]
    public void WalkingAwayFromTheLanding_IsNotRiding()
    {
        var ride = new RideAttempt(Entry, Landing, 314f, At(0));
        // ten yalms from the box, but the wrong way: still boarding, then not carried
        Assert.Equal(RideState.Boarding, ride.Update(Entry - new Vector3(10, 0, 0), At(3)));
        Assert.Equal(RideState.NotCarried, ride.Update(Entry - new Vector3(10, 0, 0), At(6)));
    }

    [Fact]
    public void ARideThatNeverArrives_EndsAtItsDeadline()
    {
        var ride = new RideAttempt(Entry, Landing, 314f, At(0));
        ride.Update(new Vector3(90f, 8f, 4.6f), At(2)); // carried
        // stopped short of the landing for good: 6 + 314/5 + 15 s after starting, let the route go on
        Assert.Equal(RideState.Carried, ride.Update(new Vector3(300f, 30f, 5f), At(80)));
        Assert.Equal(RideState.Landed, ride.Update(new Vector3(300f, 30f, 5f), At(84)));
    }
}
