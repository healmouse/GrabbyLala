using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using CharacterStruct = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using CharacterModes = FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterModes;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using FFXIVClientStructs.Havok.Animation.Rig;

namespace GrabbySlappy;

// Walking hand in hand.
//  - Yours: while you hold someone's hand (anyone: a player, an NPC) and slow-walk, on your screen they come along -
//    drawn beside you where they were (a draw offset: their real spot doesn't change), facing your way, walking.
//    Let go, or run, and they blend back to where they really are.
//  - Theirs (a pair, with the plugin): when you walk off holding their hand, their game follows you for real (the
//    game's own /follow) - so they really walk with you, for everyone; the beside-you placement is still faked on top.
public sealed partial class Plugin {
    /// <summary>
    /// Holding hands, you turn round (quickly - they're left where they were): they're on your other side now, so the
    /// hands swap - yours on their side lets go, the other takes their hand that's toward you (theirs swaps too) - instead
    /// of your arm reaching back across you. Walking together they then stay on that side.
    /// </summary>
    private void SwapHandsIfCrossed(nint me, Vector3 myAt, float myYaw, nint who, LedOne? l, Vector3 real, float theirYaw) {
        HandHold? h = null;
        foreach(var one in hands)
            if(one is { Releasing: false, Away: false } && one.Actor == who && ZoneDef.All[one.Zone].Kind == ZoneKind.Hand) { h = one; break; }
        if(h == null || HoldsBoth(me, who)) return;   // (both hands: face to face - nothing to swap)
        var theirAt = l?.At ?? real;
        var toThem = Horizontal(theirAt - myAt);
        if(toThem.LengthSquared() < 0.01f) return;
        // (model +X is a character's left)
        var myLeft = Vector3.Transform(Vector3.UnitX, Quaternion.CreateFromAxisAngle(Vector3.UnitY, myYaw));
        var lateral = Vector3.Dot(toThem, myLeft);
        if(MathF.Abs(lateral) < 0.12f) return;   // (in front / behind: not decided yet)
        var mySide = lateral > 0 ? 0 : 1;
        // their hand toward you
        // (led: they face your way - so you're on their other side: their hand toward you is the other one to yours.
        // Worked out from where they face only when they're not led - else it flipped while they were still turning)
        int theirSide;
        if(l != null && !l.Releasing) theirSide = 1 - mySide;
        else {
            var theirLeft = Vector3.Transform(Vector3.UnitX, Quaternion.CreateFromAxisAngle(Vector3.UnitY, theirYaw));
            var theirLateral = Vector3.Dot(-toThem, theirLeft);
            theirSide = MathF.Abs(theirLateral) < 0.12f ? ZoneDef.HandSideOf(h.Zone) : theirLateral > 0 ? 0 : 1;
        }
        // (a leash: only which of your hands holds it matters - their hands are free)
        if(h.Leash) theirSide = ZoneDef.HandSideOf(h.Zone);
        if(mySide == h.Side && theirSide == ZoneDef.HandSideOf(h.Zone)) return;
        // the other hand busy with something else: it stays as it is
        if(mySide != h.Side && hands[mySide] is { Releasing: false } busy && !(busy.Actor == who && busy.Zone == ZoneDef.HandZone(theirSide))) return;
        CloneSay($"turned round - swapping hands (your {SideName[h.Side]} -> {SideName[mySide]}, theirs {SideName[ZoneDef.HandSideOf(h.Zone)]} -> {SideName[theirSide]})");
        if(mySide != h.Side) h.Releasing = true;
        var hold = new HandHold {
            Side = mySide, Actor = who, Zone = ZoneDef.HandZone(theirSide), HasTarget = true, Size = h.Size,
            SurfaceWorld = h.SurfaceWorld, OutwardWorld = h.OutwardWorld, UpWorld = h.UpWorld,
            Weight = mySide == h.Side ? h.Weight : 0, Leash = h.Leash,
        };
        hands[mySide] = hold;
        StartGrip(hold, hold.SurfaceWorld);
        if(l != null) l.Side = mySide == 0 ? 1f : -1f;   // (walking together: they stay on this side now)
    }

    /// <summary>The key a pair is led under: their copy once it has taken over (else the real one).</summary>
    private nint LedKey(nint actor) {
        var real = PairOfCopy(actor) is var r and not 0 ? r : actor;
        var copy = PairCopyOf(real);
        if(copy != 0 && led.ContainsKey(copy)) return copy;
        return real;
    }

    private sealed class LedOne {
        public Vector3 At;              // where they're drawn (world)
        public Vector3 Moved;           // how they move (world, per second; eased)
        public float Apart;             // how far from you they stay (as when it started - closer with a big height gap)
        public float BaseApart;         // (as when it started)
        public float Facing, StartRotation;
        public ushort Anim;             // the walk playing (0: none)
        public float MovingFor, StillFor;
        public bool Releasing;
        public Vector3 LastReal;
        public Vector3 Origin;          // where they really stood when it started
        // how a drawing offset shows up (it may come out turned with the character): learned from where they're drawn
        public Vector3 Written;
        public float MapAngle, NoShowFor;
        public bool MapKnown, UsePosition;   // (the offset does nothing for them: their position itself, on your screen)
        public int Mode, ModeVotes;          // the offset: 0 not known yet, 1 in world directions, 2 turned with them
        public float WrittenFacing;
        public float Side;
        public int JumpPhase;                // jumping with you: 1 taking off, 2 in the air, 3 landing
        public float JumpTime;
        public Vector3 Local;               // (debug: how they move against their facing)
        public bool NoRun;
        public bool LeashPulled;
        public float YankPull;              // (yanked on your leash: how much further they're pulled toward you)            // (on your leash: being pulled along now - kept on till you stop, no flicker)
        public int SpeedSlot;
        public float SwimDrop;              // swimming with you: drawn this much lower (as the game draws you lower), eased
        public float FootY = float.NaN;     // (their feet's height: on their own ground - eased up / down steps)
        public float GroundY;               // (the ground under them, last looked up...)
        public Vector2 GroundFrom;          // (...here)
        public bool GroundKnown;
        public float Lift;                  // (a pair's copy: drawn this much higher - as their heels have the real one)
        public bool Hidden;                 // you on a mount with no seat for them: not drawn till you get off
        public bool FaceToFace;             // led by both hands: in front of you, facing you
        public float RealStep;              // how far their real spot moved this frame (learning the offset only while it's still)
        public readonly ushort[] MirrorLayers = new ushort[14];
        public ushort MimicAnim;
        public float WalkingFor, StoppedFor, TrailNow, DragNow, TrailSpeed;
        public float StuckFor;              // (a pair this far from where they should be this long: let go - PairBreak.cs)   // (trail / drag over time: a lot setting off, easing as they keep up)
        public bool WasTrailing;            // (a pair walking beside the one leading: that one's own movement animation, played as is)   // (a pair's copy: their animation layers as last copied onto it)
        public bool Watch;                  // (watching: a pair walking someone else by the hand - both shown as copies; Watchers.cs)
        public Vector3? WatchEased;         // (where it's eased to, watching)
        public DateTime WatchRetryAt;
        public bool External;               // (you're the one led: the one leading you, shown as a copy - kept by WalkWithPair, not your hands)
        public Vector3 RealDelta;           // (and which way - the offset written now shows next frame, when they've moved on as much)
        public bool Riding;                 // on the seat behind you
        public bool OwnIdle = true;         // their own animation (before ours): just standing (else, held: the idle replaces it)
        public bool Locked;                 // in the animation lock (by us), and what they were in before
        public CharacterModes WasMode;
        public byte WasParam;                  // their model has no run (some NPCs): a quicker walk instead
        public float RunMissingFor;                   // which side of you they walk on (+1 / -1), from where they were
    }

    // ActionTimeline: normal/walk, walk_b, walk_l, walk_r
    private const ushort JumpStart = 31, JumpFalling = 32, JumpLanding = 33;   // normal/jump_start, _falling, _landing
    private bool selfJumping, selfRunning;
    private Vector3 selfVelocity;
    private Vector3 selfStep;   // how far you moved this frame (the offset written now shows next frame: aimed there)
    private const ushort Idle = 3;                                               // normal/idle
    private const ushort RunForward = 22, RunLeft = 23, RunRight = 24;          // normal/run, run_l, run_r
    private const ushort WalkForward = 13, WalkBack = 16, WalkLeft = 14, WalkRight = 15;
    private readonly Dictionary<nint, LedOne> led = new();
    private Vector3 lastSelfAt;
    private bool hadSelfAt;

    /// <summary>Every frame (UI thread): the ones you lead by the hand. They're held by the hand, not glued to you: they
    /// keep about the distance they were at (pulled along when you go further, not swung round when you turn), face the
    /// way you do, and walk forward / back / sideways by how they actually move.</summary>
    private unsafe void UpdateLead(float dt) {
        var self = Objects.LocalPlayer;
        dt = Math.Clamp(dt, 0.001f, 0.1f);
        UpdateClones(dt);
        if(self == null || !config.LeadByHand || Client.IsGPosing) { foreach(var l in led.Values) l.Releasing = true; StepLed(dt); return; }
        var at = self.Position;
        var selfMoved = hadSelfAt ? Horizontal(at - lastSelfAt) : Vector3.Zero;
        selfStep = selfMoved.Length() < 0.6f ? selfMoved : Vector3.Zero;
        var speed = selfMoved.Length() / dt;
        lastSelfAt = at;
        hadSelfAt = true;
        selfJumping = ((CharacterStruct*)self.Address)->IsJumping();
        var control = Control.Instance();
        var moving = speed > 0.4f;
        // your own ground (and how far above it you are: jumping - the ones with you go up as much)
        using(Time("lead: ground")) {
            if(!selfGroundKnown || Horizontal(at - selfGroundFrom).Length() > 0.03f || MathF.Abs(at.Y - selfGroundFrom.Y) > 0.05f) {
                selfGround = FloorUnder(at, at.Y) is { } mine && mine <= at.Y + 0.3f && mine > at.Y - 3f ? MathF.Min(mine, at.Y) : at.Y;
                selfGroundFrom = at;
                selfGroundKnown = true;
            }
        }
        selfAboveGround = Math.Clamp(at.Y - selfGround, 0, 4);
        selfVelocity = Vector3.Lerp(selfVelocity, selfMoved / dt, 1 - MathF.Exp(-dt * 10));
        // running when you are: moving with walking off (the game's own walk toggle - not guessed from speed)
        selfRunning = moving && control != null && !control->IsWalking;
        // a held character gone from the game (out of range - a player, say): the hand lets go of it at once (nothing of
        // it is left to hold - and it mustn't be read any more)
        var present = new HashSet<nint>();
        foreach(var obj in Objects) present.Add(obj.Address);
        for(var i = 0; i < hands.Length; i++)
            if(hands[i] is { } gone && gone.Actor != self.Address && !present.Contains(gone.Actor) && CloneOf(gone.Actor) == null) {
                CloneSay($"the one held by the hand is gone (out of range?) - letting go");
                partners.Remove(gone.Actor);
                led.Remove(gone.Actor);
                hands[i] = null;
            }
        // (a leash on someone who's gone: unclipped - back in your hands)
        if(leashLines.RemoveAll(line => !present.Contains(line.Actor) && CloneOf(line.Actor) == null) > 0) {
            RenumberLeashes();
            leashCarry = true;
        }
        LetGoOnMounts(self.Address);
        var holding = new HashSet<nint>();
        foreach(var h in hands)
            if(h is { Releasing: false } && ZoneDef.All[h.Zone].Kind == ZoneKind.Hand && h.Actor != self.Address) holding.Add(h.Actor);
        // (free mode: nobody on a leash is led - they go their own way, as you do)
        if(!LeashFree) foreach(var line in leashLines) if(!IsCompanion(line.Actor)) holding.Add(LedKey(line.Actor));   // (a minion on the leash goes its own way)
        // (the pair you carry: at your feet, wherever you go - Carry.cs)
        CarryLed(holding);
        // a synced pair: led by you only while you lead (whoever pressed a movement key last - LeadSwap.cs) - following
        // them, they're placed by what they send; and one who holds your hand is led by you too, while you lead
        // (a pair: walking hand in hand only once it's agreed - HandConsent.cs)
        holding.RemoveWhere(who => IsPair(who) && !WalkAgreedWith(who));   // (a leash: once they accepted it - LeashConsent.cs)
        var following = holding.Where(who => IsPair(who) && !ILeadActor(who)).ToHashSet();
        holding.ExceptWith(following);
        foreach(var remote in remotes.Values)
            if(remote.Owner != 0 && HoldsMyHand(remote, self.Address) && WalkAgreed(remote) && ILead(remote)) holding.Add(LedKey(remote.Owner));
        foreach(var who in holding) {
            var obj = (GameObjectStruct*)who;
            var real = (Vector3)obj->Position;
            SwapHandsIfCrossed(self.Address, at, self.Rotation, who, led.TryGetValue(who, out var crossing) ? crossing : null, real, obj->Rotation);
            // a big height gap: they stand closer (so the smaller one's arm goes up to the hand, not out sideways)
            var closer = float.MaxValue;
            var natural = float.MaxValue;   // (and however far they stood when you took their hand: comfortably close)
            foreach(var h in hands)
                if(h is { Releasing: false } && h.Actor == who && ZoneDef.All[h.Zone].Kind == ZoneKind.Hand) {
                    closer = CloserApart(self.Address, h.Side, who, ZoneDef.HandSideOf(h.Zone));
                    natural = NaturalApart(self.Address, h.Side, who, ZoneDef.HandSideOf(h.Zone));
                    break;
                }
            // both their hands in yours, moving off: face to face (your left in their right, your right in their left) -
            // standing (an animation, say), the hands are just held where they are
            var onLeash = MyLeashOn(who);   // (on your leash: they walk behind you, off to the side - Leash.cs)
            // (carried by you: what's seen of them hangs on you - Carry.cs; their own character keeps just in front of
            // you, facing you: where they'll stand once put down, not inside you)
            var carrySlot = CarrySlotOf(who);
            var carriedNow = carrySlot >= 0;
            if(carriedNow) { natural = 0.75f; closer = 0.75f; }
            var faceToFace = !onLeash && (carriedNow || ((HoldsBoth(self.Address, who) || HoldsBoth(who, self.Address)) && (moving || (led.TryGetValue(who, out var already) && already.FaceToFace))));
            // an arm round each other (/slappy cpose - HoldPoses.cs): right at your side, standing too - no trailing, no
            // drag, no falling back and catching up (the walking sliders are for a hand held at arm's length)
            var tight = !onLeash && !faceToFace && natural < float.MaxValue && !FacingPair(self.Address, who) && HoldKindOnBody(self.Address, who);
            if(tight) closer = MathF.Min(closer, natural);
            if(faceToFace && hands[0] is { } leftHold && hands[1] is { } rightHold &&
               (leftHold.Zone != ZoneDef.HandZone(1) || rightHold.Zone != ZoneDef.HandZone(0))) {
                leftHold.Zone = ZoneDef.HandZone(1);
                rightHold.Zone = ZoneDef.HandZone(0);
                CloneSay("holding both hands - face to face");
            }
            if(!led.TryGetValue(who, out var l)) {
                // (it starts when you move off - standing, they stay where they are; unless they should come closer, or
                // face you)
                if(!moving && !(onLeash && (LeashPlaceNowOn || LeashLineOf(who) is { Relocating: true })) && closer >= Horizontal(real - at).Length() - 0.05f) continue;
                var startYaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, self.Rotation);
                var startSide = Vector3.Dot(Horizontal(real - at), Vector3.Transform(Vector3.UnitX, startYaw)) >= 0 ? 1f : -1f;
                led[who] = l = new LedOne {
                    Side = startSide,
                    At = real, LastReal = real, Origin = real, StartRotation = obj->Rotation, Facing = obj->Rotation,
                    // NPCs and players who aren't your pairs: moved on your screen (the game keeps drawing them however
                    // far you take them); pairs really follow you, so they're only nudged (a drawing offset)
                    // (another player who isn't your pair: drawn somewhere else instead - where the game puts them is
                    // put back every frame from what the server says, so moving them only drags them about)
                    UsePosition = !IsPair(who) && obj->ObjectKind != ObjectKind.Pc,
                    Apart = Math.Clamp(Horizontal(real - at).Length(), 0.45f, 0.95f),
                };
                l.BaseApart = l.Apart;
                if(carriedNow) l.BaseApart = l.Apart = 0.75f;
                // an NPC: a copy of it on your screen takes over, so it can't vanish when you take it out of range
                CloneSay($"leading object {obj->ObjectIndex} (kind {obj->ObjectKind}, moved on screen {l.UsePosition}, setting {config.KeepNpcsInView})");
                if(config.KeepNpcsInView && l.UsePosition && obj->ObjectKind != ObjectKind.Pc && CloneOf(who) == null) StartClone(who);
                // a synced pair: a copy of them walks with you on your screen (their mods on it too) - the real one, hidden,
                // really walks along underneath (what everyone else sees)
                // (or - real pairs - their real character, held on your screen and placed by us: no copy at all)
                else if(config.RealPairs && obj->ObjectKind == ObjectKind.Pc && IsPair(who) && CloneOf(who) == null && HoldReal(who)) l.UsePosition = true;
                else if(config.PairCopies && obj->ObjectKind == ObjectKind.Pc && IsPair(who) && CloneOf(who) == null) StartClone(who, true);
                // (test: another player who isn't synced - held and placed by us like a real pair, on your screen only)
                else if(StrangersTest && obj->ObjectKind == ObjectKind.Pc && !IsPair(who) && CloneOf(who) == null && HoldReal(who)) l.UsePosition = true;
            }
            l.Releasing = false;   // (walking, running, sprinting: they keep up)
            if(l.External) {
                // you took the lead from them: they stay on the side of you they're on now (their copy was placed by them,
                // on the side their hand is - keeping it there keeps the arms uncrossed)
                var yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, self.Rotation);
                var lateral = Vector3.Dot(Horizontal(l.At - at), Vector3.Transform(Vector3.UnitX, yaw));
                if(MathF.Abs(lateral) > 0.05f) l.Side = lateral > 0 ? 1f : -1f;
                CloneSay($"you took the lead - they stay on your {(l.Side > 0 ? "left" : "right")}");
            }
            l.External = false;    // (you lead them now - not placed by what they send)
            if(l.BaseApart <= 0) l.BaseApart = l.Apart;
            if(carriedNow) l.BaseApart = 0.75f;
            if(onLeash) {
                // on your leash: they stay where they are - walking toward them, or round them, moves nobody; only
                // once you're further than the leash reaches are they pulled along after you (facing the way they're pulled).
                // Pulled along, they swing round to trail behind you off to the side of the hand with their leash - each one
                // in that hand further round than the one before - not right on your heels, or in each other
                var leashFrom = l.At;
                var leashLine = LeashLineOf(who);
                var yawNow = Quaternion.CreateFromAxisAngle(Vector3.UnitY, self.Rotation);
                var sideWay = Vector3.Transform(Vector3.UnitX, yawNow);   // (your left)
                int spotSide = leashLine?.Side ?? 1, spotSlot = leashLine?.Slot ?? 0;
                var wantWay = LeashSpotWay(self.Rotation, spotSide, spotSlot);
                var spotDistance = LeashSpot(spotSide, spotSlot).Distance * LeashBodyScaleKnown(who) * Math.Clamp(leashLine?.Length ?? 1, 0.3f, 1f);   // (smaller ones: a shorter leash, closer - free mode's goes shorter than a follow mode's does)
                var off = Horizontal(l.At - at);
                var reach = off.Length();
                // pulled: once you're past the leash's length - and it stays that way while you keep going (only once you
                // stop, or come well back toward them, does it end: it flickered on and off every step before)
                if(!l.LeashPulled && moving && reach > spotDistance + 0.03f) l.LeashPulled = true;
                else if(l.LeashPulled && (!moving || reach < spotDistance - 0.35f)) l.LeashPulled = false;
                var walked = false;   // (they're walked along this frame)
                var relocating = false;
                if(leashLine is { Relocating: true } && (moving || LeashPlaceNowOn)) leashLine.Relocating = false;   // (walking: the usual takes them there)
                if(leashLine is { Relocating: true }) {
                    // moved to another spot (the leashes window): they walk over to it, you standing
                    var spotAt = at + wantWay * spotDistance;
                    var toSpot = Horizontal(spotAt - l.At);
                    var length = toSpot.Length();
                    var most = 1.7f * dt;
                    if(length <= most + 0.02f) { l.At = new Vector3(spotAt.X, l.At.Y, spotAt.Z); leashLine.Relocating = false; }
                    else { l.At += toSpot / length * most; walked = relocating = true; }
                } else if(LeashPlaceNowOn) {
                    // (dev: straight onto their spot - standing too - to see the layout)
                    var spotAt = at + wantWay * spotDistance;
                    l.At = Vector3.Lerp(l.At, new Vector3(spotAt.X, l.At.Y, spotAt.Z), 1 - MathF.Exp(-dt * 6));
                    walked = moving;
                } else if(LeashFree) {
                    // (free mode: nobody's led - whoever's still here from a follow mode stays put till let go)
                    l.LeashPulled = false;
                } else if(LeashFront) {
                    // walked in front of you: as you walk they're kept out ahead on their spot (walking toward them walks
                    // them on); standing, they stand where they are
                    if(moving) {
                        var spotAt = at + wantWay * spotDistance;
                        var toSpot = Horizontal(spotAt - l.At);
                        var most = (selfVelocity.Length() * 1.4f + 1.2f) * dt;
                        var length = toSpot.Length();
                        l.At += length > most ? toSpot / length * most : toSpot;
                        walked = true;
                    }
                } else if(l.LeashPulled) {
                    // pulled: dragged along at the leash's length - and on round to their own spot, quicker than you're
                    // going (so they really get there, not lag behind it)
                    var held = reach > spotDistance ? new Vector3(at.X, l.At.Y, at.Z) + off / reach * spotDistance : l.At;
                    var spotAt = at + wantWay * spotDistance;
                    var toSpot = Horizontal(spotAt - held);
                    var most = (selfVelocity.Length() * 1.4f + 1.2f) * dt;
                    var length = toSpot.Length();
                    l.At = held + (length > most ? toSpot / length * most : toSpot);
                    walked = true;
                }
                // (yanked while you're walking: a quick step toward you, turning to you - standing, only their body jerks)
                if(l.YankPull > 0 && !moving) l.YankPull = 0;
                if(l.YankPull > 0) {
                    var toYou = Horizontal(at - l.At);
                    var gap = toYou.Length();
                    var room = gap - config.LeashKeepApart - 0.05f;
                    if(room <= 0 || gap < 0.001f) l.YankPull = 0;
                    else {
                        var yankStep = MathF.Min(MathF.Min(l.YankPull, dt * 3f), room);
                        l.At += toYou / gap * yankStep;
                        l.YankPull -= yankStep;
                        l.Facing = TurnToward(l.Facing, MathF.Atan2(toYou.X, toYou.Z), 10f * dt);
                    }
                }
                // (not in you: you walking into them moves them aside - out of your way, not shoved on ahead)
                var keepOff = config.LeashKeepApart;
                var fromYou = Horizontal(l.At - at);
                if(fromYou.Length() is var near && near < keepOff) {
                    var going = Horizontal(selfVelocity);
                    var away = near > 0.001f ? fromYou / near : -sideWay;
                    if(going.LengthSquared() > 0.04f) {
                        var ahead = Vector3.Normalize(going);
                        if(Vector3.Dot(away, ahead) > 0) {
                            // (in front of where you're going: to whichever side of your path they're on)
                            var across = Vector3.Cross(Vector3.UnitY, ahead);
                            var sideOf = Vector3.Dot(fromYou, across);
                            if(MathF.Abs(sideOf) < 0.02f) sideOf = spotSide == 0 ? Vector3.Dot(sideWay, across) : -Vector3.Dot(sideWay, across);
                            away = Vector3.Normalize(across * MathF.Sign(sideOf) + away * 0.3f);
                        }
                    }
                    l.At += away * (keepOff - near);
                }
                l.At.Y = LedFeetY(l, dt);
                var leashStep = Horizontal(l.At - leashFrom) / dt;
                l.Moved = Vector3.Lerp(l.Moved, leashStep, 1 - MathF.Exp(-dt * 6));
                // facing: the way they're going (eased - not every little nudge); standing on their spot (placed there), your way
                if(walked && l.Moved.LengthSquared() > 0.25f) l.Facing = TurnToward(l.Facing, MathF.Atan2(l.Moved.X, l.Moved.Z), 6f * dt);
                else if(LeashPlaceNowOn && !moving) l.Facing = TurnToward(l.Facing, self.Rotation, 4f * dt);
                // (walking only while they're really walked along - standing still they stand still)
                l.MimicAnim = !WalksLikePair(who) ? (ushort)0 : walked && moving ? SelfMoveTimeline() : relocating ? WalkForward : (ushort)0;
                l.FaceToFace = false;
                l.WasTrailing = false;
                continue;
            }
            l.Apart += ((onLeash ? l.Apart : tight ? natural : MathF.Min(MathF.Min(l.BaseApart, natural), closer)) - l.Apart) * (1 - MathF.Exp(-dt * (tight ? 5 : 3)));
            var before = l.At;
            // held by the hand: further than they were, they're pulled along (straight toward you) - closer is fine
            var toThem = Horizontal(l.At - at);
            var apart = toThem.Length();
            // drag: a little behind you, pulled along by the hand - more the quicker you go (the drag slider)
            // trail / drag over time: setting off, they're caught out - a lot (80%, or the sliders if more), easing to the
            // sliders over a couple of seconds as they speed up to match you; stopping, it settles slowly to next to
            // nothing (and they drift up beside you)
            var walkingOn = moving && !faceToFace;
            if(walkingOn) { l.WalkingFor += dt; l.StoppedFor = 0; } else { l.WalkingFor = 0; l.StoppedFor += dt; }
            // (the start held for the first 40% of the catch up time - so they really fall back that far, as the same
            // sliders held would - then eased to the sliders over the rest)
            var settleTime = MathF.Max(config.LeadSettle, 0.1f);
            var settle = Math.Clamp((l.WalkingFor - settleTime * 0.4f) / (settleTime * 0.6f), 0f, 1f);
            settle = settle * settle * (3 - 2 * settle);
            float Wanted(float cruise) => walkingOn ? cruise + (config.LeadStart - cruise) * (1 - settle) : MathF.Min(0.05f, cruise);
            float Ease(float now, float wanted) => now + (wanted - now) * (1 - MathF.Exp(-dt * (wanted > now ? 8f : walkingOn ? 1.2f : 1.5f)));
            l.TrailNow = tight ? 0 : Ease(l.TrailNow, Wanted(config.LeadTrail));
            l.DragNow = tight ? 0 : Ease(l.DragNow, Wanted(config.LeadDrag));
            // (how fast: up at once, down slowly - stopping, the trail fades as they come level)
            var goingNow = selfVelocity.Length();
            l.TrailSpeed += (goingNow - l.TrailSpeed) * (1 - MathF.Exp(-dt * (goingNow > l.TrailSpeed ? 8f : 1.2f)));
            // (behind: a base, more the quicker - walking hand in hand ~0.6 m at full, ~0.25 m at 40%; running more)
            var dragBack = !faceToFace ? l.TrailNow * Math.Clamp(l.TrailSpeed * 0.12f + MathF.Min(l.TrailSpeed, 1f) * 0.3f, 0f, 0.8f) : 0f;
            var keep = MathF.Sqrt(l.Apart * l.Apart + (dragBack + l.DragNow * 0.25f) * (dragBack + l.DragNow * 0.25f)) + 0.08f;
            if(apart > keep) l.At = new Vector3(at.X, l.At.Y, at.Z) + toThem / apart * keep;
            // walking together: they come to your side (the side they started on - it doesn't swap) and keep up;
            // turning on the spot, they stay where they are (no swinging round you)
            if(moving && !faceToFace) {
                // they move with you (your step this frame), and close what's left to your side - so they walk level with
                // you instead of trailing
                var yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, self.Rotation);
                var beside = at + Vector3.Transform(Vector3.UnitX, yaw) * l.Side * l.Apart - Vector3.Transform(Vector3.UnitZ, yaw) * dragBack;
                // (with drag: they don't take all of your step at once - they lag a moment, getting going, and catch up)
                l.At += selfMoved * (1 - l.DragNow * 0.35f);
                l.At += Horizontal(beside - l.At) * (1 - MathF.Exp(-dt * 6 * (1 - l.DragNow * 0.5f)));
            } else if(tight) {
                // (an arm round each other, standing: they come in to your side and turn with you)
                var yawTight = Quaternion.CreateFromAxisAngle(Vector3.UnitY, self.Rotation);
                var besideTight = at + Vector3.Transform(Vector3.UnitX, yawTight) * l.Side * l.Apart;
                l.At += Horizontal(besideTight - l.At) * (1 - MathF.Exp(-dt * 4f));
            } else if(!faceToFace && l.StoppedFor < 2f && l.WasTrailing) {
                // just stopped: they drift up beside you as the trail fades (not snapped level - and only a moment, so
                // turning on the spot later doesn't swing them round)
                var yawStop = Quaternion.CreateFromAxisAngle(Vector3.UnitY, self.Rotation);
                var besideStop = at + Vector3.Transform(Vector3.UnitX, yawStop) * l.Side * l.Apart - Vector3.Transform(Vector3.UnitZ, yawStop) * dragBack;
                l.At += Horizontal(besideStop - l.At) * (1 - MathF.Exp(-dt * 2.5f));
            }
            if(walkingOn) l.WasTrailing = true; else if(l.StoppedFor >= 2f) l.WasTrailing = false;
            l.FaceToFace = faceToFace;
            if(faceToFace) {
                // in front of you, facing you (walking, they walk backwards with you)
                // (carried by you: each in their own place round you - Carry.cs)
                var yawFace = Quaternion.CreateFromAxisAngle(Vector3.UnitY, self.Rotation + CarryAngle(carrySlot));
                var inFront = at + Vector3.Transform(Vector3.UnitZ, yawFace) * MathF.Min(l.Apart, 0.75f);
                if(!moving) l.At += Horizontal(inFront - l.At) * (1 - MathF.Exp(-dt * 4));
                else { l.At += selfMoved; l.At += Horizontal(inFront - l.At) * (1 - MathF.Exp(-dt * 6)); }
            }
            l.At.Y = LedFeetY(l, dt);   // (on their own ground - stairs, ramps - and up with you when you jump)
            var step = Horizontal(l.At - before) / dt;
            l.Moved = Vector3.Lerp(l.Moved, step, 1 - MathF.Exp(-dt * 10));
            // facing: yours (turned toward it smoothly) - face to face: toward you
            l.Facing = TurnToward(l.Facing, faceToFace ? self.Rotation + MathF.PI + CarryAngle(carrySlot) : self.Rotation, 6f * dt);
            // a pair beside you, walking: your very movement - the animation you're playing (a diagonal strafe too) and
            // the way you face, exactly
            l.MimicAnim = !faceToFace && WalksLikePair(who) ? SelfMoveTimeline() : (ushort)0;
            if(l.MimicAnim != 0) l.Facing = SelfDrawnYaw(self.Rotation);   // (as your model's drawn - the game turns it into a diagonal strafe)
            // a copy that came through a teleport has no real one to go back to: let go, it stays where it is
            if(CloneOf(who) is { Original: 0 }) { l.Origin = l.At; l.StartRotation = l.Facing; }
        }
        // the ones on your leashes: apart from each other - each pair pushed apart, half each (a while to settle, not
        // snapped - two in the very same spot go their own leash's way)
        if(leashLines.Count > 1) {
            var on = new List<(LedOne L, int Side)>();
            foreach(var line in leashLines)
                if(led.TryGetValue(LedKey(line.Actor), out var leashedOne) && holding.Contains(LedKey(line.Actor))) on.Add((leashedOne, line.Side));
            var leftWay = Vector3.Transform(Vector3.UnitX, Quaternion.CreateFromAxisAngle(Vector3.UnitY, self.Rotation));
            var keep = config.LeashKeepApart;
            for(var round = 0; round < 2; round++)
                for(var i = 0; i < on.Count; i++)
                    for(var j = i + 1; j < on.Count; j++) {
                        var gap = Horizontal(on[i].L.At - on[j].L.At);
                        var d = gap.Length();
                        if(d >= keep) continue;
                        var away = d > 0.01f ? gap / d : leftWay * (on[i].Side <= on[j].Side ? 1 : -1);
                        var push = away * ((keep - d) * 0.5f * Math.Clamp(dt * 20, 0.2f, 1f));
                        on[i].L.At += push;
                        on[j].L.At -= push;
                    }
        }
        foreach(var (who, l) in led)
            if(!holding.Contains(who) && !l.External) {
                // (they took the lead: their copy stays as it is - now placed by what they send - not let go of)
                if(following.Contains(who)) { l.External = true; l.Releasing = false; }
                else l.Releasing = true;
            }
        BreakIfStuck(dt);
        RetakeHands();
        cloneTried.RemoveWhere(o => !holding.Contains(o) && !following.Contains(o));
        // held but not led (standing): they stand idle too - or swim, with you
        foreach(var who in new List<nint>(idled.Keys))
            if(!holding.Contains(who) || led.ContainsKey(who) || !present.Contains(who)) { if(present.Contains(who)) EndHeldIdle(who, idled[who]); idled.Remove(who); }
        foreach(var who in holding)
            if(!led.ContainsKey(who) && ((GameObjectStruct*)who)->ObjectKind != ObjectKind.Pc) HeldIdle(who);   // (NPCs: a player keeps their own animation)
        StepLed(dt);
    }

    // ---------------------------------------------------------------- you on a mount

    /// <summary>You on a mount.</summary>
    private unsafe bool SelfRiding() =>
        Objects.LocalPlayer is { } me && ((CharacterStruct*)me.Address)->Mount.MountId != 0;

    // ---------------------------------------------------------------- held: standing idle (or swimming with you)

    private readonly Dictionary<nint, LedOne> idled = new();
    private Dictionary<uint, string>? timelineKeys;
    private ushort lastSwim;

    /// <summary>An animation's name (its ActionTimeline key, e.g. "normal/idle").</summary>
    private string TimelineKey(uint id) {
        if(timelineKeys == null) {
            timelineKeys = new Dictionary<uint, string>();
            try {
                foreach(var row in Data.GetExcelSheet<Lumina.Excel.Sheets.ActionTimeline>())
                    timelineKeys[row.RowId] = row.Key.ExtractText();
            } catch(Exception e) { Log.Warning($"[lead] couldn't read the animation names: {e.Message}"); }
        }
        return timelineKeys.TryGetValue(id, out var key) ? key : string.Empty;
    }

    // ---- the ground: everyone led stands on their own (stairs, ramps) - not at your height
    private float selfGround, selfAboveGround;
    private Vector3 selfGroundFrom;
    private bool selfGroundKnown;

    /// <summary>The ground under a spot: the game's collision, straight down from a little above <paramref name="near"/>
    /// (a stair or two up) - null: none (a drop, a hole).</summary>
    private static unsafe float? FloorUnder(Vector3 spot, float near) {
        var origin = new Vector3(spot.X, near + 1.6f, spot.Z);
        if(!FFXIVClientStructs.FFXIV.Common.Component.BGCollision.BGCollisionModule.RaycastMaterialFilter(origin, new Vector3(0, -1, 0), out var hit, 6f)) return null;
        return float.IsFinite(hit.Point.Y) ? hit.Point.Y : null;
    }

    /// <summary>Where a led one's feet go: on the ground under them (looked up again once they've moved a little), eased
    /// up and down steps - plus however far you're off the ground (a jump). No ground there: yours.</summary>
    private float LedFeetY(LedOne l, float dt) {
        var spot = new Vector2(l.At.X, l.At.Z);
        if(!l.GroundKnown || Vector2.Distance(spot, l.GroundFrom) > 0.03f) {
            using(Time("lead: ground")) {
                var from = l.GroundKnown ? MathF.Max(l.GroundY, selfGround) : selfGround;
                var ground = FloorUnder(l.At, from);
                l.GroundY = ground is { } y && MathF.Abs(y - selfGround) < 3f ? y : selfGround;
            }
            l.GroundFrom = spot;
            l.GroundKnown = true;
        }
        if(float.IsNaN(l.FootY) || MathF.Abs(l.FootY - l.GroundY) > 3f) l.FootY = l.GroundY;
        l.FootY += (l.GroundY - l.FootY) * (1 - MathF.Exp(-dt * 14));
        return l.FootY + selfAboveGround;
    }

    /// <summary>Whether a character is just standing (its own animation: none, or an idle - no emote, no pose).</summary>
    private unsafe bool StandingIdle(CharacterStruct* character) {
        if(character->Mode is not CharacterModes.Normal) return false;
        var playing = character->Timeline.TimelineSequencer.GetSlotTimeline(0);
        if(playing == 0) return true;
        var key = TimelineKey(playing);
        return key.Length == 0 || key.Contains("idle", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>You swimming (or diving): the animation you're in, for those you hold to swim with you (0: not).</summary>
    private unsafe ushort SelfSwim() {
        if(Objects.LocalPlayer is not { } self) return 0;
        var playing = ((CharacterStruct*)self.Address)->Timeline.TimelineSequencer.GetSlotTimeline(0);
        if(playing == 0) return 0;
        var key = TimelineKey(playing);
        var swim = key.StartsWith("swim", StringComparison.OrdinalIgnoreCase) || key.Contains("/swim", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("dive", StringComparison.OrdinalIgnoreCase) || key.Contains("/dive", StringComparison.OrdinalIgnoreCase);
        // (an action in the water - sprint, an emote: still swimming, they keep the last swim; only a plain movement
        // animation that isn't a swim ends it)
        if(!swim && lastSwim != 0 && !key.StartsWith("normal/", StringComparison.OrdinalIgnoreCase)) return lastSwim;
        var result = swim ? (ushort)playing : (ushort)0;
        if(result != lastSwim) {
            if(result != 0 && lastSwim == 0) CloneSay($"you're swimming ({key}) - those you hold swim with you");
            else if(result == 0) CloneSay($"you stopped swimming (now {key})");
            lastSwim = result;
        }
        return result;
    }

    private ushort lastTurn;

    /// <summary>You turning on the spot: the animation you turn in (0: not).</summary>
    private unsafe ushort SelfTurning() {
        if(Objects.LocalPlayer is not { } self) return 0;
        var playing = ((CharacterStruct*)self.Address)->Timeline.TimelineSequencer.GetSlotTimeline(0);
        if(playing == 0) return 0;
        var key = TimelineKey(playing);
        var turning = key.StartsWith("normal/", StringComparison.OrdinalIgnoreCase) && key.Contains("turn", StringComparison.OrdinalIgnoreCase);
        var result = turning ? (ushort)playing : (ushort)0;
        if(result != lastTurn) { if(result != 0) CloneSay($"you're turning on the spot ({key}) - they turn with you"); lastTurn = result; }
        return result;
    }

    /// <summary>Held by your hand, standing (not led): into the idle if they're doing something else (an emote, a pose,
    /// work), or swimming as you are.</summary>
    private unsafe void HeldIdle(nint who) {
        var character = (CharacterStruct*)who;
        if(!idled.TryGetValue(who, out var st)) idled[who] = st = new LedOne();
        if(!st.Locked) st.OwnIdle = StandingIdle(character);
        var swim = SelfSwim();
        var want = swim != 0 ? swim : st.OwnIdle ? (ushort)0 : Idle;
        if(want == 0) { EndHeldIdle(who, st); return; }
        LockAnim(character, st);
        if(!st.Locked) return;   // (in a state that can't be locked: left alone)
        if(st.Anim != want) {
            character->Timeline.BaseOverride = want;
            if(((GameObjectStruct*)who)->ObjectKind == ObjectKind.Pc) character->Timeline.TimelineSequencer.PlayTimeline(want);
            st.Anim = want;
        }
    }

    private unsafe void EndHeldIdle(nint who, LedOne st) {
        if(st.Anim == 0 && !st.Locked) return;
        var character = (CharacterStruct*)who;
        character->Timeline.BaseOverride = 0;
        st.Anim = 0;
        UnlockAnim(character, st);
    }

    /// <summary>A paired player (sync) - they follow you for real.</summary>
    /// <summary>Walked along with your own walking animation: a pair - or (test) a player who isn't, held by us.</summary>
    private bool WalksLikePair(nint actor) => IsPair(actor) || (StrangersTest && held.ContainsKey(actor));

    private bool IsPair(nint actor) {
        if(PairOfCopy(actor) is var real and not 0) actor = real;   // (a pair's copy: who it's a copy of)
        foreach(var remote in remotes.Values) if(remote.Owner == actor || PairCopyOf(actor) == remote.Owner && remote.Owner != 0) return true;
        foreach(var (uid, peer) in syncPeers) if(peer.Online && peer.Ident.Length > 0 && byIdent.TryGetValue(peer.Ident, out var a) && a == actor && AutoCharacterOk(uid, a)) return true;
        return false;
    }

    private static Vector3 Horizontal(Vector3 v) => new(v.X, 0, v.Z);

    private static float TurnToward(float from, float to, float most) {
        var d = to - from;
        while(d > MathF.PI) d -= 2 * MathF.PI;
        while(d < -MathF.PI) d += 2 * MathF.PI;
        return from + Math.Clamp(d, -most, most);
    }

    /// <summary>Draws each led one where they're led (or blending back to where they are), walking the right way.</summary>
    private unsafe void StepLed(float dt) {
        if(led.Count == 0) return;
        var alive = new HashSet<nint>();
        foreach(var obj in Objects) alive.Add(obj.Address);
        foreach(var c in npcClones) if(c.Swapped && CloneAlive(c)) alive.Add(c.Clone);
        List<nint>? done = null;
        foreach(var (who, l) in led) {
            if(!alive.Contains(who)) { (done ??= new()).Add(who); continue; }
            var obj = (GameObjectStruct*)who;
            var character = (CharacterStruct*)who;
            if(CloneOf(who) is { Pair: true, Swapped: true, Original: not 0 } pairCopy && OriginalAlive(pairCopy)) {
                var realOne = (GameObjectStruct*)pairCopy.Original;
                l.Origin = realOne->Position;
                HideReal(pairCopy, l.At);
            }
            // (a held real one: where the server has them is what they go back to)
            if(held.TryGetValue(who, out var heldOne)) l.Origin = HeldTrueSpot(who, heldOne);
            var real = l.UsePosition ? l.Origin : (Vector3)obj->Position;
            // a copy let go far from where the real one stands: it just goes (the real one shows again, where it is)
            if(l.Releasing && Horizontal(l.At - real).Length() > 3 && CloneOf(who) != null) { (done ??= new()).Add(who); continue; }
            // really moving themselves (a pair following you): their own walk and turn - only the spot is nudged
            l.RealDelta = Horizontal(real - l.LastReal);
            if(l.RealDelta.Length() > 0.6f) l.RealDelta = Vector3.Zero;   // (a jump in what the server says: not a step)
            l.RealStep = l.RealDelta.Length();
            var reallyMoving = !l.UsePosition && !IsPair(who) && l.RealStep / dt > 0.3f;
            l.LastReal = real;
            if(l.Releasing && l.Hidden) { obj->EnableDraw(); l.Hidden = false; }
            if(l.Releasing || (!l.UsePosition && Vector3.Distance(l.At, real) > 60)) {
                l.At = Vector3.Lerp(l.At, real, 1 - MathF.Exp(-dt * 5));
                l.Moved = Vector3.Zero;
                // (turning back to how they faced, as they go back - a pair turns themselves)
                if(!IsPair(who)) { l.Facing = TurnToward(l.Facing, l.StartRotation, 6f * dt); obj->SetRotation(l.Facing); }
                if(Vector3.Distance(l.At, real) < 0.05f || (!l.UsePosition && Vector3.Distance(l.At, real) > 60)) {
                    if(l.UsePosition) obj->SetPosition(l.Origin.X, l.Origin.Y, l.Origin.Z);
                    obj->SetDrawOffset(0, 0, 0);
                    character->Timeline.BaseOverride = 0;
                    character->Timeline.TimelineSequencer.SetSlotSpeed((uint)l.SpeedSlot, 1f);
                    UnlockAnim(character, l);
                    if(!IsPair(who)) obj->SetRotation(l.StartRotation);   // (another player too: back as they really face)
                    (done ??= new()).Add(who);
                    continue;
                }
            }
            // you on a mount: an NPC (or its copy) is gone till you get off; another player's hand is let go of
            // (a pair rides along themselves)
            if(!l.Releasing && !IsPair(who) && SelfRiding()) {
                if(obj->ObjectKind == ObjectKind.Pc) {
                    for(var i = 0; i < hands.Length; i++) if(hands[i] is { } h && h.Actor == who) h.Releasing = true;
                    l.Releasing = true;
                    CloneSay($"on a mount - letting go of player object {obj->ObjectIndex}");
                    continue;
                }
                // (kept by you meanwhile, so they're there when you get off)
                if(Objects.LocalPlayer is { } rider) {
                    var yawRide = Quaternion.CreateFromAxisAngle(Vector3.UnitY, rider.Rotation);
                    l.At = rider.Position + Vector3.Transform(Vector3.UnitX, yawRide) * l.Side * l.Apart;
                    l.Facing = rider.Rotation;
                }
                l.Riding = true;
                if(!l.Hidden) { obj->DisableDraw(); l.Hidden = true; }
                continue;
            }
            if(l.Hidden) { obj->EnableDraw(); l.Hidden = false; }
            if(l.Riding) {
                // off the mount: down beside you
                l.Riding = false;
                if(Objects.LocalPlayer is { } off) {
                    var yawOff = Quaternion.CreateFromAxisAngle(Vector3.UnitY, off.Rotation);
                    l.At = off.Position + Vector3.Transform(Vector3.UnitX, yawOff) * l.Side * l.Apart;
                }
                l.Anim = 0;
                character->Timeline.BaseOverride = 0;
            }
            // (a pair walking with you for real is still all faked on your screen, like an NPC: placed beside you,
            // your walk / turn / jump borrowed - only their real spot underneath follows yours)
            PlaceLed(who, obj, l, real, dt);
            // jumping with you: taking off, in the air, landing
            if(!l.Releasing) {
                if(selfJumping) { if(l.JumpPhase is 0 or 3) { l.JumpPhase = 1; l.JumpTime = 0; } }
                else if(l.JumpPhase is 1 or 2) { l.JumpPhase = 3; l.JumpTime = 0; }
            } else l.JumpPhase = 0;
            l.JumpTime += dt;
            if(l.JumpPhase == 1 && l.JumpTime > 0.25f) l.JumpPhase = 2;
            if(l.JumpPhase == 3 && l.JumpTime > 0.45f) { l.JumpPhase = 0; l.MovingFor = l.StillFor = 0; }
            if(l.JumpPhase != 0) {
                var jump = l.JumpPhase == 1 ? JumpStart : l.JumpPhase == 2 ? JumpFalling : JumpLanding;
                if(l.Anim != jump) {
                    LockAnim(character, l);
                    character->Timeline.BaseOverride = jump;
                    if(obj->ObjectKind == ObjectKind.Pc) character->Timeline.TimelineSequencer.PlayTimeline(jump);
                    l.Anim = jump;
                    character->Timeline.TimelineSequencer.SetSlotSpeed((uint)l.SpeedSlot, 1f);
                }
                obj->SetRotation(l.Facing);
                continue;
            }
            if(reallyMoving) {
                if(l.Anim != 0) { character->Timeline.BaseOverride = 0; l.Anim = 0; character->Timeline.TimelineSequencer.SetSlotSpeed((uint)l.SpeedSlot, 1f); }
                UnlockAnim(character, l);
                continue;
            }
            // walking or not (with a little patience, so it doesn't flicker), and which way against their facing
            var speed = l.Moved.Length();
            if(speed > 0.35f) { l.MovingFor += dt; l.StillFor = 0; } else if(speed < 0.15f) { l.StillFor += dt; l.MovingFor = 0; }
            var walkingNow = l.Anim != 0 ? l.StillFor < 0.2f : l.MovingFor > 0.08f;
            ushort anim = 0;
            if(walkingNow) {
                var facing = Quaternion.CreateFromAxisAngle(Vector3.UnitY, l.Facing);
                // which way: the way you're going (theirs wobbles while they catch up to your side), against their facing
                var going = selfVelocity.LengthSquared() > 0.04f ? selfVelocity : l.Moved;
                var local = Vector3.Transform(going, Quaternion.Inverse(facing));   // +Z ahead, +X their left
                l.Local = local;
                // which way: forward / back or sideways - switching only when the other clearly wins (no flicker)
                var sideways = l.Anim is WalkLeft or WalkRight or RunLeft or RunRight
                    ? MathF.Abs(local.Z) < MathF.Abs(local.X) * 1.3f
                    : MathF.Abs(local.X) > MathF.Abs(local.Z) * 1.3f;
                // walking or running (sprinting too) by how fast; backwards there's only the walk (as for you)
                var running = selfRunning && !l.NoRun;
                var wanted = sideways ? (local.X >= 0 ? (running ? RunLeft : WalkLeft) : (running ? RunRight : WalkRight))
                    : local.Z >= 0 ? (running ? RunForward : WalkForward) : WalkBack;
                anim = speed > 0.15f || l.Anim == 0 ? wanted : l.Anim;
                // (moving as the one leading does: their own animation - whatever the game plays for them)
                if(l.MimicAnim != 0) anim = l.MimicAnim;
            }
            // in the water with you: they swim as you do (your own swimming animation); standing, held by the hand: the
            // idle, if they were doing something else (an emote, a pose, work)
            if(!l.Locked) l.OwnIdle = StandingIdle(character);
            var swimming = !l.Releasing ? SelfSwim() : (ushort)0;
            if(swimming != 0) anim = swimming;
            // you turning on the spot: they turn with you, the same way (not slid round)
            else if(!walkingNow && !l.Releasing && SelfTurning() is var turning && turning != 0) anim = turning;
            // a pair's copy, standing: what the real one (hidden) is doing - their idle pose, an emote - played on it
            var mirrored = false;
            if(anim == 0 && !walkingNow && !l.Releasing && CloneOf(who) is { Pair: true, Swapped: true, Original: not 0 } mirrorOf && OriginalAlive(mirrorOf)) {
                var realOne = (CharacterStruct*)mirrorOf.Original;
                var baseNow = realOne->Timeline.TimelineSequencer.GetSlotTimeline(0);
                // (a walk / run / turn / jump there is them moving - or it's stale: hidden, their animation may stop where
                // it was - standing with you, it's the idle)
                anim = baseNow != 0 && !MovementTimeline(baseNow) ? baseNow : Idle;
                // (the plain idle where they stood in their idle pose before: still that pose - theirs just wasn't
                // started again)
                if(anim == Idle && mirrorOf.StandingBase != 0 && !mirrorOf.Silenced && realOne->Mode == CharacterModes.Normal) anim = mirrorOf.StandingBase;
                mirrored = true;
                // (their other layers - an upper-body emote, say - started on the copy as they start)
                for(uint layer = 1; layer < 14; layer++) {
                    var t = realOne->Timeline.TimelineSequencer.GetSlotTimeline(layer);
                    if(t == l.MirrorLayers[layer]) continue;
                    l.MirrorLayers[layer] = t;
                    if(t != 0) character->Timeline.TimelineSequencer.PlayTimeline(t);
                }
            } else Array.Clear(l.MirrorLayers);
            if(mirrored) { }
            else if(anim == 0 && !l.Releasing && !l.OwnIdle && obj->ObjectKind != ObjectKind.Pc) anim = Idle;   // (NPCs: a player keeps their own animation)
            // moving: their own animation (a pose, an emote) set aside - the game's animation lock, so the walk replaces it
            // instead of being blended into it; standing: back to their own
            var wasLocked = l.Locked;
            if(anim != 0) LockAnim(character, l); else UnlockAnim(character, l);
            if(anim != l.Anim) {
                character->Timeline.BaseOverride = anim;
                // (a player's base animation isn't picked up again on its own - it only changed after a jump: so the
                // new one is started once, now)
                if(anim != 0 && obj->ObjectKind == ObjectKind.Pc) character->Timeline.TimelineSequencer.PlayTimeline(anim);
                l.Anim = anim;
                l.RunMissingFor = 0;
            } else if(anim != 0 && !wasLocked && l.Locked && obj->ObjectKind == ObjectKind.Pc)
                character->Timeline.TimelineSequencer.PlayTimeline(anim);
            // a run that doesn't play (their model hasn't got one): walk instead, quicker
            if(anim is RunForward or RunLeft or RunRight) {
                // (in whichever slot it went to - the animation lock doesn't use the usual one)
                // (players always have one)
                if(obj->ObjectKind != ObjectKind.Pc && SlotOf(character, anim) < 0) {
                    l.RunMissingFor += dt;
                    if(l.RunMissingFor > 0.6f) l.NoRun = true;
                } else l.RunMissingFor = 0;
            }
            // the legs as quick as you're going (sprinting: quicker than a run; a walk standing in for a run: much quicker)
            var yourSpeed = selfVelocity.Length();
            var natural = anim is RunForward or RunLeft or RunRight ? 6f : 2.4f;
            var pace = mirrored || (anim == l.MimicAnim && anim != 0) || anim == 0 || anim == Idle || anim == swimming || anim == lastTurn ? 1f : Math.Clamp(yourSpeed / natural, 0.6f, l.NoRun ? 3f : 1.6f);
            var slot = anim == 0 ? 0 : SlotOf(character, anim);
            character->Timeline.TimelineSequencer.SetSlotSpeed((uint)Math.Max(slot, 0), pace);
            l.SpeedSlot = Math.Max(slot, 0);
            obj->SetRotation(l.Facing);
        }
        if(done != null)
            foreach(var who in done) {
                led.Remove(who);
                if(CloneOf(who) is { Original: not 0 } c) ForgetClone(c);   // (one from a teleport stays, standing)
            }
    }

    /// <summary>Draws them at their led spot: by a drawing offset (turned the way it shows up), or - if that does nothing
    /// for them - by moving them on your screen.</summary>
    /// <summary>Swimming, the game draws you lower than where you are (in the water to your shoulders) - but not the ones
    /// you lead (it doesn't know they're swimming): they're lowered so their shoulders are where yours are.</summary>
    private unsafe float SwimDropFor(nint who) {
        if(SelfSwim() == 0 || Objects.LocalPlayer is not { } self) return 0;
        var me = (GameObjectStruct*)self.Address;
        if(me->DrawObject == null) return 0;
        var myDrop = me->DrawObject->Object.Position.Y - me->Position.Y;
        if(myDrop > -0.005f || myDrop < -3) return 0;
        if(!ShoulderNow(self.Address, 0, out var myShoulder, out _, out _) || !ShoulderNow(who, 0, out var theirShoulder, out _, out _) ||
            !Root(self.Address, out var myRoot, out _, out _) || !Root(who, out var theirRoot, out _, out _)) return myDrop;
        // the water comes to a swimmer's shoulders: theirs go where yours are (they're put at your height, so a taller
        // one sinks by the difference too)
        var mine = myShoulder.Y - myRoot.Y;
        var theirs = theirShoulder.Y - theirRoot.Y;
        if(mine < 0.2f || theirs < 0.2f) return myDrop;
        return Math.Clamp(myDrop + mine - theirs, -2f, 0.5f);
    }

    private unsafe void PlaceLed(nint who, GameObjectStruct* obj, LedOne l, Vector3 real, float dt) {
        l.SwimDrop += ((l.Releasing ? 0 : SwimDropFor(who)) - l.SwimDrop) * (1 - MathF.Exp(-dt * 4));
        if(MathF.Abs(l.SwimDrop) < 0.002f) l.SwimDrop = 0;
        if(l.UsePosition) {
            obj->SetDrawOffset(0, l.SwimDrop + (l.SwimDrop != 0 ? 0 : l.Lift), 0);
            obj->SetPosition(l.At.X, l.At.Y, l.At.Z);
            return;
        }
        // where last frame's offset put them: learn which way an offset comes out (and whether it does anything)
        if(Root(who, out var drawnAt, out _, out _)) {
            var shown = Horizontal(drawnAt - real);
            var written = Horizontal(l.Written);
            if(written.Length() > 0.1f) {
                if(l.RealStep > 0.02f) {
                    // (their real spot moving under it: what's drawn and what's real don't line up this frame - nothing learned)
                } else if(shown.Length() < written.Length() * 0.2f) {
                    l.NoShowFor += dt;
                    // (a player: their position is the server's - never moved instead)
                    if(l.NoShowFor > 0.4f && obj->ObjectKind != ObjectKind.Pc) { l.UsePosition = true; PlaceLed(who, obj, l, real, dt); return; }
                } else if(l.Mode == 0) {
                    l.NoShowFor = 0;
                    var angle = WrapAngle(MathF.Atan2(shown.X, shown.Z) - MathF.Atan2(written.X, written.Z));
                    l.MapAngle = l.MapKnown ? l.MapAngle + WrapAngle(angle - l.MapAngle) * 0.3f : angle;
                    l.MapKnown = true;
                    // which it is: plain world directions, or turned with their facing (then it's followed exactly as
                    // they turn, not learned behind it)
                    if(l.Mode == 0) {
                        var vote = MathF.Abs(angle) < 0.35f ? 1 : MathF.Abs(WrapAngle(angle - l.WrittenFacing)) < 0.35f ? 2 : 0;
                        if(vote != 0 && ++l.ModeVotes >= 3) l.Mode = vote;
                    }
                }
            }
        }
        // (what's written now is drawn next frame - by then they've moved on (a pair really walking with you) and so
        // have you: aimed where both will be, or they jitter by a frame's step)
        var wanted = (l.At + selfStep) - (real + l.RealDelta);
        var turnBack = l.Mode == 1 ? 0 : l.Mode == 2 ? l.Facing : l.MapAngle;
        var write = Vector3.Transform(Horizontal(wanted), Quaternion.CreateFromAxisAngle(Vector3.UnitY, -turnBack));
        l.WrittenFacing = l.Facing;
        write.Y = wanted.Y + l.SwimDrop;
        obj->SetDrawOffset(write.X, write.Y, write.Z);
        l.Written = write;
    }

    private static float WrapAngle(float a) {
        // (no loops: a huge number (a pair's bad data) can't be brought in by subtracting turns - it would never end)
        if(!float.IsFinite(a)) return 0;
        return MathF.IEEERemainder(a, 2 * MathF.PI);
    }

    /// <summary>Debug (with the hand debug on): what each led one is doing.</summary>
    private unsafe void DrawLeadDebug() {
        if(!config.HandDebug) return;
        var draw = Dalamud.Bindings.ImGui.ImGui.GetForegroundDrawList();
        if(cloneNote.Length > 0 || npcClones.Count > 0 || travelling.Count > 0) {
            var vp = Dalamud.Bindings.ImGui.ImGui.GetMainViewport();
            draw.AddText(vp.Pos + new Vector2(20, vp.Size.Y * 0.35f), 0xFF66FFFF,
                $"NPC copies: {npcClones.Count} live, {cloneIndices.Count} made, {travelling.Count} travelling | last: {cloneNote}");
        }
        foreach(var (who, l) in led) {
            if(!GameGui.WorldToScreen(l.At + Vector3.UnitY * 2.1f, out var at)) continue;
            var name = l.Anim switch { WalkForward => "walk", WalkBack => "walk back", WalkLeft => "walk left", WalkRight => "walk right",
                RunForward => "run", RunLeft => "run left", RunRight => "run right", JumpStart => "jump", JumpFalling => "air", JumpLanding => "land", 0 => "idle", _ => l.Anim.ToString() };
            var text = $"{name} | ahead {l.Local.Z:0.0} left {l.Local.X:0.0} | facing {l.Facing * 180 / MathF.PI:0} you {(Objects.LocalPlayer?.Rotation ?? 0) * 180 / MathF.PI:0} | {(l.UsePosition ? "moved" : $"offset m{l.Mode}")}{(l.NoRun ? " | no run: quick walk" : "")} | playing {Playing((CharacterStruct*)who)}";
            draw.AddText(at, 0xFF66FFFF, text);
        }
    }

    private static unsafe string Playing(CharacterStruct* character) {
        var list = new List<string>();
        for(uint i = 0; i < 14; i++) { var t = character->Timeline.TimelineSequencer.GetSlotTimeline(i); if(t != 0) list.Add($"{i}:{t}"); }
        return string.Join(" ", list);
    }

    /// <summary>Which way your model is drawn facing (the game turns it from your facing in a diagonal strafe).</summary>
    private unsafe float SelfDrawnYaw(float fallback) {
        if(Objects.LocalPlayer is not { } me) return fallback;
        var obj = (GameObjectStruct*)me.Address;
        if(obj->DrawObject == null) return fallback;
        var ahead = Vector3.Transform(Vector3.UnitZ, obj->DrawObject->Object.Rotation);
        return ahead.X * ahead.X + ahead.Z * ahead.Z > 1e-4f ? MathF.Atan2(ahead.X, ahead.Z) : fallback;
    }

    /// <summary>Your own movement animation now (a walk, run, strafe - 0: standing, or something else).</summary>
    private unsafe ushort SelfMoveTimeline() {
        if(Objects.LocalPlayer is not { } me) return 0;
        var t = ((CharacterStruct*)me.Address)->Timeline.TimelineSequencer.GetSlotTimeline(0);
        return t != 0 && MovementTimeline(t) && !TimelineKey(t).Contains("jump", StringComparison.OrdinalIgnoreCase) ? t : (ushort)0;
    }

    /// <summary>A walk, run, turn, jump or swim (moving about - not an idle, pose or emote).</summary>
    private bool MovementTimeline(ushort timeline) {
        if(timeline is >= WalkForward and <= 40) return true;   // (the basic walk / run / jump ones)
        var key = TimelineKey(timeline);
        return key.Contains("walk", StringComparison.OrdinalIgnoreCase) || key.Contains("run", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("turn", StringComparison.OrdinalIgnoreCase) || key.Contains("jump", StringComparison.OrdinalIgnoreCase) ||
            key.Contains("move", StringComparison.OrdinalIgnoreCase) || key.Contains("swim", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The animation slot playing that timeline (-1: none).</summary>
    private static unsafe int SlotOf(CharacterStruct* character, ushort timeline) {
        for(uint i = 0; i < 14; i++) if(character->Timeline.TimelineSequencer.GetSlotTimeline(i) == timeline) return (int)i;
        return -1;
    }

    private static unsafe void LockAnim(CharacterStruct* character, LedOne l) {
        if(l.Locked) return;
        l.WasMode = character->Mode;
        l.WasParam = character->ModeParam;
        if(l.WasMode is not (CharacterModes.Normal or CharacterModes.EmoteLoop or CharacterModes.InPositionLoop or CharacterModes.AnimLock)) return;
        character->SetMode(CharacterModes.AnimLock, 0);
        l.Locked = true;
    }

    private static unsafe void UnlockAnim(CharacterStruct* character, LedOne l) {
        if(!l.Locked) return;
        l.Locked = false;
        character->Timeline.BaseOverride = 0;
        if(character->Mode == CharacterModes.AnimLock) character->SetMode(l.WasMode, l.WasParam);
    }

    private void StopLead() {
        foreach(var (who, st) in idled) { try { EndHeldIdle(who, st); } catch { } }
        idled.Clear();
        foreach(var l in led.Values) l.Releasing = true;
        for(var i = 0; i < 200 && led.Count > 0; i++) StepLed(1f);
        travelling.Clear();
        while(npcClones.Count > 0) ForgetClone(npcClones[^1], true);
        foreach(var index in new List<ushort>(cloneIndices)) DeleteCloneIndex(index);
    }

    // ---------------------------------------------------------------- NPC copies (kept in view out of range)

    // An NPC you lead off is only drawn while you're near where it really is (the game drops it further away). So a
    // copy made on your side (its look as the game has it - vanilla, nothing to sync) takes over while you lead it:
    // the real one is hidden where it stands, the copy walks with you, and letting go puts the real one back.
    private sealed class NpcClone {
        public nint Original, Clone;
        public ushort Index;
        public uint EntityId, BaseId, Territory;
        public float Waited;
        public bool Drawn, Swapped;
        public NpcLook Look = new();
        public int Redraws;
        public Travel? Arriving;             // made after a teleport: coming in beside you, to be taken by the hand again
        public bool MadeInWater;             // made while you were swimming (diving / surfacing are teleports): the game keeps it a swimmer
        public bool Pair;                    // a copy of a synced player (their mods on it; the real one walks along hidden)
        public float Lift;                   // (a pair: how high the real one is drawn above where it stands - heels)
        public nint WatchedDraw;             // (a pair: the real one's draw object - a new one is Mare / Penumbra redrawing them)
        public NpcLook? WatchedLook;         // (their outfit / body as last carried over)
        public string WatchedScale = string.Empty;   // (their Customize+ profile as last carried over)
        public float ChangedFor = -1;        // (something of theirs changed this long ago: carried over once it's settled)
        public float LookCheck;
        public int RedrawStage;              // (the copy being drawn again: 1 = hidden this frame, drawn the next)
        public bool Shrunk;                  // (a pair's real one: shrunk to nothing at the copy's head - RealScale to put back)
        public float RealScale = 1f;
        public Vector3 HideWritten;          // (the drawing offset last written for it)
        public float HideAngle;              // (which way an offset comes out for it, learned)
        public bool HideAngleKnown;
        public int HideMode, HideVote, HideVotes;
        public Vector3 HideLastHead;         // (the copy's head last frame - aimed where it'll be)
        public float RealSpeed;              // (how fast the hidden real one goes)
        public bool Silenced;                // (their walk swapped for the idle while they move - no footsteps from them)
        public ushort StandingBase;          // (their standing animation - idle pose - from before: started again after)
        public readonly LedOne Silence = new();
        public Vector3 HideLastReal;
    }

    /// <summary>An NPC's look, as the game has it (enough to make it again anywhere).</summary>
    private sealed class NpcLook {
        public int ModelChara, ModelSkeleton;
        public CustomizeData Customize;
        public readonly EquipmentModelId[] Equipment = new EquipmentModelId[10];
        public readonly WeaponModelId[] Weapons = new WeaponModelId[2];
    }

    /// <summary>A copy you were holding by the hand through a teleport: made again on the other side.</summary>
    private sealed class Travel {
        public NpcLook Look = new();
        public int HandSide, HandZone;
        public float Side, Apart;
        public float Settled;
        public float SettleTime = 1f;   // (out of the water: made again at once)
    }
    private readonly List<Travel> travelling = new();
    private bool wasSwimming;

    private static unsafe NpcLook LookOf(CharacterStruct* source) {
        var look = new NpcLook {
            ModelChara = source->ModelContainer.ModelCharaId, ModelSkeleton = source->ModelContainer.ModelSkeletonId,
            Customize = source->DrawData.CustomizeData,
        };
        for(var slot = 0; slot < 10; slot++) look.Equipment[slot] = source->DrawData.Equipment((DrawDataContainer.EquipmentSlot)slot);
        for(var slot = 0; slot < 2; slot++) look.Weapons[slot] = source->DrawData.Weapon((DrawDataContainer.WeaponSlot)slot).ModelId;
        return look;
    }

    /// <summary>The copy's look (body and gear) is the NPC's.</summary>
    private static unsafe bool LooksRight(CharacterStruct* clone, NpcLook look) {
        var wanted = look.Customize;
        var a = (byte*)&wanted;
        var b = (byte*)&clone->DrawData.CustomizeData;
        for(var i = 0; i < sizeof(CustomizeData); i++) if(a[i] != b[i]) return false;
        for(var slot = 0; slot < 10; slot++) {
            var w = look.Equipment[slot];
            var pa = (byte*)&w;
            var pb = (byte*)Unsafe.AsPointer(ref clone->DrawData.Equipment((DrawDataContainer.EquipmentSlot)slot));
            for(var i = 0; i < sizeof(EquipmentModelId); i++) if(pa[i] != pb[i]) return false;
        }
        return clone->ModelContainer.ModelCharaId == look.ModelChara;
    }

    /// <summary>Puts a look on a copy (before it's first drawn).</summary>
    private static unsafe void ApplyLook(CharacterStruct* clone, NpcLook look) {
        clone->ModelContainer.ModelCharaId = look.ModelChara;
        clone->ModelContainer.ModelSkeletonId = look.ModelSkeleton;
        clone->DrawData.CustomizeData = look.Customize;
        for(var slot = 0; slot < 10; slot++) clone->DrawData.Equipment((DrawDataContainer.EquipmentSlot)slot) = look.Equipment[slot];
        for(var slot = 0; slot < 2; slot++) clone->DrawData.Weapon((DrawDataContainer.WeaponSlot)slot).ModelId = look.Weapons[slot];
    }

    private static bool BetweenAreas =>
        Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.BetweenAreas] ||
        Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.BetweenAreas51];
    private readonly List<NpcClone> npcClones = new();
    private readonly HashSet<ushort> cloneIndices = new();   // every copy made (so none is ever left behind)
    private readonly HashSet<nint> cloneTried = new();       // NPCs a copy was tried for while held (not again till let go)
    private string cloneNote = string.Empty;                 // (debug: what the copies last did)

    private void CloneSay(string note) {
        cloneNote = note;
        Log.Warning($"[NPC copy] {note}");
    }

    private unsafe void StartClone(nint original, bool pair = false) {
        if(original == testClone && original != 0) return;   // (your test copy: no copy of a copy)
        foreach(var c in npcClones) if(c.Original == original) return;
        if(!cloneTried.Add(original)) return;
        var com = ClientObjectManager.Instance();
        if(com == null) { CloneSay("no client object manager"); return; }
        var index = com->CreateBattleCharacter();
        if(index == 0xFFFFFFFF) { CloneSay("no free slot for a copy"); return; }
        cloneIndices.Add((ushort)index);
        var clone = com->GetObjectByIndex((ushort)index);
        if(clone == null) { CloneSay($"copy #{index} made but not found"); DeleteCloneIndex((ushort)index); return; }
        var source = (CharacterStruct*)original;
        clone->CharacterSetup.CopyFromCharacter(source, CharacterSetupContainer.CopyFlags.Position | CharacterSetupContainer.CopyFlags.Name);
        // the look, as the game has it for the NPC (its model, body, gear, weapons) - set before it's first drawn
        var look = LookOf(source);
        ApplyLook(clone, look);
        var from = (GameObjectStruct*)original;
        var copy = (GameObjectStruct*)clone;
        copy->SetPosition(from->Position.X, from->Position.Y, from->Position.Z);
        copy->SetRotation(from->Rotation);
        var made = new NpcClone { Original = original, Clone = (nint)clone, Index = (ushort)index,
            EntityId = from->EntityId, BaseId = from->BaseId, Territory = Client.TerritoryType, Look = look, Pair = pair };
        if(pair) {
            // their mods (Penumbra - Mare's for them too) and their outfit (Glamourer): the copy is linked to them
            LinkCopy(copy->ObjectIndex, from->ObjectIndex);
            // how high they're drawn above where they stand (heels): the copy goes as high
            if(from->DrawObject != null && SelfSwim() == 0) made.Lift = Math.Clamp(from->DrawObject->Object.Position.Y - from->Position.Y, -0.1f, 0.6f);
        }
        npcClones.Add(made);
        CloneSay($"copy #{index} made (object {copy->ObjectIndex}, model {source->ModelContainer.ModelCharaId}, race {source->DrawData.CustomizeData.Race}{(pair ? $", a pair - lifted {made.Lift:0.00}" : "")})");
    }

    // (objects of ours taken away: not at once from the UI - queued, and taken away in the bone update once every plugin's
    // done with this frame - see OnRender)
    private readonly System.Collections.Concurrent.ConcurrentQueue<ushort> objectsToDelete = new();
    private volatile bool objectsGoing;

    private unsafe void DeleteCloneIndex(ushort index) {
        cloneIndices.Remove(index);
        if(objectsGoing || renderHook == null || !renderHook.IsEnabled) { DeleteObjectNow(index); return; }
        objectsToDelete.Enqueue(index);
    }

    private unsafe void DeleteQueuedObjects() {
        while(objectsToDelete.TryDequeue(out var index)) DeleteObjectNow(index);
    }

    private static unsafe void DeleteObjectNow(ushort index) {
        var com = ClientObjectManager.Instance();
        if(com != null && com->GetObjectByIndex(index) != null) com->DeleteObjectByIndex(index, 0);
    }

    private unsafe bool CloneAlive(NpcClone c) {
        var com = ClientObjectManager.Instance();
        if(com == null) return false;
        var now = (nint)com->GetObjectByIndex(c.Index);
        if(now != c.Clone && now != 0 && c.Clone != 0) { CloneSay($"copy #{c.Index} moved in memory - following it"); c.Clone = now; }
        return now != 0;
    }

    /// <summary>The real NPC is still there (the same one - not something else in its place).</summary>
    private unsafe bool OriginalAlive(NpcClone c) {
        foreach(var obj in Objects)
            if(obj.Address == c.Original) {
                var o = (GameObjectStruct*)c.Original;
                return o->EntityId == c.EntityId && o->BaseId == c.BaseId;
            }
        return false;
    }

    private NpcClone? CloneOf(nint actor) {
        foreach(var c in npcClones) if(c.Clone == actor) return c;
        return null;
    }

    /// <summary>A real NPC hidden while its copy walks with you (not to be grabbed: the copy is).</summary>
    private bool HiddenForClone(nint actor) {
        foreach(var c in npcClones) if(c.Swapped && c.Original == actor) return true;
        return false;
    }

    /// <summary>Every frame: copies being made take over once they're drawn; copies gone are cleaned up.</summary>
    private unsafe void UpdateClones(float dt) {
        var between = BetweenAreas;
        if(between) hadSelfAt = false;   // (no step across the teleport)
        // out of the water: a copy made while you were in it (diving and surfacing are teleports - it's made again there)
        // stays a swimmer as far as the game's concerned (kept down at the water, even on land) - so it's made once more,
        // on land, the way it's made after a teleport
        var swimNow = !between && Objects.LocalPlayer != null && SelfSwim() != 0;
        if(wasSwimming && !swimNow && !between)
            for(var i = npcClones.Count - 1; i >= 0; i--) {
                var c = npcClones[i];
                if(!c.MadeInWater || !c.Swapped || !CloneAlive(c) || !HeldByMe(c.Clone, out var side, out var zone)) continue;
                var trip = new Travel { Look = c.Look, HandSide = side, HandZone = zone, Side = 1, Apart = 0.7f, SettleTime = 0.05f };
                if(led.TryGetValue(c.Clone, out var going)) { trip.Side = going.Side; trip.Apart = going.Apart; }
                travelling.Add(trip);
                CloneSay($"copy #{c.Index} was made in the water - out of it, made again on land");
                ForgetClone(c, true);
            }
        if(!between) wasSwimming = swimNow;
        for(var i = npcClones.Count - 1; i >= 0; i--) {
            if(i >= npcClones.Count) continue;
            var c = npcClones[i];
            var alive = CloneAlive(c);
            var leaving = between || !alive || c.Territory != Client.TerritoryType;
            // teleporting (or changing zone) with it by the hand: it comes along - made again on the other side
            if(leaving && c.Swapped && config.NpcsThroughTeleports && HeldByMe(c.Clone, out var holdSide, out var holdZone)) {
                var trip = new Travel { Look = c.Look, HandSide = holdSide, HandZone = holdZone, Side = 1, Apart = 0.7f };
                if(led.TryGetValue(c.Clone, out var going)) { trip.Side = going.Side; trip.Apart = going.Apart; }
                travelling.Add(trip);
                CloneSay($"copy #{c.Index} comes along through the teleport");
                ForgetClone(c, true);
                continue;
            }
            if(!alive) { CloneSay($"copy #{c.Index} gone"); ForgetClone(c, true); continue; }
            if(leaving) { CloneSay("zone changed"); ForgetClone(c, true); continue; }
            if(c.Swapped) {
                if(c.Pair) KeepPairCopy(c, dt);   // (targets go to the real one; their changes - Mare - onto the copy)
                // one from a teleport, let go of: it stays - till you leave it far behind
                if(c.Original == 0 && !led.ContainsKey(c.Clone) && Objects.LocalPlayer is { } me &&
                    Vector3.Distance(me.Position, ((GameObjectStruct*)c.Clone)->Position) > 80) { CloneSay($"copy #{c.Index} left behind"); ForgetClone(c, true); }
                continue;
            }
            if(c.Arriving != null) { Arrive(c, dt); continue; }
            // still being made: the real one is led meanwhile (and the copy kept on it, so there's only one to see)
            if(!led.TryGetValue(c.Original, out var l) || l.Releasing) { CloneSay("let go before the copy was ready"); ForgetClone(c); continue; }
            if(!OriginalAlive(c)) { CloneSay("the NPC went before the copy was ready"); ForgetClone(c); continue; }
            var clone = (GameObjectStruct*)c.Clone;
            clone->SetPosition(l.At.X, l.At.Y, l.At.Z);
            clone->SetRotation(l.Facing);
            if(!c.Drawn) { clone->EnableDraw(); c.Drawn = true; continue; }
            c.Waited += dt;
            var pose = Pose(c.Clone, out _);
            if(clone->DrawObject == null || pose == null || pose->ModelInSync == 0 || c.Waited < 0.3f) {
                if(c.Waited > 5) {
                    CloneSay($"copy #{c.Index} never got drawn (draw object {(clone->DrawObject == null ? "none" : "ok")}, skeleton {(pose == null ? "none" : "ok")}) - leading the real one");
                    ForgetClone(c);
                }
                continue;
            }
            CloneSay($"copy #{c.Index} took over");
            SwapToClone(c, l);
        }
        // through the teleport: once you're there (and settled a moment), it's made again beside you
        for(var i = travelling.Count - 1; i >= 0; i--) {
            var trip = travelling[i];
            if(between || Objects.LocalPlayer == null) { trip.Settled = 0; continue; }
            trip.Settled += dt;
            if(trip.Settled < trip.SettleTime) continue;
            travelling.RemoveAt(i);
            MakeArriving(trip);
        }
    }

    /// <summary>Your hand (not letting go) holding this one's hand: which of yours, and which of theirs.</summary>
    private bool HeldByMe(nint actor, out int side, out int zone) {
        foreach(var h in hands)
            if(h is { Releasing: false } && h.Actor == actor && ZoneDef.All[h.Zone].Kind == ZoneKind.Hand) { side = h.Side; zone = h.Zone; return true; }
        side = zone = -1;
        return false;
    }

    private static unsafe Vector3 BesideMe(Travel trip) {
        var me = Objects.LocalPlayer!;
        var yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, me.Rotation);
        return me.Position + Vector3.Transform(Vector3.UnitX, yaw) * trip.Side * trip.Apart;
    }

    private unsafe void MakeArriving(Travel trip) {
        var com = ClientObjectManager.Instance();
        if(com == null) return;
        var index = com->CreateBattleCharacter();
        if(index == 0xFFFFFFFF) { CloneSay("no free slot for the copy after the teleport"); return; }
        cloneIndices.Add((ushort)index);
        var clone = com->GetObjectByIndex((ushort)index);
        if(clone == null) { DeleteCloneIndex((ushort)index); return; }
        // set up by the game as a copy of someone here (what makes it drawable at all), then given the NPC's look.
        // Someone: an NPC if there's one about - Penumbra / Glamourer treat a copy as the one it was copied from, so a
        // copy of you would get your mods and outfit put back on; only with no NPC about is it you (and Penumbra's link
        // to you undone)
        var source = SetupSource(out var fromYou);
        clone->CharacterSetup.CopyFromCharacter(source, CharacterSetupContainer.CopyFlags.Position);
        ApplyLook(clone, trip.Look);
        Unparent(((GameObjectStruct*)clone)->ObjectIndex);   // (else Glamourer puts the one it was copied from's look back on it)
        var spot = BesideMe(trip);
        var copy = (GameObjectStruct*)clone;
        copy->SetPosition(spot.X, spot.Y, spot.Z);
        copy->SetRotation(Objects.LocalPlayer!.Rotation);
        npcClones.Add(new NpcClone { Clone = (nint)clone, Index = (ushort)index, Territory = Client.TerritoryType, Look = trip.Look, Arriving = trip, MadeInWater = SelfSwim() != 0 });
        CloneSay($"copy #{index} made again after the teleport (set up from {(fromYou ? "you" : "an NPC here")})");
    }

    /// <summary>Someone to set a copy up from: the nearest NPC (not one of our copies), else you.</summary>
    private unsafe CharacterStruct* SetupSource(out bool you) {
        var me = Objects.LocalPlayer!;
        nint best = 0;
        var bestDistance = float.MaxValue;
        foreach(var obj in Objects) {
            if(obj is not Dalamud.Game.ClientState.Objects.Types.ICharacter || obj.Address == me.Address || CloneOf(obj.Address) != null) continue;
            var kind = ((GameObjectStruct*)obj.Address)->ObjectKind;
            if(kind is not (ObjectKind.EventNpc or ObjectKind.BattleNpc) || obj.ObjectIndex is >= 200 and < 250) continue;
            // a drawn human (a monster or the like sets the copy up as something that can't wear the NPC's look)
            var character = (CharacterStruct*)obj.Address;
            if(character->ModelContainer.ModelCharaId != 0 || character->GameObject.DrawObject == null) continue;
            var distance = Vector3.Distance(obj.Position, me.Position);
            if(distance < bestDistance) { bestDistance = distance; best = obj.Address; }
        }
        you = best == 0;
        return (CharacterStruct*)(you ? me.Address : best);
    }

    /// <summary>Penumbra: this copy isn't a copy of you (no mods / outfit of yours on it).</summary>
    private void Unparent(int objectIndex) {
        foreach(var label in new[] { "Penumbra.SetCutsceneParentIndex.V5", "Penumbra.SetCutsceneParentIndex" })
            try {
                var result = Interface.GetIpcSubscriber<int, int, int>(label).InvokeFunc(objectIndex, -1);
                CloneSay($"Penumbra link to you undone for copy (object {objectIndex}): {result}");
                return;
            } catch(Exception) { }
        CloneSay("couldn't undo Penumbra's link to you (Penumbra missing?)");
    }

    /// <summary>A copy made after a teleport: beside you till it's drawn, then your hand takes its hand again.</summary>
    private unsafe void Arrive(NpcClone c, float dt) {
        var trip = c.Arriving!;
        if(Objects.LocalPlayer is not { } me) return;
        var clone = (GameObjectStruct*)c.Clone;
        var spot = BesideMe(trip);
        clone->SetPosition(spot.X, spot.Y, spot.Z);
        clone->SetRotation(me.Rotation);
        // (the look again right before it's first drawn - the game's setup may have put yours back on it)
        if(!c.Drawn) { ApplyLook((CharacterStruct*)c.Clone, c.Look); clone->EnableDraw(); c.Drawn = true; return; }
        c.Waited += dt;
        var pose = Pose(c.Clone, out _);
        if(clone->DrawObject == null || pose == null || pose->ModelInSync == 0 || c.Waited < 0.3f) {
            if(c.Waited > 5) { CloneSay($"copy #{c.Index} never got drawn after the teleport"); ForgetClone(c, true); }
            return;
        }
        // drawn: but the game's setup (done a little later than asked) can have put the look of the one it was set
        // up from back on - then the NPC's look again, and drawn again (a few tries)
        var character = (CharacterStruct*)c.Clone;
        var body = c.Look.Equipment[1];
        CloneSay($"copy #{c.Index} drawn: race {character->DrawData.CustomizeData.Race} (wanted {c.Look.Customize.Race}), " +
            $"body gear {*(uint*)Unsafe.AsPointer(ref character->DrawData.Equipment(DrawDataContainer.EquipmentSlot.Body)):X8} (wanted {*(uint*)&body:X8})");
        if(!LooksRight(character, c.Look) && c.Redraws < 4) {
            c.Redraws++;
            ApplyLook(character, c.Look);
            clone->DisableDraw();
            c.Drawn = false;
            c.Waited = 0;
            CloneSay($"copy #{c.Index} had the wrong look - drawing it again (try {c.Redraws})");
            return;
        }
        for(var slot = 0; slot < 10; slot++) {
            var wanted = c.Look.Equipment[slot];
            character->DrawData.LoadEquipment((DrawDataContainer.EquipmentSlot)slot, &wanted, true);
        }
        c.Arriving = null;
        c.Swapped = true;
        led[c.Clone] = new LedOne {
            Side = trip.Side, Apart = trip.Apart, UsePosition = true,
            At = spot, LastReal = spot, Origin = spot, StartRotation = me.Rotation, Facing = me.Rotation,
        };
        // your hand takes its hand again (unless that hand's busy with something else now: then it just stands there)
        if(hands[trip.HandSide] is null or { Releasing: true }) {
            var hold = new HandHold {
                Side = trip.HandSide, Actor = c.Clone, Zone = trip.HandZone, HasTarget = true, Size = 1,
                SurfaceWorld = spot + Vector3.UnitY, OutwardWorld = Vector3.UnitZ, UpWorld = Vector3.UnitY,
            };
            hands[trip.HandSide] = hold;
            StartGrip(hold, hold.SurfaceWorld);
        }
        CloneSay($"copy #{c.Index} is here - holding hands again");
    }

    private unsafe void SwapToClone(NpcClone c, LedOne l) {
        var original = (GameObjectStruct*)c.Original;
        var originalCharacter = (CharacterStruct*)c.Original;
        if(c.Pair) {
            // a player: their real position is the server's (never moved) - just hidden; their body (Customize+) on the copy
            // (their body - Customize+: not copied by us; Customize+ gives the copy theirs itself, through the Penumbra link
            // - copying it ourselves put a wrong profile on it, and took theirs off the real one after)
            UnlockAnim(originalCharacter, l);
            originalCharacter->Timeline.BaseOverride = 0;
            originalCharacter->Timeline.TimelineSequencer.SetSlotSpeed((uint)l.SpeedSlot, 1f);
            original->SetDrawOffset(0, 0, 0);
            HideReal(c);
            NamePlates.RequestRedraw();
            l.Anim = 0; l.SpeedSlot = 0; l.Locked = false;
            l.UsePosition = true;
            l.Origin = original->Position;
            l.Lift = c.Lift;
            led.Remove(c.Original);
            led[c.Clone] = l;
            Retarget(c.Original, c.Clone);
            c.Swapped = true;
            return;
        }
        // the real one: back where it really stands, as it was - and hidden
        UnlockAnim(originalCharacter, l);
        originalCharacter->Timeline.BaseOverride = 0;
        originalCharacter->Timeline.TimelineSequencer.SetSlotSpeed((uint)l.SpeedSlot, 1f);
        original->SetDrawOffset(0, 0, 0);
        original->SetPosition(l.Origin.X, l.Origin.Y, l.Origin.Z);
        original->SetRotation(l.StartRotation);
        original->DisableDraw();
        // the copy takes over, where the real one was being drawn
        l.Anim = 0;
        l.SpeedSlot = 0;
        l.Locked = false;
        l.UsePosition = true;
        led.Remove(c.Original);
        led[c.Clone] = l;
        Retarget(c.Original, c.Clone);
        c.Swapped = true;
    }

    /// <summary>Hands on one character moved onto another (the NPC and its copy): the spot found again on the new one.</summary>
    private void Retarget(nint from, nint to) {
        CarryRetarget(from, to);
        foreach(var h in hands)
            if(h != null && h.Actor == from) {
                h.Actor = to;
                h.ClickedVertex = -1;
                h.ClickedCloud = null;
                h.Anchor = h.Near = null;
                h.AnchorCloud = null;
                h.AnchorSign = h.NearSign = null;
                h.Preset = null;
                h.PresetVertex = -2;
            }
        if(partners.Remove(from, out var set)) partners[to] = set;
        // (your leashes on them too - the copy's on the leash now, or the real one again)
        foreach(var line in leashLines) if(line.Actor == from) line.Actor = to;
    }

    /// <summary>A copy goes: nothing may keep pointing at it; the real one shows again (if it's still there).</summary>
    private unsafe void ForgetClone(NpcClone c, bool dropHands = false) {
        npcClones.Remove(c);
        var originalAlive = c.Original != 0 && OriginalAlive(c);
        if(originalAlive && !dropHands) Retarget(c.Clone, c.Original);
        else {
            for(var i = 0; i < hands.Length; i++) if(hands[i]?.Actor == c.Clone) hands[i] = null;
            partners.Remove(c.Clone);
        }
        led.Remove(c.Clone);
        handBodies.Remove(c.Clone);
        skins.TryRemove(c.Clone, out _);
        deltaActors = Array.FindAll(deltaActors, a => a != c.Clone);
        DeleteCloneIndex(c.Index);
        if(c.Pair && originalAlive && c.Swapped) { ShowReal(c); NamePlates.RequestRedraw(); }
        else if(originalAlive && c.Swapped) ((GameObjectStruct*)c.Original)->EnableDraw();
        if(c.Pair) bodyScales.Remove(c.Original);
    }

    // ---------------------------------------------------------------- being led (a pair holds your hand and walks off)

    private nint followingLeader;
    private DateTime followAskedAt;
    private readonly Dictionary<string, Vector3> leadFrom = new();

    /// <summary>Every frame (UI thread): a pair holding your hand walks off - your game follows them (/follow).</summary>
    private unsafe void UpdateBeingLed() {
        var self = Objects.LocalPlayer;
        // (walking with them by the game's movement input instead: no /follow)
        if(self == null || !config.FollowWhenLed || Client.IsGPosing || NoFollowHere || VanillaFollowOn || (config.WalkWithPair && walkHook != null)) { leadFrom.Clear(); followingLeader = 0; if(self != null && (!config.WalkWithPair || walkHook == null)) PutTargetBack(); return; }
        var stillHeld = false;
        foreach(var (uid, remote) in remotes) {
            if(remote.Owner == 0) { leadFrom.Remove(uid); continue; }
            var holdsMine = false;
            foreach(var h in remote.Hands)
                if(h is { Releasing: false } && ZoneDef.All[h.Zone].Kind == ZoneKind.Hand && h.Actor == self.Address) holdsMine = true;
            if(!holdsMine || !WalkAgreed(remote)) { leadFrom.Remove(uid); continue; }   // (only one you accepted - like walking with them)
            stillHeld = true;
            var leader = (GameObjectStruct*)remote.Owner;
            var leaderAt = (Vector3)leader->Position;
            if(!leadFrom.TryGetValue(uid, out var from)) { leadFrom[uid] = leaderAt; continue; }
            // they walked off (a metre or more): follow them - once (it lasts till you move yourself)
            if(Vector3.Distance(leaderAt, from) > 1f && followingLeader != remote.Owner && (DateTime.UtcNow - followAskedAt).TotalSeconds > 3) {
                // (/follow follows the target: theirs for a moment - yours back after, unless you've picked another since)
                if(gameFollowTargetBack == null) gameFollowTargetBack = (Targets.Target, remote.Owner, DateTime.UtcNow);
                foreach(var obj in Objects)
                    if(obj.Address == remote.Owner) { Targets.Target = obj; break; }
                GameCommand("/follow");
                followingLeader = remote.Owner;
                followAskedAt = DateTime.UtcNow;
            }
        }
        if(!stillHeld) followingLeader = 0;
        PutTargetBack();
    }

    /// <summary>Runs a game text command (as if typed in the chat box).</summary>
    private static unsafe void GameCommand(string command) {
        var ui = UIModule.Instance();
        if(ui == null) return;
        var text = Utf8String.FromString(command);
        ui->ProcessChatBoxEntry(text);
        text->Dtor(true);
    }
}
