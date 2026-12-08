using System;
using System.Collections.Generic;
using System.Numerics;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace GrabbySlappy;

// A synced pair you lead by the hand who gets stuck (a wall, a ledge, lag) while you walk on: past a few metres from
// where they should be, your hand lets go on your screen too - the copy goes, you see where they really are. Walk back to
// them and the same hand takes the same hand again (for a couple of minutes, unless that hand takes something else).
public sealed partial class Plugin {
    private sealed class Retake {
        public nint Real;
        public string Ident = string.Empty;
        public readonly List<(int Side, int Zone)> Holds = new();
        public DateTime At;
    }
    private readonly List<Retake> retakes = new();
    private const float StuckFar = 5f, StuckFor = 2f, RetakeNear = 0.7f, RetakeFor = 120f, RetakeGrace = 3f;
    private DateTime retookAt;

    /// <summary>Every frame: a pair you lead too far from where they should be (for a moment) - let go of them.</summary>
    private unsafe void BreakIfStuck(float dt) {
        if(Objects.LocalPlayer is not { } self) return;
        List<nint>? broken = null;
        // (just taken their hand again: a moment for them to get going before it can count as stuck again)
        var grace = (DateTime.UtcNow - retookAt).TotalSeconds < RetakeGrace;
        foreach(var (who, l) in led) {
            if(l.Releasing || l.External) continue;
            if(grace) { l.StuckFor = 0; continue; }
            if(!IHoldHandOf(who)) { l.StuckFor = 0; continue; }   // (it's their hand holding yours: theirs to let go of)
            var copy = CloneOf(who);
            var real = copy is { Pair: true, Original: not 0 } c ? c.Original : who;
            if(!IsPair(real) || copy is { Pair: false }) continue;
            if(copy != null && !OriginalAlive(copy)) continue;
            // (a held real one: where the server has them - where they're drawn is ours)
            // (the game's own idea of a held one creeps along from where we put them - what they say is where they are)
            var realAt = held.TryGetValue(real, out var heldOne) ? HeldTrueSpot(real, heldOne) : (Vector3)((GameObjectStruct*)real)->Position;
            var off = l.At - realAt;
            off.Y = 0;
            if(off.Length() > StuckFar) l.StuckFor += dt; else l.StuckFor = 0;
            if(l.StuckFor > StuckFor) (broken ??= new()).Add(who);
        }
        if(broken == null) return;
        foreach(var who in broken) {
            var copy = CloneOf(who);
            var real = copy is { Pair: true, Original: not 0 } c ? c.Original : who;
            var retake = new Retake { Real = real, Ident = IdentOf(real), At = DateTime.UtcNow };
            foreach(var h in hands)
                if(h is { Releasing: false } && h.Actor == who && ZoneDef.All[h.Zone].Kind == ZoneKind.Hand) {
                    retake.Holds.Add((h.Side, h.Zone));
                    h.Releasing = true;
                }
            if(led.TryGetValue(who, out var l)) l.Releasing = true;
            // (just let go - not taken again by itself when you come back: the hold hands key does that, if you want;
            // and that key, if it's on toggle with them, goes off)
            retakes.RemoveAll(r => r.Real == real);
            if(holdHandsWith == real) { holdHandsMode.On = false; holdHandsWith = 0; }
            CloneSay($"the one you lead got stuck {StuckFar:0.#} m+ behind - let go");
        }
    }

    /// <summary>Every frame: back by one you let go of when they got stuck - the same hand takes the same hand again.</summary>
    private unsafe void RetakeHands() {
        if(retakes.Count == 0 || Objects.LocalPlayer is not { } self) return;
        for(var i = retakes.Count - 1; i >= 0; i--) {
            var r = retakes[i];
            if((DateTime.UtcNow - r.At).TotalSeconds > RetakeFor) { retakes.RemoveAt(i); continue; }
            // (still them: the same player, found again by who they are if they moved in memory)
            var real = r.Ident.Length > 0 && byIdent.TryGetValue(r.Ident, out var found) ? found : r.Real;
            var present = false;
            foreach(var o in Objects) if(o.Address == real) { present = true; break; }
            if(!present) continue;
            // (already holding hands again - taken by hand, the hold hands key, or their hand on yours: nothing to take back,
            // or it'd be both hands)
            if(IHoldHandOf(real) || (RemoteFor(real) is { } remote && HoldsMyHand(remote, self.Address))) { retakes.RemoveAt(i); continue; }
            // (one of those hands took something else meanwhile: no taking theirs back)
            var busy = false;
            foreach(var (side, _) in r.Holds) if(hands[side] is { Releasing: false } other && other.Actor != real) busy = true;
            if(busy) { retakes.RemoveAt(i); continue; }
            var theirAt = (Vector3)((GameObjectStruct*)real)->Position;
            var off = theirAt - self.Position;
            off.Y = 0;
            if(off.Length() > RetakeNear) continue;
            foreach(var (side, zone) in r.Holds) {
                if(hands[side] is { Releasing: false }) continue;
                var hold = new HandHold {
                    Side = side, Actor = real, Zone = zone, HasTarget = true, Size = 1,
                    SurfaceWorld = theirAt + Vector3.UnitY, OutwardWorld = Vector3.UnitZ, UpWorld = Vector3.UnitY,
                };
                hands[side] = hold;
                StartGrip(hold, hold.SurfaceWorld);
            }
            retakes.RemoveAt(i);
            retookAt = DateTime.UtcNow;
            CloneSay("back by the one who got stuck - holding their hand again");
        }
    }
}
