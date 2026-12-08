using System;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace GrabbySlappy;

// The hold hands key: held, you hold hands with your target (a pair, or an NPC) or else the nearest pair whitelisted
// for hand holding, within 5 m. You slow-walk at once; a pair comes over to your side by themselves (their plugin walks
// them - told where, like being led), and the hands join as soon as they're there. Let go of the key: the hands part.
public sealed partial class Plugin {
    private const float HoldHandsRange = 5f, HoldHandsGrab = 1.0f, HoldHandsBeside = 0.7f;
    private bool holdHandsDown;          // the key held now
    private nint holdHandsWith;          // who (the real one)
    private bool holdHandsSaid;
    private bool holdHandsCommand;   // (/slappy hold: like the key on toggle - on till /slappy hold again, or let go of all)

    /// <summary>/slappy hold: hold hands with your target (or the nearest pair who allows it) - again: let go.</summary>
    private void HoldCommand() {
        if(SelfLalafell) return;
        holdHandsCommand = !holdHandsCommand;
        if(!holdHandsCommand) Chat.Print("[Slappy & Grabby] hands let go.");
    }

    /// <summary>/slappy yank: a yank on your target's leash - or, no target on one, the first one on your leash.</summary>
    private void YankCommand() {
        if(Objects.LocalPlayer is not { } self) return;
        if(leashLines.Count == 0) { Chat.Print("[Slappy & Grabby] nobody's on your leash."); return; }
        var who = leashLines[0].Actor;
        if(Targets.Target is { } target) {
            var real = PairOfCopy(target.Address) is var r and not 0 ? r : target.Address;
            if(LeashLineOf(real) != null) who = real;
        }
        TriggerYank(self.Address, who);
    }
    private float holdHandsLostFor;   // (on toggle: how long there's been nobody to hold hands with)

    private unsafe void UpdateHoldHandsKey() {
        var on = KeyOn(holdHandsMode, config.HoldHandsKey, config.HoldHandsToggle) || holdHandsCommand;
        var down = config.Enabled && !Client.IsGPosing && on && !SelfLalafell;
        if(!down) {
            if(holdHandsDown && holdHandsWith != 0) {
                if(leashReachTo == holdHandsWith && !leashReachClipped) leashReachTo = 0;   // (let go mid-reach: not clipped on)
                // (clipped on: they stay on the leash - let go of everything unclips)
                if(!MyLeashOn(holdHandsWith)) ReleaseHandsOn(holdHandsWith);
                Log.Warning("[hold hands] key let go - hands part");
            }
            holdHandsDown = false;
            holdHandsWith = 0;
            holdHandsSaid = false;
            return;
        }
        if(Objects.LocalPlayer is not { } self) return;
        if(!holdHandsDown) {
            var pick = PickHoldHands(self);
            // (on toggle, with nobody in range: it doesn't go on at all)
            if(pick == 0 && (config.HoldHandsToggle || holdHandsCommand)) {
                if(holdHandsCommand) Chat.Print("[Slappy & Grabby] nobody to hold hands with in 5 m (your target, or a pair who allows it).");
                holdHandsCommand = false;
                holdHandsMode.On = false;
                Log.Warning("[hold hands] toggle: nobody to hold hands with in 5 m - stays off");
                return;
            }
            holdHandsDown = true;
            holdHandsWith = pick;
            holdHandsLostFor = 0;
            // (the leash carried: the key clips it on them instead - let go of the key, it's unclipped, back in your hands)
            if(leashCarry && pick != 0 && !MyLeashOn(pick)) { StartLeashReach(pick); return; }
            if(pick != 0 && RemoteFor(pick) is { } askedPair && !HandsAgreed(askedPair))
                Chat.Print($"[Slappy & Grabby] asked {NameOf(pick)} to hold hands - waiting for them to accept.");
            Log.Warning(holdHandsWith == 0 ? "[hold hands] key held - nobody to hold hands with in 5 m"
                : $"[hold hands] key held - holding hands with {NameOf(holdHandsWith)}");
        }
        // (on toggle: nobody to hold hands with - gone, out of range - for 5 s: it goes off)
        var lost = holdHandsWith == 0 || !ObjectAlive(holdHandsWith) ||
            (!IHoldHandOf(holdHandsWith) && Horizontal((Vector3)((GameObjectStruct*)holdHandsWith)->Position - self.Position).Length() > HoldHandsRange + 1);
        holdHandsLostFor = lost ? holdHandsLostFor + Math.Clamp(Dalamud.Bindings.ImGui.ImGui.GetIO().DeltaTime, 0, 0.1f) : 0;
        if((config.HoldHandsToggle || holdHandsCommand) && holdHandsLostFor > 5) {
            holdHandsCommand = false;
            holdHandsMode.On = false;
            Log.Warning("[hold hands] toggle: nobody to hold hands with for 5 s - off");
            return;
        }
        if(holdHandsWith == 0 || !ObjectAlive(holdHandsWith)) { holdHandsWith = 0; return; }
        if(leashReachTo == holdHandsWith) return;   // (the leash going on them - not their hand)
        if(IHoldHandOf(holdHandsWith) || LeashedBy(holdHandsWith) || MyLeashOn(holdHandsWith)) return;
        var theirAt = (Vector3)((GameObjectStruct*)holdHandsWith)->Position;
        var off = Horizontal(theirAt - self.Position);
        if(off.Length() > HoldHandsRange + 1) return;
        if(off.Length() > HoldHandsGrab) {
            if(!holdHandsSaid) { holdHandsSaid = true; Log.Warning($"[hold hands] waiting for them to come over ({off.Length():0.0} m)"); }
            return;
        }
        // here: the hand toward them takes theirs (their hand toward you - side by side, facing the same way)
        var mySide = SideToward(self.Position, self.Rotation, theirAt);
        if(hands[mySide] is { Releasing: false } busy && busy.Actor != holdHandsWith) return;
        var hold = new HandHold {
            Side = mySide, Actor = holdHandsWith, Zone = ZoneDef.HandZone(1 - mySide), HasTarget = true, Size = 1,
            SurfaceWorld = theirAt + Vector3.UnitY, OutwardWorld = Vector3.UnitZ, UpWorld = Vector3.UnitY,
        };
        hands[mySide] = hold;
        StartGrip(hold, hold.SurfaceWorld);
        Log.Warning("[hold hands] holding hands");
    }

    /// <summary>0: they're on your left (your left hand toward them), 1: your right.</summary>
    private static int SideToward(Vector3 me, float myYaw, Vector3 them) {
        var myLeft = Vector3.Transform(Vector3.UnitX, Quaternion.CreateFromAxisAngle(Vector3.UnitY, myYaw));
        return Vector3.Dot(Horizontal(them - me), myLeft) >= 0 ? 0 : 1;
    }

    /// <summary>Your target (a pair, or an NPC) in 5 m - else the nearest pair whitelisted for hand holding in 5 m.</summary>
    private nint PickHoldHands(IPlayerCharacter self) {
        if(Targets.Target is ICharacter target && target.Address != self.Address) {
            var real = PairOfCopy(target.Address) is var r and not 0 ? r : target.Address;
            if(leashCarry && MyLeashOn(real)) goto others;   // (on a leash already: the next one nearest gets the spare)
            var near = Vector3.Distance(target.Position, self.Position) <= HoldHandsRange;
            if(near && (target is not IPlayerCharacter || IsPair(real)) && !DrawnLalafell(real)) return real;
        }
        others:
        nint best = 0;
        var bestDistance = HoldHandsRange;
        foreach(var remote in remotes.Values) {
            if(remote.Owner == 0 || !HandsAgreed(remote)) continue;
            var real = PairOfCopy(remote.Owner) is var r and not 0 ? r : remote.Owner;
            if(DrawnLalafell(real)) continue;
            if(leashCarry && MyLeashOn(real)) continue;
            foreach(var obj in Objects) {
                if(obj.Address != real) continue;
                var distance = Vector3.Distance(obj.Position, self.Position);
                if(distance <= bestDistance) { bestDistance = distance; best = real; }
                break;
            }
        }
        return best;
    }

    /// <summary>(Your hands' state:) the pair you're calling over with the key - where to come to, beside you.</summary>
    private Vector3? HoldHandsCallSpot(nint who) {
        if(!holdHandsDown || holdHandsWith == 0 || Objects.LocalPlayer is not { } self) return null;
        var real = PairOfCopy(who) is var r and not 0 ? r : who;
        if(real != holdHandsWith || IHoldHandOf(holdHandsWith) || !IsPair(real)) return null;
        unsafe {
            var theirAt = (Vector3)((GameObjectStruct*)real)->Position;
            var side = SideToward(self.Position, self.Rotation, theirAt);
            var myLeft = Vector3.Transform(Vector3.UnitX, Quaternion.CreateFromAxisAngle(Vector3.UnitY, self.Rotation));
            return self.Position + myLeft * (side == 0 ? HoldHandsBeside : -HoldHandsBeside);
        }
    }
}
