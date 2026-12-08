using System;
using System.Collections.Generic;
using System.Numerics;

namespace GrabbySlappy;

// "Delayed random following" (settings, Walking - off unless turned on): following a pair by the hand, everything they
// send - where they want you, where they are against you, how they face, a jump - reaches you a moment late (as long
// as set, a little more or less from one stretch to the next). So you do what they did, where and how they did it,
// that much later: the same path, the same turns - and a hand swap of theirs waits as long too. Yours alone: nothing
// a pair has to have.
public sealed partial class Plugin {
    private readonly List<(double Due, LeadInfo Lead)> followLate = new();
    private readonly Random followRandom = new();
    private float followLag = 0.2f, followLagTo = 0.2f;
    private double followLagUntil, followLateDue, followLateAt;
    private LeadInfo? followLateLead;
    private DateTime followLateSeen;
    private nint followLateOwner;

    /// <summary>(Following, every frame.) What they sent a moment ago, in place of what they send now.</summary>
    private LeadInfo LateLead(nint owner, LeadInfo lead) {
        var now = Environment.TickCount64 / 1000.0;
        // (another one to follow, somewhere else altogether, or not followed just now - hands let go of and taken again:
        // from scratch - from what they send now, nothing left over from last time)
        var again = now - followLateAt > 0.3;
        followLateAt = now;
        if(again || owner != followLateOwner || followLateLead == null || Vector3.Distance(followLateLead.Spot, lead.Spot) > 15f) {
            followLate.Clear();
            followLateOwner = owner;
            followLateLead = lead;
            followLateSeen = lead.At;
            followLateDue = 0;
        }
        if(lead.At != followLateSeen) {
            followLateSeen = lead.At;
            // how late: about what's set (from three quarters of it to one and a half times), another amount every few seconds
            // (carried: about half a second, whatever's set - each place round the carrier a little later than the last)
            var set = carriedByOwner != 0 ? 0.5f + 0.15f * Math.Clamp(carriedSlot, 0, 3) : Math.Clamp(config.DelayedFollowSeconds, 0.05f, 1f);
            if(now > followLagUntil) {
                followLagTo = set * (0.75f + (float)followRandom.NextDouble() * 0.75f);
                followLagUntil = now + 2 + followRandom.NextDouble() * 3;
            }
            followLagTo = Math.Clamp(followLagTo, set * 0.75f, set * 1.5f);   // (the slider moved: at once)
            followLag += (followLagTo - followLag) * 0.2f;
            // (in the order they came, whatever the lateness does)
            followLateDue = Math.Max(followLateDue, now + followLag);
            followLate.Add((followLateDue, lead));
        }
        while(followLate.Count > 0 && followLate[0].Due <= now) {
            followLateLead = followLate[0].Lead;
            followLate.RemoveAt(0);
        }
        return followLateLead;
    }

    /// <summary>A pair's hands as just sent: how long they wait before they're shown, if it's the hand holding yours
    /// changing over (they turned round) while you follow late - you get there first, as they did. 0: at once.</summary>
    private float HandSwapLate(RemotePlayer remote, WantedHold?[] now) {
        if(!FollowLateOn || !followingPair || remote.Owner == 0 || remote.Owner != followedOwner) return 0;
        var mine = MyIdent();
        if(mine.Length == 0) return 0;
        static (int Count, int Side, int Zone) Mine(WantedHold?[] set, string mine) {
            (int Count, int Side, int Zone) found = (0, -1, -1);
            foreach(var w in set) if(w != null && w.To == mine && ZoneDef.All[w.Zone].Kind == ZoneKind.Hand) found = (found.Count + 1, w.Side, w.Zone);
            return found;
        }
        var (hadCount, hadSide, hadZone) = Mine(remote.Wanted, mine);
        var (count, side, zone) = Mine(now, mine);
        return hadCount == 1 && count == 1 && (hadSide != side || hadZone != zone) ? followLag : 0;
    }

    /// <summary>(Every frame.) Hands kept back whose moment has come: shown.</summary>
    private void LateHandsTick() {
        var now = Environment.TickCount64 / 1000.0;
        foreach(var remote in remotes.Values)
            if(remote.WantedLate != null && now >= remote.WantedLateDue) { remote.Wanted = remote.WantedLate; remote.WantedLate = null; }
    }

    // ---- let go of: you don't stop dead wherever you'd got to (a step behind, with the delay) - you finish the walk to
    // your place at their side, where they come to a stop, and turn to face as they do. Any key of yours: yours again.
    private nint settleOwner;
    private Vector3 settleBeside, settleSpot;
    private float settleTurn = float.NaN, settleFacing = float.NaN;
    private bool settleWalk, settling;
    private double settleSeenAt, settleFrom, settleLastAt;

    /// <summary>(Following, every frame.) Where you'd be beside them and how you'd face - kept for when they let go.</summary>
    private void SettleRemember(nint owner, LeadInfo lead, float facing, bool walk) {
        settleOwner = owner;
        settleSpot = lead.Spot;
        settleBeside = float.IsNaN(lead.Leader.X) ? new Vector3(float.NaN) : lead.Spot - lead.Leader;
        settleFacing = !float.IsNaN(facing) ? facing : float.IsNaN(lead.Facing) ? float.NaN : WrapPi(lead.Facing + (lead.FaceToFace ? MathF.PI : 0));
        settleTurn = float.IsNaN(lead.Facing) || float.IsNaN(settleFacing) ? float.NaN : WrapPi(settleFacing - lead.Facing);
        settleWalk = walk;
        settleSeenAt = Environment.TickCount64 / 1000.0;
    }

    /// <summary>(Not following, every frame.) Just let go of: true while you're still stepping to your place beside them
    /// (the spot to walk to and the way to face are set).</summary>
    private unsafe bool SettleStep(Vector3 me, float myFacing, bool wasFollowing) {
        var now = Environment.TickCount64 / 1000.0;
        if(wasFollowing && now - settleSeenAt < 0.5) { settling = true; settleFrom = now; walkArrived = false; }
        else if(settling && now - settleLastAt > 0.2) settling = false;   // (something else walked you in between: over)
        if(!settling) return false;
        settleLastAt = now;
        // (you moved yourself, or it's taking too long: yours)
        if(userInputWas || additiveWas || (DateTime.UtcNow - userMovedAt).TotalSeconds < 0.5 || now - settleFrom > 2.5) { settling = false; return false; }
        // the first moment: still by where they are - they take a step or two more before they stand, and what the game
        // shows of them is a little behind
        if(now - settleFrom < 0.8 && !float.IsNaN(settleBeside.X) && LeaderReallyAt(settleOwner) is { } at) {
            settleSpot = at + settleBeside;
            var real = PairOfCopy(settleOwner) is var r and not 0 ? r : settleOwner;
            if(!float.IsNaN(settleTurn) && ObjectAlive(real))
                settleFacing = WrapPi(((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)real)->Rotation + settleTurn);
        }
        var away = FlatDistance(me, settleSpot);
        if(away > 4f) { settling = false; return false; }   // (they're off: not run after)
        var faced = float.IsNaN(settleFacing) || MathF.Abs(WrapPi(settleFacing - myFacing)) < 0.08f;
        if(now - settleFrom >= 0.8 && away < 0.15f && faced) { settling = false; return false; }
        walkTarget = settleSpot;
        walkFacing = settleFacing;
        return true;
    }
}
