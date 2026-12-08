using System;
using System.Linq;

namespace GrabbySlappy;

// Who leads, hand in hand with a synced pair: whoever pressed a movement key last. You set off - you lead; they start
// moving - they lead, and the keys you were already holding are let go of (you follow); press again - you lead again.
// Nobody pressed yet: the one holding the other's hand. (Hands stay as they are - only who walks and who follows swaps.)
public sealed partial class Plugin {
    private int claimCount;               // your presses (sent with your hands: "lc")
    private DateTime claimAt;             // your last press
    private DateTime followingSince;      // when the pair you follow last took the lead (your keys held from before: let go of)
    private bool followingPair;           // (last frame: walking after a pair)
    private nint followedOwner;           // (...that pair)

    /// <summary>Added to your state: whom you walk after now - a chain's next one along follows you, not the other way.</summary>
    private string FollowState() {
        if(!followingPair || followedOwner == 0) return string.Empty;
        var to = IdentOf(followedOwner);
        return to.Length == 0 ? string.Empty : $",\"fwt\":\"{to}\"";
    }

    /// <summary>A movement key pressed (not held from before): you take the lead.</summary>
    private void ClaimLead() {
        claimCount++;
        claimAt = DateTime.UtcNow;
    }

    private RemotePlayer? RemoteFor(nint actor) {
        if(actor == 0) return null;
        var real = PairOfCopy(actor) is var r and not 0 ? r : actor;
        foreach(var remote in remotes.Values)
            if(remote.Owner != 0 && (remote.Owner == actor || remote.Owner == real || PairOfCopy(remote.Owner) == real)) return remote;
        return null;
    }

    /// <summary>Your hand holds this one's hand (or their copy's).</summary>
    private bool IHoldHandOf(nint actor) {
        var real = PairOfCopy(actor) is var r and not 0 ? r : actor;
        var copy = PairCopyOf(real);
        foreach(var h in hands)
            if(h is { Releasing: false } && ZoneDef.All[h.Zone].Kind == ZoneKind.Hand && (h.Actor == real || (copy != 0 && h.Actor == copy))) return true;
        return false;
    }

    /// <summary>This pair's hand holds yours - or you're on one of their leashes.</summary>
    private static bool HoldsMyHand(RemotePlayer remote, nint self) {
        if(HoldsMyHandOnly(remote, self)) return true;
        foreach(var line in remote.LeashLines) if(line.Actor == self) return true;
        return false;
    }

    /// <summary>This pair's hand holds yours (a hand - not a leash).</summary>
    private static bool HoldsMyHandOnly(RemotePlayer remote, nint self) {
        foreach(var h in remote.Hands)
            if(h is { Releasing: false } && ZoneDef.All[h.Zone].Kind == ZoneKind.Hand && h.Actor == self) return true;
        return false;
    }

    /// <summary>You lead this pair (you pressed last - or nobody has and you're the one holding their hand).</summary>
    private bool ILead(RemotePlayer remote) {
        // (carrying: the one who carries leads - Carry.cs)
        if(ICarry(remote)) return true;
        if(CarriesMe(remote)) return false;
        // (a leash: the one holding it leads)
        if(remote.Owner != 0 && MyLeashOn(remote.Owner)) return true;
        if(remote.Owner != 0 && LeashedBy(remote.Owner)) return false;
        // a chain (three or more hand in hand): one walking after someone else leads the rest of the line - whoever
        // pressed last among those two doesn't matter (else the middle one was "led" both ways, and the end of the
        // line stood still)
        var me = MyIdent();
        var theyFollowOther = remote.Follows.Length > 0 && remote.Follows != me;
        var iFollowOther = followingPair && followedOwner != 0 && RemoteFor(followedOwner) != remote;
        if(iFollowOther && !theyFollowOther) return true;
        if(theyFollowOther && !iFollowOther) return false;
        var theirs = remote.ClaimAt;
        if(claimAt == default && theirs == default) return remote.Owner != 0 && IHoldHandOf(remote.Owner);
        return claimAt >= theirs;
    }

    private bool ILeadActor(nint actor) => RemoteFor(actor) is not { } remote || ILead(remote);
}
