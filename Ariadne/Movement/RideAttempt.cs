using System;
using System.Numerics;

namespace Ariadne.Movement;

internal enum RideState { Boarding, Carried, Landed, NotCarried }

/// <summary>
/// One Cosmoliner ride (a `ride` leg with `enter: zipline`, docs/mnemosyne-protocol.md): walk into
/// the trigger, be carried along the line, be set down at the landing. Which lines run on a world
/// is community progress the planner cannot see, so the follower has to tell a line that carried
/// it from one that did not, and say so (MoveRequest reports it; Mnemosyne then routes without it).
///
/// <para>Carried is read from where the character goes, not from a game flag: well clear of the
/// trigger and closing on the landing faster than walking explains. Not carried is nothing of the
/// kind within <see cref="BoardBudget"/>. Pure and clock-free, like LandingAttempt.</para>
/// </summary>
internal sealed class RideAttempt
{
    public static readonly TimeSpan BoardBudget = TimeSpan.FromSeconds(6);

    /// <summary>Clear of the trigger by this much, and this much nearer the landing than it is: on the line.</summary>
    public const float LeftTrigger = 6f;
    public const float Closed = 4f;

    /// <summary>Within this of the landing: set down.</summary>
    public const float LandReach = 6f;

    public Vector3 Entry { get; }
    public Vector3 Landing { get; }
    public RideState State { get; private set; } = RideState.Boarding;

    private readonly DateTime _started;
    private readonly DateTime _deadline;
    private DateTime _carriedAt;

    /// <summary>How long the line carried the character, once landed.</summary>
    public TimeSpan Duration { get; private set; }

    public RideAttempt(Vector3 entry, Vector3 landing, float lineLength, DateTime now)
    {
        Entry = entry;
        Landing = landing;
        _started = now;
        // a line that carries for far longer than it is long has gone wrong; let the route go on
        _deadline = now + BoardBudget + TimeSpan.FromSeconds(lineLength / 5f + 15f);
    }

    public RideState Update(Vector3 player, DateTime now)
    {
        switch (State)
        {
            case RideState.Boarding:
                var away = Vector3.Distance(player, Entry);
                var toLanding = Vector3.Distance(player, Landing);
                if (away >= LeftTrigger && toLanding <= Vector3.Distance(Entry, Landing) - Closed)
                {
                    State = RideState.Carried;
                    _carriedAt = now;
                }
                else if (now - _started >= BoardBudget)
                {
                    State = RideState.NotCarried;
                }
                break;
            case RideState.Carried:
                if (Vector3.Distance(player, Landing) <= LandReach || now >= _deadline)
                {
                    State = RideState.Landed;
                    Duration = now - _carriedAt;
                }
                break;
        }
        return State;
    }
}
