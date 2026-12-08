using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;

namespace GrabbySlappy;

// "Grab with hands": your own character reaches out and grabs the part with a hand - the arm bends to put the palm
// just off the surface, facing it, and the fingers curl. Out of reach, the normal mouse grab is used instead.
// Everything is done on your own bones after the game has posed you, like the jiggles.
public sealed partial class Plugin {
    private sealed class HandHold {
        public DateTime SlidAt;              // (dragged over the skin: when it last landed again - at most ~12 a second)
        public DateTime PlacedAt = DateTime.UtcNow;   // (when it took hold: the one placed last is the undress key's)
        public int Side;                    // 0 = left hand, 1 = right hand
        public nint Actor;                  // whose part
        public int Zone;
        public Vector3 SurfaceWorld, OutwardWorld, UpWorld;   // the part's spot, facing and its body's up
        public bool HasChain;                       // the penis: where the hand holds it on the shaft (world) and the body's size
        public Vector3 ChainBase, ChainTip;
        public float GripT = 0.279f, StartT;        // how far along the shaft the hand is (0 base .. 1 tip) - stroking moves it
        public Vector3 BendWorld, StartBend;        // how far the hand has pulled the shaft sideways (world)
        public bool GripFromRender;                 // the shaft's grip point / direction below come from the bone update
        public Vector3 GripPointWorld, ShaftDirWorld;
        public Vector3 RestDirWorld;                // the shaft's direction unbent (strokes are measured along it)
        public float ShaftScale = 1f;               // its bones' scale x the body's scale (Customize+, height): the tube grows with it
        public float ShaftLength = 0.15f;
        public Vector3 LastBend;                    // the bend last frame (the tip lags behind changes - its wiggle)
        public float Size = 1f;
        public bool HasTarget;
        public float Weight;                // 0..1: blends in when grabbing, out when letting go
        public bool Releasing;
        public bool Test;                   // held from the Tuning window, not the mouse
        public readonly float[] CurlGoal = { float.NaN, float.NaN, float.NaN, float.NaN, float.NaN };   // (where each finger was last worked out to touch)
        public readonly float[] Curl = new float[5];   // (the four fingers, then the thumb)   // each finger's smoothed curl (0 = the example pose, 1 = wrapped in)
        public int ChainIndex = -1;         // penis: the chain the hand is on
        public bool Away;                   // out of reach for now (let go; takes hold again when back in reach)
        public float FarFor;                // how long it's been out of reach (s)
        public Vector3 KeptOffset, KeptTurn;   // the part's pull while away, to put back
        public float KeptBulge;
        public int ClickedVertex = -1;      // the skin point clicked: the hand lands there (breasts / butt)
        public Vector3 SpotLag, FacingFrom;  // moving to a new spot: what's left of the way from the old one (fading)
        public float FacingBlend = 1;
        public Vector3 SpotLagSpeed;          // (the glide's own speed - it carries on from one landing to the next)
        public Vector3 SmoothFace, SmoothFingers;   // the hand's turn as eased (zero: not yet)
        public float GripGoal = float.NaN;  // the penis: where along it the hand is sliding to (middle-drag)
        public SkinCloud? ClickedCloud;
        public Vector3 Pole;                // which way the elbow bends (eased)
        public Vector3 ChestPole;           // the same, against your upper body at rest (steady elbows: kept there as you lean / turn)
        public float Roll;                  // the forearm's roll last frame (keeps it from flipping sides)
        public int GripThumb;               // the penis grip: the thumb toward its tip (+1) or its base (-1); 0 not yet chosen
        public float GripAround;            // the penis grip: where round the shaft the hand is (radians, in its frame) - eased
        public bool GripAroundKnown;
        public DateTime? GripWrongSince;    // the penis grip: since when the thumb's end has been the wrong one for the hand's side
        public DateTime GripFlipAt;         // the penis grip: when it last turned over to the other end (eased from what it was)
        public Vector3 GripFlipPalm, GripFlipFingers, GripLastPalm, GripLastFingers;
        public bool GripFlipping, GripHasLast;
        public DateTime GripAt;
        public bool HasRoll;
        public float ElbowTwist;
        public bool OwnBody;                // resting on its owner's own body (then its own arm's skin isn't what it touches)            // the wheel: the elbow turned round (degrees) - to correct the arm
        public Quaternion Shoulder = Quaternion.Identity;   // the collarbone's turn toward the reach (eased)
        public int[]? Anchor, Near;         // breasts / butt: the skin points the hand landed on / the skin round them
        public SkinCloud? AnchorCloud;
        public float[]? AnchorSign, NearSign;   // each one's facing sign (out of the body), from the skin round it
        public float AnchorWheel = float.NaN;   // the butt: the wheel's slide when anchored (changed: land again)
        public Vector3 IntendedPalm;        // where the bone update put the palm (world), before Customize+ & co
        public float Wheel = float.NaN;     // a paired player's hand: their wheel (the hand distance); NaN = yours
        public Vector3? ClickedRest;        // a paired player's hand: the spot they clicked (rest pose, the part's model space)
        public TouchPreset? Preset;         // resting on the skin: the hand shape for that area (from the example poses)
        public int PresetSide, PresetVertex = -2;
        public (string Joint, Quaternion K)[]? MeetShape;   // holding hands one of the further ways (/slappy cpose): its fingers
        public bool MeetOnBody;             // ...an arm round them: the hand on their body (round behind them is where it belongs)
        public bool MeetLead;               // holding hands: this hand leads (the example's smaller character), else it follows (the taller one)
        public bool Leash;                  // the hand holds a leash on them (/slappy leash: Leash.cs) - a fist, no reaching
        public bool Partner;                // an arm moved because someone holds its hand (not its owner's own grab)
        public Matrix4x4 WantedHand;        // the hand as posed last frame (before Customize+'s turns were cancelled), model space
        public bool HasWantedHand;
        public int PresetApproach = -1;
        public bool Slap;                   // a slap: in fast, the hit at the end of the swing, straight back out
        public bool SlapHit;
        public float SlapT;                 // (how far into the slap: the wind-up, then the swing)
        public Action? SlapImpact;          // (the slap itself - the part's jolt, the ring - when the hand gets there)
        public int SlapId;                  // (a slap by hand: which one - sent to pairs, who play it too; 0: not a slap)
        public bool SlapGroup;              // (one of a group slap's two hands)
        public nint Slapper;                // (a pair's slap: whose hand it is - its side of the penis is theirs)
        public bool Loose;                  // an ear / the tail: GripPointWorld / ShaftDirWorld are where the hand holds it (not the penis's chain)
        public float Distance(Settings config) => HandDistanceLocked ? LockedHandDistance : float.IsNaN(Wheel) ? config.HandDistance : Wheel;
    }

    /// <summary>What a hand did last frame, for the debug overlay (world space).</summary>
    private struct HandDebug {
        public bool Valid;
        public Vector3 Shoulder, Elbow, Wrist, Target, Surface, PalmCentre, PalmNormal;
        public float Reach, Distance;
        public bool InReach;
        public bool Tube;                           // the penis: the tube the fingers wrap
        public Vector3 TubeAt, TubeDir;
        public float TubeRadius;
        public string TubeNote;
        public string SkinInfo;
        public Vector3[]? HandPoints, ContactPoints;
        public Vector3[]? DrawnHand;                // the hand's skin points as posed by us and drawn (Customize+ too), world
    }

    // the tube the hand wraps (self model space), set for the hand being posed
    private bool tubeOn;
    private Vector3 tubeAt, tubeDir;
    private float tubeRadius, fingerThickness;

    /// <summary>How far a point is from the tube's middle line.</summary>
    private float TubeDistance(Vector3 point) {
        var off = point - tubeAt;
        return (off - tubeDir * Vector3.Dot(off, tubeDir)).Length();
    }

    /// <summary>Wraps a finger joint round the tube: curls it until what hangs off it touches the surface, and opens it
    /// if it would go in. <paramref name="ends"/>: the points further along that finger (next joint, fingertip).</summary>
    private unsafe void WrapJoint(Body body, hkaPose* pose, int index, Vector3 at, Vector3 hinge, Vector3[] ends, HashSet<int> touched) {
        if((!tubeOn && !contactOn) || ends.Length == 0 || hinge.LengthSquared() < 1e-10f) return;
        // a finger only bends one way: round the hand's own hinge line (across the knuckles), never sideways
        var axis = Vector3.Normalize(hinge);
        // how far outside the surface (the real skin, else the tube) a point is, past a finger's thickness
        float Gap(Vector3 p) => contactOn ? SkinGap(p) - fingerThickness : TubeDistance(p) - tubeRadius - fingerThickness;
        // the knuckle itself is in (hand pressed too far in): nothing sensible to do - keep the grip
        if(Gap(at) < -fingerThickness) return;
        bool Clear(float degrees) {
            var turn = Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180);
            foreach(var end in ends) if(Gap(at + Vector3.Transform(end - at, turn)) < 0) return false;
            return true;
        }
        var most = contactOn ? 80f : 60f;
        var angle = 0f;
        if(!Clear(0)) {
            // into it: open until it's out (a little at most - past that, leave the grip as it is)
            if(!Clear(-35)) angle = 0;
            else {
                float inside = 0, outside = -35;
                for(var i = 0; i < 7; i++) { var mid = (inside + outside) / 2; if(Clear(mid)) outside = mid; else inside = mid; }
                angle = outside;
            }
        } else if(Clear(most)) angle = contactOn ? 0 : most;   // nothing to touch within a sensible bend: the skin - keep the pose
        else {
            // off it: curl in as far as it stays clear (it touches just past that)
            float clear = 0, blocked = most;
            for(var i = 0; i < 7; i++) { var mid = (clear + blocked) / 2; if(Clear(mid)) clear = mid; else blocked = mid; }
            angle = clear;
        }
        if(angle != 0) RotateSubtree(body, pose, index, at, Quaternion.CreateFromAxisAngle(axis, angle * MathF.PI / 180), touched);
    }

    private readonly HandHold?[] hands = new HandHold?[2];
    private readonly HandDebug[] handDebug = new HandDebug[2];
    private float lastDt;
    private static readonly string[] Fingers = { "hito", "naka", "kusu", "ko" };
    private static readonly string[] SideName = { "l", "r" };

    /// <summary>You - or in GPose, your GPose copy.</summary>
    private static IGameObject? SelfActor() {
        var self = Objects.LocalPlayer;
        if(self == null || !Client.IsGPosing) return self;
        foreach(var obj in Objects)
            if(obj.ObjectIndex >= 200 && obj is ICharacter && obj.Name.TextValue == self.Name.TextValue) return obj;
        return null;
    }

    private readonly Dictionary<nint, Body> handBodies = new();

    /// <summary>The record of what was written to a character's arms (yours, or a paired player's).</summary>
    private Body HandBody(nint actor) {
        if(!handBodies.TryGetValue(actor, out var body)) {
            if(handBodies.Count > 32) handBodies.Clear();
            handBodies[actor] = body = new Body { Actor = actor };
        }
        return body;
    }

    // the hand distance: closer (-) or further (+) than the example pose, metres
    internal const float HandCloser = -0.02f, HandFurther = 0.04f;   // 0 = just touching the skin
    // (for now: the hand distance fixed at +0.1 cm - no wheel, no slider - to see how it does with just that)
    internal const bool HandDistanceLocked = false;   // (a dev setting now: the slider in the dev / tuning windows - no wheel for it)
    internal const float LockedHandDistance = 0.001f;

    private bool AnyHand => hands[0] != null || hands[1] != null;

    // ---------------------------------------------------------------- starting / stopping (UI thread)

    /// <summary>The same spot on the other side: the skin point of the same part on the other side nearest the clicked
    /// one mirrored left / right (in the rest pose, where the body is symmetric). -1 if none.</summary>
    private static int MirroredVertex(SkinCloud cloud, int clicked, bool upDown = false) {
        var v = cloud.Vertices[clicked];
        var otherSide = v.PartBone.EndsWith("_l", StringComparison.Ordinal) ? "_r" : v.PartBone.EndsWith("_r", StringComparison.Ordinal) ? "_l" : null;
        if(otherSide == null) return -1;
        var mirrored = new Vector3(-v.Rest.X, v.Rest.Y, v.Rest.Z);
        if(upDown) {
            // up / down mirrored too: as far below the part's middle as this is above it (and the other way round)
            var middle = 0f;
            var count = 0;
            foreach(var u in cloud.Vertices) if(u.Kind == v.Kind && u.PartBone == v.PartBone) { middle += u.Rest.Y; count++; }
            if(count > 0) mirrored.Y = 2 * (middle / count) - v.Rest.Y;
        }
        var best = -1;
        var bestDistance = float.MaxValue;
        foreach(var u in cloud.Vertices) {
            if(u.Kind != v.Kind || !u.PartBone.EndsWith(otherSide, StringComparison.Ordinal)) continue;
            var d = Vector3.DistanceSquared(u.Rest, mirrored);
            if(d < bestDistance) { bestDistance = d; best = u.Index; }
        }
        return best;
    }

    /// <summary>A grab in hand mode: your nearest hand (both with the group key) takes it, if they reach.
    /// False = out of reach: use the normal mouse grab.</summary>
    private string handsMissWhy = string.Empty;   // (the last time a hand didn't reach: why - for the log)

    private bool TryStartHands(Target first, Target? second, int? onlySide = null, int clicked = -1, float reachFactor = 1f) {
        var self = SelfActor();
        if(self == null) return false;
        var pick = new List<Target> { first };
        if(second is { } s) pick.Add(s);
        foreach(var t in pick) if(!HandsGrab(ZoneDef.All[t.Zone])) return false;
        // which hand: on yourself the same side (left hand on your left breast); on someone else the other way round
        // (your right hand on their left); the belly / penis: the hand on that side of you
        var sides = new int[pick.Count];
        for(var i = 0; i < pick.Count; i++) sides[i] = HandFor(self.Address, pick[i]);
        if(pick[0].Actor == self.Address) {
            // yourself: a left cheek / breast always the left hand, a right one the right hand; the penis: the button's hand
            for(var i = 0; i < pick.Count; i++) {
                var bone = ZoneDef.All[pick[i].Zone].Bone;
                if(bone.EndsWith("_l", StringComparison.Ordinal)) sides[i] = 0;
                else if(bone.EndsWith("_r", StringComparison.Ordinal)) sides[i] = 1;
                else if(onlySide is { } chosen && pick.Count == 1) sides[i] = chosen;
            }
        } else {
            // someone else: your closest hand (both: whichever way round reaches less)
            var body = BodyFor(self.Address);
            if(Root(self.Address, out var at, out var turn, out var scale) &&
                ModelPoint(self.Address, body, "j_ude_a_l", out var shoulderL) && ModelPoint(self.Address, body, "j_ude_a_r", out var shoulderR)) {
                Vector3 l = at + Vector3.Transform(shoulderL * scale, turn), r = at + Vector3.Transform(shoulderR * scale, turn);
                if(pick.Count == 1) sides[0] = Vector3.Distance(l, pick[0].Centre) <= Vector3.Distance(r, pick[0].Centre) ? 0 : 1;
                else {
                    var straight = Vector3.Distance(l, pick[0].Centre) + Vector3.Distance(r, pick[1].Centre);
                    var crossed = Vector3.Distance(r, pick[0].Centre) + Vector3.Distance(l, pick[1].Centre);
                    sides[0] = straight <= crossed ? 0 : 1;
                    sides[1] = 1 - sides[0];
                }
            }
        }
        // one part: the button decides - left click your left hand, right click your right hand (any part, anyone)
        if(pick.Count == 1 && onlySide is { } button) sides[0] = button;
        // your own arm: only the other hand can hold it (left arm: your right hand; right arm: your left)
        if(pick.Count == 1 && pick[0].Zone == ZoneDef.SkinZone && pick[0].Actor == self.Address && clicked >= 0 &&
            skins.TryGetValue(self.Address, out var ownSkin) && ownSkin.Done && clicked < ownSkin.Vertices.Count &&
            ArmSide(ownSkin.Vertices[clicked].PartBone) is var armSide and >= 0) sides[0] = 1 - armSide;
        if(pick.Count == 2 && sides[0] == sides[1]) sides[1] = 1 - sides[0];
        // holding one of their hands and taking the other: your free hand takes it (whichever button) - both hands,
        // face to face once you move
        if(pick.Count == 1 && ZoneDef.All[pick[0].Zone].Kind == ZoneKind.Hand && pick[0].Actor != self.Address)
            for(var other = 0; other < 2; other++)
                if(hands[other] is { Releasing: false } held && held.Actor == pick[0].Actor && ZoneDef.All[held.Zone].Kind == ZoneKind.Hand &&
                   held.Zone != pick[0].Zone) { sides[0] = 1 - other; break; }
        // an ear / the tail: the hand takes the bit of it nearest its shoulder (your own tail: near the base)
        var looseAt = new float[pick.Count];
        for(var i = 0; i < pick.Count; i++) {
            looseAt[i] = float.NaN;
            var zoneDef = ZoneDef.All[pick[i].Zone];
            if(zoneDef.Kind is not (ZoneKind.Ears or ZoneKind.Tail)) continue;
            var handBody = HandBody(self.Address);
            if(!ModelPoint(self.Address, handBody, $"j_ude_a_{SideName[sides[i]]}", out var shoulderModel) ||
                !Root(self.Address, out var selfAt, out var selfTurn, out var selfScale)) continue;
            var shoulderWorld = selfAt + Vector3.Transform(shoulderModel * selfScale, selfTurn);
            // (the circle you took, else the bit nearest the shoulder)
            var nearT = pick[i].Along;
            if(float.IsNaN(nearT)) nearT = LooseNearest(pick[i].Actor, zoneDef, shoulderWorld, out var nt, out _) ? nt : 0.5f;
            if(LoosePointWorld(pick[i].Actor, zoneDef, nearT, out var nearAt, out var lineLength)) {
                looseAt[i] = nearT;
                // it comes to meet the hand (it bends toward it) - so a bit out of reach is fine: as far as that bit of it can swing
                HandReaches(self.Address, sides[i], nearAt, out var looseReach, out var looseDistance);
                var fits = looseReach > 0 && looseDistance <= looseReach + 0.06f + lineLength * nearT * 0.8f;
                if(looseSaid.Add($"hand {zoneDef.Name} {fits}"))
                    Log.Warning($"[zones] {zoneDef.Name}: hand {(fits ? "reaches" : "doesn't reach")} it ({looseDistance:0.00} of {looseReach:0.00} - at {nearT:0.00} along)");
                if(!fits) return false;
            }
        }
        for(var i = 0; i < pick.Count; i++) {
            var outward = Vector3.Normalize(Vector3.Transform(pick[i].Outward, pick[i].RootRotation));
            // (holding hands: they meet halfway - checked as you go, like any hold)
            if(!float.IsNaN(looseAt[i])) continue;   // (checked above)
            if(ZoneDef.All[pick[i].Zone].Kind == ZoneKind.Hand) continue;
            var aimAt = pick[i].Centre + outward * (0.03f + (HandDistanceLocked ? LockedHandDistance : config.HandDistance));
            var reaches = HandReaches(self.Address, sides[i], aimAt, out var armReach, out var armDistance);
            // (why not, for the log: how far the shoulder is from it, the arm's reach, how much higher / lower it is)
            handsMissWhy = $"{(sides[i] == 0 ? "left" : "right")} hand {armDistance:0.00} m from it, reaches {armReach * GrabStretch + 0.06f:0.00}, it's {aimAt.Y - ActorAt(self.Address).Y:0.00} m up from your feet";
            if(!reaches) return false;
            // (walking over to it: not at the very edge of reach - that much closer first)
            if(reachFactor < 1f && armDistance > (armReach + 0.06f) * reachFactor) return false;
        }
        for(var i = 0; i < pick.Count; i++) {
            var outward = Vector3.Normalize(Vector3.Transform(pick[i].Outward, pick[i].RootRotation));
            // hand lock: the hand moves on - the part it held (if another) springs back
            if(hands[sides[i]] is { } before && (before.Actor != pick[i].Actor || before.Zone != pick[i].Zone)) LetPartGo(before);
            hands[sides[i]] = new HandHold {
                Side = sides[i], Actor = pick[i].Actor, Zone = pick[i].Zone,
                SurfaceWorld = pick[i].Centre, OutwardWorld = outward, HasTarget = true,
                UpWorld = Vector3.Normalize(Vector3.Transform(pick[i].BodyUp, pick[i].RootRotation)),
                Weight = hands[sides[i]]?.Weight ?? 0, Size = pick[i].Size,
            };
            StartGrip(hands[sides[i]]!, pick[i].Centre);
            if(!float.IsNaN(looseAt[i])) {
                hands[sides[i]]!.GripT = looseAt[i];
                LooseGripFromPose(hands[sides[i]]!);
            }
            // clicked on the skin: the hand goes to that very spot (the penis: that far along it); the group grab's other
            // hand to the same spot mirrored on the other side
            if(clicked >= 0 && skins.TryGetValue(pick[i].Actor, out var clickedCloud) && clickedCloud.Done && clicked < clickedCloud.Vertices.Count) {
                var spot = i == 0 ? clicked : MirroredVertex(clickedCloud, clicked);
                if(spot >= 0) {
                    var hold = hands[sides[i]]!;
                    hold.ClickedVertex = spot;
                    hold.ClickedCloud = clickedCloud;
                    var v = clickedCloud.Vertices[spot];
                    if(v.Kind == ZoneKind.Penis && !float.IsNaN(v.T)) hold.GripT = Math.Clamp(v.T, GripMin, GripMax);
                }
            }
        }
        return true;
    }

    private static int HandFor(nint self, Target t) {
        var bone = ZoneDef.All[t.Zone].Bone;
        var partSide = bone.EndsWith("_l", StringComparison.Ordinal) ? 0 : bone.EndsWith("_r", StringComparison.Ordinal) ? 1 : -1;
        if(partSide >= 0) return t.Actor == self ? partSide : 1 - partSide;
        if(ZoneDef.All[t.Zone].Kind == ZoneKind.Penis) return 1;   // the penis: right hand (like the animation the grip came from)
        return ToSelfModel(self, t.Centre, out var local) && local.X < 0 ? 1 : 0;
    }

    /// <summary>Any hand holding this part - yours or a paired player's.</summary>
    private HandHold? AnyHandOn(nint actor, int zone) {
        if(HandOn(actor, zone) is { } mine) return mine;
        foreach(var remote in remotes.Values)
            foreach(var hold in remote.Hands)
                if(hold != null && !hold.Releasing && !hold.Away && hold.Actor == actor && hold.Zone == zone) return hold;
        return null;
    }

    /// <summary>The hand holding this part of this character, if one of yours is.</summary>
    /// <summary>The hand on it - that side's hand first when both are (the mouse button's: left click your left hand,
    /// right click your right), else whichever is.</summary>
    private HandHold? HandOn(nint actor, int zone, int preferSide) {
        if(preferSide is 0 or 1 && hands[preferSide] is { Releasing: false, Away: false } preferred && preferred.Actor == actor && preferred.Zone == zone)
            return preferred;
        return HandOn(actor, zone);
    }
    private HandHold? HandOn(nint actor, int zone) {
        foreach(var hold in hands) if(hold != null && !hold.Releasing && !hold.Away && hold.Actor == actor && hold.Zone == zone) return hold;
        return null;
    }

    /// <summary>Moving the mouse while a hand holds the penis: along the shaft strokes (the hand slides), across it
    /// pulls the shaft with the hand.</summary>
    private void DragGrip(HandHold hold, Target t, Vector2 mouse, Vector2 startMouse) {
        const float step = 0.02f;
        var at3 = hold.GripPointWorld;
        if(!GameGui.WorldToScreen(at3, out var at) ||
            !GameGui.WorldToScreen(at3 + Vector3.UnitX * step, out var x) ||
            !GameGui.WorldToScreen(at3 + Vector3.UnitY * step, out var y) ||
            !GameGui.WorldToScreen(at3 + Vector3.UnitZ * step, out var z)) return;
        var move = GrabRules.ScreenToWorldMove((x - at) / step, (y - at) / step, (z - at) / step, mouse - startMouse);
        // measured against the shaft unbent - against the bent one, bending would change what counts as a stroke (and shake)
        var dir = hold.RestDirWorld.LengthSquared() > 0 ? Vector3.Normalize(hold.RestDirWorld) :
            hold.ShaftDirWorld.LengthSquared() > 0 ? Vector3.Normalize(hold.ShaftDirWorld) : Vector3.UnitZ;
        var along = Vector3.Dot(move, dir);
        hold.GripT = Math.Clamp(hold.StartT + along / MathF.Max(hold.ShaftLength, 0.02f), GripMin, GripMax);
        // across it: the shaft bends like a normal grab (its own spring) - the hand just rides it
        var spring = SpringFor(BodyFor(t.Actor), t.Zone);
        spring.Held = true;
        var (offset, turn) = GrabRules.GrabTargets(spring.Zone, ToModel(move - dir * along, t), t.Outward, t.SpinAxis, t.Size, Strength * config.PullLimit);
        spring.BendDir = t.Outward;
        spring.BendUp = t.BodyUp;
        GrabRules.ClampBend(ref turn, t.Outward, t.BodyUp);
        spring.OffsetTarget = offset;
        spring.TurnTarget = turn;
    }

    /// <summary>Lets go of the hands held by the mouse (test holds stay; locked hands stay unless <paramref name="locked"/>).</summary>
    private void ReleaseHands(bool tests = false, bool locked = false) {
        if(handLock && !locked) return;
        foreach(var hold in hands)
            if(hold != null && (tests || !hold.Test)) hold.Releasing = true;
    }

    /// <summary>Out of reach: the part springs back, its pull kept to put back.</summary>
    private void LetPartGoForNow(HandHold hold) {
        if(!bodies.TryGetValue(hold.Actor, out var body) || body.Springs[hold.Zone] is not { } spring) return;
        hold.KeptOffset = spring.OffsetTarget;
        hold.KeptTurn = spring.TurnTarget;
        hold.KeptBulge = spring.BulgeTarget;
        spring.Held = false;
        spring.OffsetTarget = spring.TurnTarget = Vector3.Zero;
        spring.BulgeTarget = 0;
    }

    /// <summary>Back in reach: the part is held and pulled again as it was.</summary>
    private void TakePartAgain(HandHold hold) {
        var spring = SpringFor(BodyFor(hold.Actor), hold.Zone);
        spring.Held = true;
        spring.OffsetTarget = hold.KeptOffset;
        spring.TurnTarget = hold.KeptTurn;
        spring.BulgeTarget = hold.KeptBulge;
    }

    /// <summary>The part a hand held springs back (its pull let go).</summary>
    private void LetPartGo(HandHold hold) {
        if(!bodies.TryGetValue(hold.Actor, out var body) || body.Springs[hold.Zone] is not { } spring) return;
        spring.Held = false;
        spring.OffsetTarget = spring.TurnTarget = Vector3.Zero;
        spring.BulgeTarget = 0;
    }

    // ---------------------------------------------------------------- up / down mirror (group grabs)

    internal bool upDownMirror;      // group grabs: the other part mirrored up / down too (one up, the other down)
    private bool mirrorKeyWasDown;

    private void UpdateUpDownMirror() {
        var down = config.UpDownMirrorKey != 0 && CapturingKey == 0 && ComboDown(config.UpDownMirrorKey);
        var pressed = down && !mirrorKeyWasDown;
        mirrorKeyWasDown = down;
        if(pressed) upDownMirror = !upDownMirror;
        if(!upDownMirror) return;
        var text = $"Group grab: up / down mirrored ({ComboLabel(config.UpDownMirrorKey)} to switch back)";
        var at = ImGuiHelpers.MainViewport.Pos + new Vector2(20, 80) * ImGuiHelpers.GlobalScale;
        ImGui.GetForegroundDrawList().AddText(at, ImGui.GetColorU32(new Vector4(0.6f, 0.85f, 1f, 1f)), text);
    }

    // ---------------------------------------------------------------- hand lock

    internal bool handLock;          // your hands stay where they hold, mouse or not, until the key is pressed again
    private bool lockKeyWasDown;

    /// <summary>The hand lock key: on (the hands holding now stay), or off again (they let go, the parts spring back).</summary>
    private void UpdateHandLock() {
        var down = config.HandLockKey != 0 && CapturingKey == 0 && ComboDown(config.HandLockKey);
        var pressed = down && !lockKeyWasDown;
        lockKeyWasDown = down;
        // never in combat / switched off: let go
        if(handLock && (!config.Enabled || Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat])) Unlock();
        if(!pressed) return;
        // (switched off by its key: the locked grabs let go - hand holding and leashes stay (the let go key / /slappy stop
        // ends those))
        if(handLock) UnlockGrabs();
        else handLock = true;
    }

    private void UnlockGrabs() {
        handLock = false;
        foreach(var hold in hands) {
            if(hold is not { Test: false } || ZoneDef.All[hold.Zone].Kind == ZoneKind.Hand) continue;
            LetPartGo(hold);
            hold.Releasing = true;
        }
        if(press is { Hands: true }) press = null;
    }

    private void Unlock() {
        handLock = false;
        foreach(var hold in hands) if(hold is { Test: false }) LetPartGo(hold);
        ReleaseHands(locked: true);
        if(press is { Hands: true }) press = null;
    }

    private void DrawLockNote() {
        if(!handLock) return;
        var text = $"Hands locked ({ComboLabel(config.HandLockKey)} to let go)";
        var at = ImGuiHelpers.MainViewport.Pos + new Vector2(20, 60) * ImGuiHelpers.GlobalScale;
        ImGui.GetForegroundDrawList().AddText(at, ImGui.GetColorU32(new Vector4(1f, 0.6f, 0.85f, 1f)), text);
    }

    internal static string KeyLabel(VirtualKey key) {
        switch(key) {
            case 0: return "not set";
            case VirtualKey.MENU: return "Alt";
            case VirtualKey.CONTROL: return "Ctrl";
            case VirtualKey.SHIFT: return "Shift";
            case VirtualKey.SPACE: return "Space";
            case VirtualKey.RETURN: return "Enter";
            case VirtualKey.BACK: return "Backspace";
            case VirtualKey.TAB: return "Tab";
            case VirtualKey.ESCAPE: return "Esc";
            case VirtualKey.CAPITAL: return "Caps Lock";
            case VirtualKey.PRIOR: return "Page Up";
            case VirtualKey.NEXT: return "Page Down";
            case VirtualKey.END: return "End";
            case VirtualKey.HOME: return "Home";
            case VirtualKey.INSERT: return "Insert";
            case VirtualKey.DELETE: return "Delete";
            case VirtualKey.LEFT: return "Left";
            case VirtualKey.RIGHT: return "Right";
            case VirtualKey.UP: return "Up";
            case VirtualKey.DOWN: return "Down";
            case VirtualKey.XBUTTON1: return "Mouse 4";
            case VirtualKey.XBUTTON2: return "Mouse 5";
            case VirtualKey.MBUTTON: return "Middle Click";
            case VirtualKey.LBUTTON: return "Left Click";
            case VirtualKey.RBUTTON: return "Right Click";
            case VirtualKey.MULTIPLY: return "Numpad *";
            case VirtualKey.ADD: return "Numpad +";
            case VirtualKey.SUBTRACT: return "Numpad -";
            case VirtualKey.DECIMAL: return "Numpad .";
            case VirtualKey.DIVIDE: return "Numpad /";
        }
        var name = key.ToString();
        if(name.StartsWith("KEY_", StringComparison.Ordinal)) return name[4..];
        if(name.StartsWith("NUMPAD", StringComparison.Ordinal)) return "Numpad " + name[6..];
        // the punctuation keys (OEM_PERIOD, OEM_7...): the character on that key, as your keyboard layout has it
        if(name.StartsWith("OEM_", StringComparison.Ordinal)) {
            try {
                var character = MapVirtualKeyW((uint)key, 2) & 0x7FFFFFFF;   // (2: the key's unshifted character)
                if(character is > 32 and < 0xFFFF) return ((char)character).ToString().ToUpperInvariant();
            } catch { }
        }
        return name;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint code, uint mapType);

    /// <summary>The test hold from the Tuning window: a hand on one of your own parts, until let go.</summary>
    internal void TestHold(int zone, int hand) {
        var self = SelfActor();
        if(self == null || !HandsGrab(ZoneDef.All[zone]) || !TargetFor(self.Address, zone, out var t)) return;
        var side = hand switch { 1 => 0, 2 => 1, _ => HandFor(self.Address, t) };
        // a left cheek / breast: always the left hand, a right one the right hand (the choice only counts for the penis)
        var sideOfPart = SideOf(zone);
        if(sideOfPart >= 0) side = sideOfPart;
        hands[side] = new HandHold {
            Side = side, Actor = self.Address, Zone = zone, SurfaceWorld = t.Centre,
            OutwardWorld = Vector3.Normalize(Vector3.Transform(t.Outward, t.RootRotation)), HasTarget = true, Test = true,
            UpWorld = Vector3.Normalize(Vector3.Transform(t.BodyUp, t.RootRotation)),
            Weight = hands[side]?.Weight ?? 0, Size = t.Size,
        };
        StartGrip(hands[side]!, t.Centre);
        var spring = SpringFor(BodyFor(t.Actor), zone);
        spring.Held = true;
        spring.BulgeTarget = -spring.Zone.Squeeze * Strength;
    }

    internal void TestRelease() {
        foreach(var hold in hands) {
            if(hold is not { Test: true }) continue;
            hold.Releasing = true;
            if(bodies.TryGetValue(hold.Actor, out var body) && body.Springs[hold.Zone] is { } spring) {
                spring.Held = false;
                spring.BulgeTarget = 0;
            }
        }
    }

    internal bool TestHolding => hands[0] is { Test: true, Releasing: false } || hands[1] is { Test: true, Releasing: false };

    /// <summary>Every frame: where each held part is now (it moves with its animation).</summary>
    private void RefreshHands() {
        foreach(var remote in remotes.Values) foreach(var hold in remote.Hands) RefreshHold(hold);
        foreach(var hold in hands) RefreshHold(hold);
    }

    private void RefreshHold(HandHold? hold) {
        {
            if(hold == null || hold.Releasing) return;
            if(!TargetFor(hold.Actor, hold.Zone, out var t)) return;
            hold.SurfaceWorld = t.Centre;
            hold.OutwardWorld = Vector3.Normalize(Vector3.Transform(t.Outward, t.RootRotation));
            hold.UpWorld = Vector3.Normalize(Vector3.Transform(t.BodyUp, t.RootRotation));
            hold.HasTarget = true;
            hold.Size = t.Size;
            if(!float.IsNaN(hold.GripGoal)) {
                // middle-dragged along the shaft: slides there
                var step = 1 - MathF.Exp(-Math.Clamp(ImGui.GetIO().DeltaTime, 0, 0.1f) * GlideSpeed);
                hold.GripT += (hold.GripGoal - hold.GripT) * step;
                if(MathF.Abs(hold.GripGoal - hold.GripT) < 0.002f) { hold.GripT = hold.GripGoal; hold.GripGoal = float.NaN; }
                hold.StartT = hold.GripT;
            }
            if(ZoneDef.All[hold.Zone].Kind == ZoneKind.Penis) { GripFromPose(hold); SlapShaftSide(hold); }
            else if(ZoneDef.All[hold.Zone].Kind is ZoneKind.Ears or ZoneKind.Tail) LooseGripFromPose(hold);
            if(config.SnapToSkin) RequestSkin(hold.Actor);
        }
    }

    private static unsafe float ActorRotation(nint actor) => ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)actor)->Rotation;

    /// <summary>A slap on the penis: from the side - the palm flat against the shaft, coming from your side of it.</summary>
    private void SlapShaftSide(HandHold hold) {
        if(!hold.Slap || ZoneDef.All[hold.Zone].Kind != ZoneKind.Penis || !hold.HasChain) return;
        var slapperAt = hold.Slapper;
        if(slapperAt == 0 && SelfActor() is { } me) slapperAt = me.Address;
        if(slapperAt == 0 || !ObjectAlive(slapperAt)) return;
        // (its side: across it, level - square to the shaft and their body's up - the one your slapping hand's on)
        var across = SafeNormal(Vector3.Cross(hold.ShaftDirWorld, hold.UpWorld), Vector3.UnitX);
        across = SafeNormal(across - hold.ShaftDirWorld * Vector3.Dot(across, hold.ShaftDirWorld), across);
        var myRight = Vector3.Transform(-Vector3.UnitX, Quaternion.CreateFromAxisAngle(Vector3.UnitY, ActorRotation(slapperAt)));
        var handAt = ActorAt(slapperAt) + myRight * (hold.Side == 1 ? 0.25f : -0.25f);
        if(Vector3.Dot(across, handAt - hold.GripPointWorld) < 0) across = -across;
        hold.OutwardWorld = across;
        hold.SurfaceWorld = hold.GripPointWorld;
    }

    /// <summary>A new hold: on the penis, the hand starts where it was grabbed (the circle's spot along the shaft).</summary>
    private void StartGrip(HandHold hold, Vector3 grabbedAt) {
        if(ZoneDef.All[hold.Zone].Kind is ZoneKind.Ears or ZoneKind.Tail) {
            // an ear / the tail: held a bit past its middle, like a rope
            hold.GripT = ZoneDef.All[hold.Zone].Kind == ZoneKind.Tail ? 0.5f : 0.55f;
            LooseGripFromPose(hold);
            if(SelfActor() is { } self && config.SnapToSkin) RequestSkin(self.Address);
            return;
        }
        ChainFor(hold);
        if(ZoneDef.All[hold.Zone].Kind == ZoneKind.Penis) RequestMeasure(hold.Actor);
        if(config.SnapToSkin) {
            RequestSkin(hold.Actor);
            if(SelfActor() is { } me) RequestSkin(me.Address);   // your own hands' skin too
        }
        if(!hold.HasChain) return;
        var along = Vector3.Dot(grabbedAt - hold.ChainBase, hold.ShaftDirWorld) / MathF.Max(hold.ShaftLength, 0.02f);
        hold.GripT = Math.Clamp(along, GripMin, GripMax);
        hold.GripPointWorld = hold.ChainBase + hold.ShaftDirWorld * hold.ShaftLength * hold.GripT;
    }

    /// <summary>The penis grip made for where the arm comes from - so it holds it as a hand would from in front, behind,
    /// the side, above or below, either hand, theirs or your own. A hand wraps a rod across its palm: the hand points on
    /// the way the forearm comes (square to the shaft - the fingers go round it), the palm against its side, the thumb
    /// along it - toward the tip when the arm reaches in from the base's side (your own, or from behind), toward the base
    /// when it reaches in from the tip's side (in front) - and the hand a little slanted that way, more the more the arm
    /// runs along the shaft. Returns the palm's side of the shaft (out from its middle), its facing and the fingers' way
    /// (your model space); false: off (the one grip as it came from the animation).</summary>
    private bool ShaftGripFromArm(HandHold hold, int side, Vector3 shaftAt, Vector3 z, Vector3 x, Vector3 y, Vector3 shoulder,
        out Vector3 radial, out Vector3 palmFace, out Vector3 fingerWay) {
        radial = palmFace = fingerWay = default;
        if(!config.PenisAdaptiveGrip) return false;
        var reach = shaftAt - shoulder;
        if(reach.LengthSquared() < 1e-8f) return false;
        var a = Vector3.Normalize(reach);
        var az = Vector3.Dot(a, z);
        // the way the hand points (square to the shaft): on from the shoulder - reaching right along it, over the top
        var across = a - z * az;
        var down = SafeNormal(-y - z * Vector3.Dot(-y, z), -y);
        var hand = SafeNormal(across + down * 0.2f, down);
        var handed = side == 1 ? 1f : -1f;
        var sideways = Vector3.UnitX - z * Vector3.Dot(Vector3.UnitX, z);   // (your left-right, square to the shaft)
        // where round the shaft the hand is: eased there, never jumped - the arm moving (or the shoulder going over the
        // shaft's line, where that way swings right round) slid the hand round it, not flipped it to the other side
        var wantAround = MathF.Atan2(Vector3.Dot(hand, y), Vector3.Dot(hand, x));
        var now = DateTime.UtcNow;
        if(!hold.GripAroundKnown) { hold.GripAround = wantAround; hold.GripAroundKnown = true; }
        else {
            var dt = Math.Clamp((float)(now - hold.GripAt).TotalSeconds, 0f, 0.1f);
            var diff = wantAround - hold.GripAround;
            while(diff > MathF.PI) diff -= 2 * MathF.PI;
            while(diff < -MathF.PI) diff += 2 * MathF.PI;
            var step = diff * (1 - MathF.Exp(-dt * 6f));
            var most = 2.5f * dt;   // (about 140 degrees a second at most)
            hold.GripAround += Math.Clamp(step, -most, most);
        }
        hold.GripAt = now;
        hand = SafeNormal(x * MathF.Cos(hold.GripAround) + y * MathF.Sin(hold.GripAround), hand);
        // the thumb's end of it - whichever puts each hand on its own side when reaching up to it (kneeling, from below):
        // the right hand's palm toward your left, the left's toward your right - as long as the hand's line has a side to
        // go by. Else (standing, reaching down to it) toward where the arm reaches - the other end there bent the wrist
        // right back. Chosen as the grab starts; changed only when it has been the wrong one a moment (you knelt down
        // holding it) - and then turned over smoothly, never flipped
        // (the index finger's side of a hand is along cross(fingers, palm) on a right hand, the other way on a left)
        var lean = 0f;
        if(a.Y > -0.6f && sideways.Length() > 0.5f)
            lean = Vector3.Dot(Vector3.Cross(z * handed, hand), Vector3.Normalize(sideways)) * handed;
        var wanted = MathF.Abs(lean) > 0.2f ? (lean > 0 ? 1 : -1) : 0;
        if(hold.GripThumb == 0) {
            hold.GripThumb = wanted != 0 ? wanted : (az >= -0.1f ? 1 : -1);
            Log.Debug($"[grip] {(side == 1 ? "right" : "left")} hand: thumb toward the {(hold.GripThumb > 0 ? "tip" : "base")} (reach {a.X:0.00},{a.Y:0.00},{a.Z:0.00}; lean {lean:0.00})");
        } else if(wanted != 0 && wanted != hold.GripThumb && MathF.Abs(lean) > 0.4f) {
            hold.GripWrongSince ??= now;
            if((now - hold.GripWrongSince.Value).TotalSeconds > 0.4 && hold.GripHasLast) {
                hold.GripFlipPalm = hold.GripLastPalm;
                hold.GripFlipFingers = hold.GripLastFingers;
                hold.GripFlipAt = now;
                hold.GripFlipping = true;
                hold.GripThumb = wanted;
                hold.GripWrongSince = null;
                Log.Debug($"[grip] {(side == 1 ? "right" : "left")} hand: turned over to its own side (lean {lean:0.00})");
            }
        } else hold.GripWrongSince = null;
        var thumbWay = z * hold.GripThumb;
        palmFace = SafeNormal(Vector3.Cross(thumbWay * handed, hand), x);
        var slant = Math.Clamp(config.PenisGripTilt + 10f * MathF.Abs(az), 0f, 30f) * MathF.PI / 180;   // (more and the fingers lie along it: no wrap)
        fingerWay = SafeNormal(hand * MathF.Cos(slant) + thumbWay * MathF.Sin(slant), hand);
        // turning over: from how it held it to the new way, over about a third of a second (the palm swings round the shaft)
        if(hold.GripFlipping) {
            var t = (float)(now - hold.GripFlipAt).TotalSeconds / 0.35f;
            if(t >= 1) hold.GripFlipping = false;
            else {
                var e = t * t * (3 - 2 * t);
                var part = Quaternion.Slerp(Quaternion.Identity, TurnFrame(hold.GripFlipFingers, hold.GripFlipPalm, fingerWay, palmFace), e);
                palmFace = SafeNormal(Vector3.Transform(hold.GripFlipPalm, part), palmFace);
                fingerWay = SafeNormal(Vector3.Transform(hold.GripFlipFingers, part), fingerWay);
            }
        }
        hold.GripLastPalm = palmFace;
        hold.GripLastFingers = fingerWay;
        hold.GripHasLast = true;
        radial = -palmFace;
        return true;
    }

    private const float GripContact = 0.22f;
    private const float ThumbOntoShaftBend = 45f;   // (the thumb's turn onto the shaft at a full curl - degrees)   // (the shaft this much of the hand's length nearer the knuckles than the palm's middle)

    /// <summary>The hand's length: wrist to the middle finger's knuckle (your model space).</summary>
    private unsafe float GripHandLength(Body body, hkaPose* pose, int side) =>
        PalmNormal(body, pose, side, out _, out var fingers, out _) && float.IsFinite(fingers.X) ? Math.Clamp(fingers.Length(), 0.03f, 0.2f) : 0.08f;

    /// <summary>The grip's frame round the shaft (x: across it, y: its "up" side, z: along it), carried from the
    /// penis's rest direction (out front, a bit down) by the turn to where it points now - so it never flips, even
    /// pointing straight up (crossing with the body's up would fall apart there).</summary>
    private void ShaftFrame(HandHold hold, Quaternion rootTurn, Vector3 z, out Vector3 x, out Vector3 y) {
        var toMine = Quaternion.Inverse(rootTurn);
        var targetTurn = Root(hold.Actor, out _, out var t, out _) ? t : rootTurn;
        var restZ = SafeNormal(Vector3.Transform(Vector3.Transform(new Vector3(0, -0.35f, 1), targetTurn), toMine), Vector3.UnitZ);
        var up = Vector3.Transform(Vector3.Transform(Vector3.UnitY, targetTurn), toMine);
        var restX = SafeNormal(Vector3.Cross(up, restZ), Vector3.UnitX);
        x = SafeNormal(Vector3.Transform(restX, FromTo(restZ, z)), restX);
        x = SafeNormal(x - z * Vector3.Dot(x, z), restX);
        y = Vector3.Cross(z, x);
    }

    /// <summary>UI thread: where the hand holds the shaft (that far along the chain as it's drawn - after Customize+
    /// and the like) and which way the shaft runs there. The hand follows the penis, wherever it is.</summary>
    private void GripFromPose(HandHold hold) {
        var chains = ZoneDef.All[hold.Zone].Chains;
        if(chains == null || !Root(hold.Actor, out var at, out var turn, out var scale)) return;
        var body = BodyFor(hold.Actor);
        foreach(var chain in chains) {
            var points = new List<Vector3>();
            foreach(var name in chain) {
                if(!ModelPoint(hold.Actor, body, name, out var p)) break;
                points.Add(at + Vector3.Transform(p * scale, turn));
            }
            if(points.Count < 2) continue;
            var total = 0f;
            for(var i = 1; i < points.Count; i++) total += Vector3.Distance(points[i - 1], points[i]);
            if(total < 1e-4f) continue;
            var want = total * hold.GripT;
            for(var i = 1; i < points.Count; i++) {
                var piece = Vector3.Distance(points[i - 1], points[i]);
                if(want > piece && i < points.Count - 1) { want -= piece; continue; }
                // (past the last joint: on along the last piece, out to the tip)
                var dir = SafeNormal(points[i] - points[i - 1], Vector3.UnitZ);
                hold.GripPointWorld = points[i - 1] + dir * MathF.Max(want, 0);
                hold.ShaftDirWorld = dir;
                break;
            }
            hold.ChainIndex = Array.IndexOf(chains, chain);
            hold.ChainBase = points[0];
            hold.ChainTip = points[^1];
            hold.ShaftLength = total;
            hold.HasChain = true;
            return;
        }
    }

    /// <summary>The penis's base and tip (the chain that shows: erect if there is one), for the hand to wrap round.</summary>
    private void ChainFor(HandHold hold) {
        hold.HasChain = false;
        if(ZoneDef.All[hold.Zone].Kind != ZoneKind.Penis) return;
        var chains = ZoneDef.All[hold.Zone].Chains;
        if(chains == null || !Root(hold.Actor, out var at, out var turn, out var scale)) return;
        var body = BodyFor(hold.Actor);
        foreach(var chain in chains) {
            if(!ModelPoint(hold.Actor, body, chain[0], out var start) || !ModelPoint(hold.Actor, body, chain[^1], out var end)) continue;
            hold.ChainBase = at + Vector3.Transform(start * scale, turn);
            hold.ChainTip = at + Vector3.Transform(end * scale, turn);
            hold.HasChain = Vector3.DistanceSquared(hold.ChainBase, hold.ChainTip) > 1e-6f;
            if(!hold.HasChain) return;
            hold.ShaftLength = Vector3.Distance(hold.ChainBase, hold.ChainTip);
            hold.ShaftDirWorld = Vector3.Normalize(hold.ChainTip - hold.ChainBase);
            hold.GripPointWorld = hold.ChainBase + hold.ShaftDirWorld * hold.ShaftLength * hold.GripT;
            return;
        }
    }

    // ---------------------------------------------------------------- the penis grip, taken from an example
    // animation (frame 15, right hand); mirrored for the left hand.
    // Penis frame: Z = base to tip, X = body up x Z (sideways), Y = Z x X. Hand frame: F = wrist to middle knuckle,
    // N = out of the palm, S = N x F.
    private const float GripAlong = 0.279f;
    private const float GripMin = 0.05f, GripMax = 1.15f;                     // how far the hand can stroke (past 1: the tip end)                                   // palm centre along the shaft (0 base, 1 tip)
    private static readonly Vector2 GripOffset = new(-0.0262f, 0.0136f);      // palm centre off the shaft (X, Y), metres
    private const float GripSize = 0.954f;                                    // that character's size
    private static readonly Vector3 GripPalm = new(0.97f, 0.229f, 0.082f);    // palm facing (X, Y, Z)
    private static readonly Vector3 GripFingers = new(0.187f, -0.919f, 0.346f); // fingers (X, Y, Z)
    // each joint's direction in the hand frame (F, N, S)
    private static readonly (string Joint, string Next, Vector3 Way)[] GripJoints = {
        ("j_hito_a", "j_hito_b", new(0.734f, 0.628f, 0.256f)), ("j_hito_b", "iv_hito_c", new(-0.257f, 0.965f, 0.047f)),
        ("j_naka_a", "j_naka_b", new(0.76f, 0.631f, 0.154f)), ("j_naka_b", "iv_naka_c", new(-0.153f, 0.987f, 0.052f)),
        ("j_kusu_a", "j_kusu_b", new(0.732f, 0.681f, 0.019f)), ("j_kusu_b", "iv_kusu_c", new(-0.042f, 0.999f, -0.003f)),
        ("j_ko_a", "j_ko_b", new(0.748f, 0.656f, -0.102f)), ("j_ko_b", "iv_ko_c", new(0.123f, 0.989f, -0.081f)),
        ("j_oya_a", "j_oya_b", new(0.717f, 0.697f, -0.007f)),
    };

    /// <summary>The hand's frame now (model space): fingers, palm facing, side.</summary>
    private unsafe bool HandFrame(Body body, hkaPose* pose, int side, out Vector3 f, out Vector3 n, out Vector3 sAxis) {
        f = n = sAxis = default;
        if(!PalmNormal(body, pose, side, out n, out var fingers, out _)) return false;
        f = Vector3.Normalize(fingers);
        sAxis = Vector3.Cross(n, f);
        return true;
    }

    /// <summary>Poses the fingers like the grip: each joint aimed the way it pointed in the animation.</summary>
    private unsafe void GripFingersPose(Body body, hkaPose* pose, int side, HashSet<int> touched, float open) =>
        PoseFingers(body, pose, side, touched, open, GripJoints);

    private unsafe void PoseFingers(Body body, hkaPose* pose, int side, HashSet<int> touched, float open, (string Joint, string Next, Vector3 Way)[] joints) {
        if(!HandFrame(body, pose, side, out var f, out var n, out var sAxis)) return;
        var s = SideName[side];
        var mirror = side == 0 ? -1f : 1f;   // the grip was taken from a right hand
        Vector3 InHand(Vector3 way) => Vector3.Normalize(f * way.X + n * way.Y + sAxis * way.Z * mirror);
        // a looser grip (for a thicker shaft): every joint bends less - each one only part of the way from the joint
        // before it (the knuckles from the hand); the thumb swings back out toward where it rests
        var keep = 1 - open * 0.55f;
        var before = f;                // the direction the previous joint of this finger points (ends up pointing)
        var turnSoFar = Quaternion.Identity;
        string? finger = null;
        foreach(var (joint, next, way) in joints) {
            var name = joint[..joint.LastIndexOf('_')];
            if(name != finger) { finger = name; before = f; turnSoFar = Quaternion.Identity; }
            var index = BoneIndex(body, pose, $"{joint}_{s}");
            if(!Read(pose, index, out var at, out _) || !Read(pose, BoneIndex(body, pose, $"{next}_{s}"), out var nextAt, out _)) continue;
            var wanted = InHand(way);
            if(open > 0) {
                // the thumb swings out wide - off the palm and away from the fingers
                if(name == "j_oya") wanted = Vector3.Transform(wanted, Quaternion.Slerp(Quaternion.Identity,
                    FromTo(wanted, InHand(ThumbOpen)), Math.Clamp(open * config.ThumbOpen, 0, 1)));
                else {
                    var carried = Vector3.Transform(wanted, turnSoFar);                 // after the joints before it opened
                    var opened = Vector3.Transform(before, Quaternion.Slerp(Quaternion.Identity, FromTo(before, carried), keep));
                    turnSoFar = Quaternion.Normalize(FromTo(carried, opened) * turnSoFar);
                    wanted = opened;
                }
            }
            before = wanted;
            RotateSubtree(body, pose, index, at, FromTo(nextAt - at, wanted), touched);
        }
        // the thumb: exactly as in the example pose (its roll too, which no aiming gets right)
        var exact = joints == GripJoints ? (side == 1 ? ThumbPenisRight : ThumbPenisLeft)
            : joints == BreastGrip.Joints ? (side == 0 ? ThumbBreastLeft : ThumbBreastRight)
            : joints == ButtGrip.Joints ? (side == 0 ? ThumbButtLeft : ThumbButtRight) : null;
        if(exact != null) ExactThumb(body, pose, side, exact, touched);
        // then each finger curls as one (both joints together) until it just touches - eased, not snapped
        if((tubeOn || contactOn) && config.WrapFingers && wrapHold != null && !handsCheapNow) using(Time("hands: fingers wrap")) WrapFingers(body, pose, side, touched, wrapHold);
    }

    // ---------------------------------------------------------------- the thumb, exactly as in the examples
    // Each thumb joint's turn from the skeleton's rest pose, relative to the hand, in the game's model frame (taken from
    // the example blends: their rest vs posed bones, converted from Blender's frame). On a character: the hand's turn
    // now x the hand's rest turn undone x this x the joint's own rest turn - the example's thumb, roll and all.
    private static readonly Quaternion[] ThumbBreastLeft = { new(-0.0417f, 0.0157f, 0.0437f, 0.9981f), new(0.2747f, 0.0691f, -0.0456f, 0.9580f) };
    private static readonly Quaternion[] ThumbBreastRight = { new(-0.0542f, -0.0005f, -0.0245f, 0.9982f), new(0.0703f, -0.0417f, 0.0083f, 0.9966f) };
    private static readonly Quaternion[] ThumbButtLeft = { new(-0.0481f, 0.0285f, 0.0674f, 0.9962f), new(-0.0061f, 0.1862f, -0.0455f, 0.9814f) };
    private static readonly Quaternion[] ThumbButtRight = { new(-0.0769f, -0.0048f, -0.0415f, 0.9962f), new(-0.0393f, -0.1846f, 0.0334f, 0.9814f) };
    private static readonly Quaternion[] ThumbPenisRight = { new(0.2265f, -0.0035f, 0.0935f, 0.9695f), new(0.4295f, 0.3481f, -0.1083f, 0.8262f) };
    private static readonly Quaternion[] ThumbPenisLeft = Array.ConvertAll(ThumbPenisRight, q => new Quaternion(q.X, -q.Y, -q.Z, q.W));   // mirrored

    private readonly Dictionary<(nint Skeleton, int Bone), Quaternion> restTurns = new();

    private unsafe Quaternion RestTurn(hkaPose* pose, int index) {
        var key = ((nint)pose->Skeleton, index);
        if(!restTurns.TryGetValue(key, out var turn)) restTurns[key] = turn = RestTransform(pose, index).Turn;
        return turn;
    }

    /// <summary>Sets the thumb's two joints exactly as in an example pose (relative to the hand as it is now).</summary>
    private unsafe void ExactThumb(Body body, hkaPose* pose, int side, Quaternion[] example, HashSet<int> touched) {
        var s = SideName[side];
        var hand = BoneIndex(body, pose, $"j_te_{s}");
        if(!Read(pose, hand, out _, out var handNow)) return;
        var carry = handNow * Quaternion.Inverse(RestTurn(pose, hand));
        string[] joints = { $"j_oya_a_{s}", $"j_oya_b_{s}" };
        for(var j = 0; j < joints.Length; j++) {
            var bone = BoneIndex(body, pose, joints[j]);
            if(!Read(pose, bone, out var at, out var now)) continue;
            var wanted = Quaternion.Normalize(carry * example[j] * RestTurn(pose, bone));
            RotateSubtree(body, pose, bone, at, Quaternion.Normalize(wanted * Quaternion.Inverse(now)), touched);
        }
    }

    /// <summary>Which arm a bone belongs to (0 left, 1 right; -1 not an arm): the upper arm, forearm and their helpers.</summary>
    internal static int ArmSide(string bone) {
        if(!(bone.StartsWith("j_ude_", StringComparison.Ordinal) || bone.StartsWith("n_hte_", StringComparison.Ordinal) ||
             bone.StartsWith("n_hhiji_", StringComparison.Ordinal) || bone.StartsWith("n_hkata_", StringComparison.Ordinal) ||
             bone.StartsWith("iv_nitoukin_", StringComparison.Ordinal) || bone.StartsWith("iv_ude_", StringComparison.Ordinal))) return -1;
        return bone.EndsWith("_l", StringComparison.Ordinal) ? 0 : bone.EndsWith("_r", StringComparison.Ordinal) ? 1 : -1;
    }

    /// <summary>The turn taking one frame (fingers, palm facing) onto another - both at once.</summary>
    private static Quaternion TurnFrame(Vector3 fromFingers, Vector3 fromFacing, Vector3 toFingers, Vector3 toFacing) {
        static Matrix4x4 Basis(Vector3 f, Vector3 n) {
            n = Vector3.Normalize(n);
            f = SafeNormal(f - n * Vector3.Dot(f, n), SafeNormal(Vector3.Cross(n, Vector3.UnitX), Vector3.UnitY));
            var s = Vector3.Cross(f, n);
            return new Matrix4x4(f.X, f.Y, f.Z, 0, n.X, n.Y, n.Z, 0, s.X, s.Y, s.Z, 0, 0, 0, 0, 1);
        }
        var from = Basis(fromFingers, fromFacing);
        var to = Basis(toFingers, toFacing);
        var turn = Matrix4x4.Transpose(from) * to;
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(turn));
    }

    /// <summary>The elbow's way (round the shoulder-to-wrist line) that lets the forearm lie along the palm - so the
    /// wrist needn't bend right back to make the palm face the skin. Left as it is if it's fine already; else the
    /// nearest way round that's fine (a little turn is preferred to a big one).</summary>
    private static Vector3 PalmFriendlyPole(Vector3 shoulder, Vector3 dir, float d, float upperLength, float foreLength, Vector3 wristTarget, Vector3 palmFace, Vector3 pole) {
        palmFace = SafeNormal(palmFace, -Vector3.UnitZ);
        var cos = Math.Clamp((upperLength * upperLength + d * d - foreLength * foreLength) / (2 * upperLength * MathF.Max(d, 1e-4f)), -1, 1);
        float Cost(Vector3 p, float turned) {
            var elbow = shoulder + dir * upperLength * cos + p * upperLength * MathF.Sqrt(MathF.Max(0, 1 - cos * cos));
            var fore = SafeNormal(wristTarget - elbow, dir);
            // how far off lying along the palm the forearm is (0: in the palm's plane; 1: straight into / out of it),
            // past about 40 degrees it starts to count; and a small price for turning the elbow away from where it was
            var off = MathF.Max(0, MathF.Abs(Vector3.Dot(fore, palmFace)) - 0.64f);
            // (and never in toward the body's middle - the elbow would go into the chest)
            var outward = MathF.Sign(shoulder.X);
            var inside = MathF.Max(0, MathF.Abs(shoulder.X) * 0.6f - elbow.X * outward);
            return off * 4 + turned * turned * 0.15f + inside * 40;
        }
        var bestPole = pole;
        var best = Cost(pole, 0);
        if(best <= 0) return pole;
        for(var step = -10; step <= 10; step++) {
            if(step == 0) continue;
            var turned = step / 10f * MathF.PI * 0.8f;   // (up to about 145 degrees round, either way)
            var p = Vector3.Transform(pole, Quaternion.CreateFromAxisAngle(dir, turned));
            var cost = Cost(p, MathF.Abs(turned));
            if(cost < best) { best = cost; bestPole = p; }
        }
        return bestPole;
    }

    // the palm must face where it goes: the roll is shared out along the forearm (not stopped short), only a near
    // half turn is held back (so it never flips over); the wrist bends up to 90 degrees
    private const float MaxForearmRoll = 175f * MathF.PI / 180, MaxWristBend = 90f * MathF.PI / 180;
    private const float MaxHoldingRoll = 95f * MathF.PI / 180;

    /// <summary>Turns the hand by <paramref name="turn"/> the way an arm does: its roll round the forearm shared out -
    /// half by the forearm (from the elbow), more at the wrist (its helper bone), all of it in the hand - and the rest a
    /// bend at the wrist, each only as far as an arm goes.</summary>
    private unsafe void WristLimited(Body body, hkaPose* pose, int side, int fore, int hand, Vector3 elbow, Vector3 wrist, Quaternion turn, HashSet<int> touched, HandHold hold) {
        var axis = SafeNormal(wrist - elbow, Vector3.UnitY);
        // split the turn: its roll round the forearm, and the bend that's left
        var along = Vector3.Dot(new Vector3(turn.X, turn.Y, turn.Z), axis);
        var rollQ = new Quaternion(axis * along, turn.W);
        if(rollQ.LengthSquared() < 1e-8f) rollQ = Quaternion.Identity;
        rollQ = Quaternion.Normalize(rollQ);
        var bend = Quaternion.Normalize(turn * Quaternion.Inverse(rollQ));
        var roll = 2 * MathF.Atan2(along, rollQ.W);                      // signed, round the forearm
        if(roll > MathF.PI) roll -= 2 * MathF.PI;
        if(roll < -MathF.PI) roll += 2 * MathF.PI;
        // round the back (near a half turn either way): the way it went last frame, not flipping sides each frame
        if(hold.HasRoll) {
            if(roll - hold.Roll > MathF.PI) roll -= 2 * MathF.PI;
            else if(hold.Roll - roll > MathF.PI) roll += 2 * MathF.PI;
        }
        // holding hands: only as far as a forearm turns comfortably (the palm a bit off rather than the forearm wrung)
        var maxRoll = ZoneDef.All[hold.Zone].Kind == ZoneKind.Hand ? MaxHoldingRoll : MaxForearmRoll;
        roll = Math.Clamp(roll, -maxRoll, maxRoll);
        hold.Roll = roll;
        hold.HasRoll = true;
        // (the bend is what's left of the turn once the clamped roll is taken out)
        bend = Quaternion.Normalize(turn * Quaternion.Inverse(Quaternion.CreateFromAxisAngle(axis, roll)));
        var bendAngle = 2 * MathF.Acos(Math.Clamp(MathF.Abs(bend.W), 0, 1));
        if(bendAngle > MaxWristBend) bend = Quaternion.Slerp(Quaternion.Identity, bend, MaxWristBend / bendAngle);
        Quaternion Roll(float share) => Quaternion.CreateFromAxisAngle(axis, roll * share);
        var s = SideName[side];
        // the helpers start from the skeleton's rest (not the animation's twist)
        var wristHelper = BoneIndex(body, pose, $"n_hte_{s}");
        var elbowHelper = BoneIndex(body, pose, $"n_hhiji_{s}");
        if(wristHelper >= 0) ResetToReference(body, pose, wristHelper, touched);
        if(elbowHelper >= 0) ResetToReference(body, pose, elbowHelper, touched);
        // half the roll in the forearm (it carries the hand and the helpers with it)...
        RotateSubtree(body, pose, fore, elbow, Roll(0.5f), touched);
        // ...the elbow's helper turned back a little (the skin at the elbow barely turns), the wrist's on further...
        if(elbowHelper >= 0 && Read(pose, elbowHelper, out var elbowHelperAt, out _)) RotateSubtree(body, pose, elbowHelper, elbowHelperAt, Roll(-0.25f), touched);
        if(wristHelper >= 0 && Read(pose, wristHelper, out var wristHelperAt, out _)) RotateSubtree(body, pose, wristHelper, wristHelperAt, Roll(0.3f), touched);
        // ...and the hand the rest of its roll, then its bend
        Read(pose, hand, out var wristNow, out _);
        RotateSubtree(body, pose, hand, wristNow, Quaternion.Normalize(bend * Roll(0.5f)), touched);
    }

    /// <summary>The skin round a spot (the skin points round the hand, your model space): its facing averaged over
    /// <paramref name="radius"/>, the way it curves most (round an arm / a thigh) and how rounded it is there (0 flat .. 1).</summary>
    private bool SurfaceAround(Vector3 spot, float radius, out Vector3 facing, out Vector3 roundWay, out float roundness) {
        facing = roundWay = default; roundness = 0;
        var sum = Vector3.Zero;
        var count = 0;
        for(var i = 0; i < contactAt.Count; i++) {
            var d = Vector3.Distance(contactAt[i], spot);
            if(d > radius) continue;
            sum += contactNormal[i] * (1 - d / radius * 0.5f);
            count++;
        }
        if(count < 6 || sum.LengthSquared() < 1e-8f) return false;
        facing = Vector3.Normalize(sum);
        // how the facings spread over a wider patch: they change most going round a rounded part
        var wide = radius * 1.8f;
        float xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
        var n = 0;
        for(var i = 0; i < contactAt.Count; i++) {
            if(Vector3.Distance(contactAt[i], spot) > wide) continue;
            var dn = contactNormal[i] - facing;
            xx += dn.X * dn.X; xy += dn.X * dn.Y; xz += dn.X * dn.Z; yy += dn.Y * dn.Y; yz += dn.Y * dn.Z; zz += dn.Z * dn.Z;
            n++;
        }
        if(n < 6) return true;
        // its biggest spread direction (a few rounds of the power method), flat to the skin
        var v = SafeNormal(Vector3.Cross(facing, Vector3.UnitY), Vector3.UnitX);
        for(var k = 0; k < 8; k++) {
            var next = new Vector3(xx * v.X + xy * v.Y + xz * v.Z, xy * v.X + yy * v.Y + yz * v.Z, xz * v.X + yz * v.Y + zz * v.Z);
            if(next.LengthSquared() < 1e-12f) return true;
            v = Vector3.Normalize(next);
        }
        roundWay = SafeNormal(v - facing * Vector3.Dot(v, facing), v);
        var spread = (xx + yy + zz) / n;                     // the facings' average squared change (radians^2, roughly)
        roundness = Math.Clamp((spread - 0.02f) / 0.12f, 0, 1);
        return true;
    }

    private HandHold? wrapHold;
    private Matrix4x4 fingerDelta = Matrix4x4.Identity;   // the drawn hand vs ours (Customize+ & co), model space   // the hold whose fingers are being posed (its eased curls)
    private const float CurlA = 45f, CurlB = 55f, CurlMin = -0.35f, CurlMax = 1f;   // degrees per joint at curl 1

    /// <summary>The middle / tip joint's share of a curl: all of it curling in, only a little opening past straight
    /// (a finger tip can't fold back - the opening is done at the knuckle).</summary>
    /// <summary>The hand near enough the camera (and on screen) for its fingers touching the skin to be seen.</summary>
    private unsafe bool FingersSeen(Body body, hkaPose* pose, int side) {
        if(!Root(body.Actor, out var rootAt, out var rootTurn, out var rootScale) ||
            !Read(pose, BoneIndex(body, pose, $"j_te_{SideName[side]}"), out var wrist, out _)) return true;
        var world = rootAt + Vector3.Transform(wrist * rootScale, rootTurn);
        if(CameraPosition(out var camera) && Vector3.Distance(camera, world) > FingerDetailDistance * MathF.Max(rootScale.Y, 0.5f)) return false;
        return GameGui.WorldToScreen(world, out _);
    }
    private const float FingerDetailDistance = 3.5f;   // metres (times the character's size)

    private static float TipCurl(float t) => t >= 0 ? t : t * 0.25f;
    // the thumb tip's hinge (left hand), against (toward the palm's facing, across the thumb): from the example poses
    private static readonly Vector2 ThumbTipHinge = new(0.79f, 0.61f);

    /// <summary>Curls each finger (knuckle and middle joint together, like a real finger closing) until its skin -
    /// or its bones, if the hand's skin isn't known - just touches the part, then eases there.</summary>
    private unsafe void WrapFingers(Body body, hkaPose* pose, int side, HashSet<int> touched, HandHold hold) {
        if(!HandFrame(body, pose, side, out var f, out var n, out _)) return;
        var hinge = SafeNormal(Vector3.Cross(f, n), Vector3.UnitX);   // turning round it takes the fingers toward the palm side
        var s = SideName[side];
        var useSkin = HasHandSkin(body.Actor, side);
        var dt = Math.Clamp(lastDt, 0, 0.1f);
        // the camera far from the hand (or the hand off screen): nobody can see the fingers touch - no working out
        // where they would (each keeps its last curl; the plain grip if it never had one)
        var seen = FingersSeen(body, pose, side);
        var points = new List<Vector3>();
        var onB = new List<bool>();
        // the four fingers, then the thumb (it bends across the palm: round its own line, toward the palm side)
        for(var i = 0; i <= Fingers.Length; i++) {
            var thumb = i == Fingers.Length;
            var digit = thumb ? "oya" : Fingers[i];
            int a = BoneIndex(body, pose, $"j_{digit}_a_{s}"), b = BoneIndex(body, pose, $"j_{digit}_b_{s}");
            if(!Read(pose, a, out var pivotA, out _) || !Read(pose, b, out var pivotB, out _)) continue;
            var mirrorHand = side == 0 ? -1f : 1f;
            if(thumb) {
                // tuning: where the thumb points before it's curled - spread (away from / toward the index finger, in the
                // palm's plane), lift (out of / into the palm's plane), twist (round its own length)
                var thumbDir = SafeNormal(pivotB - pivotA, f);
                var liftAxis = SafeNormal(Vector3.Cross(thumbDir, n), hinge);
                const float rad = MathF.PI / 180;
                var aim = Quaternion.CreateFromAxisAngle(n, config.ThumbSpread * rad * mirrorHand) *
                    Quaternion.CreateFromAxisAngle(liftAxis, config.ThumbLift * rad) *
                    Quaternion.CreateFromAxisAngle(thumbDir, config.ThumbTwist * rad * mirrorHand);
                if(aim != Quaternion.Identity) {
                    RotateSubtree(body, pose, a, pivotA, Quaternion.Normalize(aim), touched);
                    Read(pose, b, out pivotB, out _);
                }
            }
            var digitHinge = hinge;
            var tipHinge = hinge;   // the middle / tip joint's hinge (as the digit is now, before its own curl)
            if(thumb) {
                var thumbDir = SafeNormal(pivotB - pivotA, f);
                digitHinge = SafeNormal(Vector3.Cross(thumbDir, n), hinge);
                // tuning: which way it bends (its hinge turned round its own length)
                if(config.ThumbHinge != 0)
                    digitHinge = Vector3.Transform(digitHinge, Quaternion.CreateFromAxisAngle(thumbDir, config.ThumbHinge * MathF.PI / 180 * mirrorHand));
                // the tip joint: a plain hinge fixed to the thumb (it only bends toward its pad, never sideways) - its
                // axis measured from the example poses, against the thumb's line and the palm's facing
                var towardPalm = SafeNormal(n - thumbDir * Vector3.Dot(n, thumbDir), liftAxisFor(thumbDir));
                var across = Vector3.Cross(thumbDir, towardPalm);
                tipHinge = SafeNormal(-(towardPalm * ThumbTipHinge.X + across * ThumbTipHinge.Y * (side == 0 ? 1 : -1)), digitHinge);
                // curling it must take the tip toward the palm side (as in the examples) - never back toward the nail
                var tipDir = thumbDir;
                if(Read(pose, b, out var tipFrom, out _)) {
                    var tipBone = BoneIndex(body, pose, $"iv_oya_c_{s}");
                    if(Read(pose, tipBone, out var tipTo, out _)) tipDir = SafeNormal(tipTo - tipFrom, thumbDir);
                }
                var bent = Vector3.Transform(tipDir, Quaternion.CreateFromAxisAngle(tipHinge, 0.3f));
                if(Vector3.Dot(bent - tipDir, n) < 0) tipHinge = -tipHinge;
            }
            Vector3 liftAxisFor(Vector3 d) => SafeNormal(Vector3.Cross(d, n), hinge);
            float bendA = thumb ? config.ThumbBaseBend : CurlA, bendB = thumb ? 0 : CurlB;   // (the thumb's tip: as in the example)
            // the penis grip (made for the arm): the thumb closes straight onto the shaft, round the line that takes it
            // there - and far enough to, whatever its thickness (from the example's few degrees it floated off a thin
            // one, and sank into a thick one)
            if(thumb && tubeOn && config.PenisAdaptiveGrip && ZoneDef.All[hold.Zone].Kind == ZoneKind.Penis) {
                var thumbLine = SafeNormal(pivotB - pivotA, f);
                var nearTip = pivotB + (pivotB - pivotA) * 0.9f;
                var off = nearTip - tubeAt;
                var toAxis = -(off - tubeDir * Vector3.Dot(off, tubeDir));
                var ontoShaft = Vector3.Cross(thumbLine, toAxis);
                if(ontoShaft.LengthSquared() > 1e-10f) digitHinge = Vector3.Normalize(ontoShaft);
                bendA = ThumbOntoShaftBend;
            }
            // the finger's points: its skin (a few dozen), else its joints and an estimated tip
            points.Clear(); onB.Clear();
            var subB = Subtree(body, pose, b);
            var thickness = SkinTouch;
            // (where it touches is worked out every other frame - the two hands taking turns; the finger eases there
            // every frame regardless)
            var fresh = seen && (float.IsNaN(hold.CurlGoal[i]) || (renderFrame + side) % 2 == 0);
            if(useSkin && fresh) {
                // (posed once, sorted by which joint each hangs off - not twice over)
                singleBone.Clear();
                foreach(var k in Subtree(body, pose, a)) singleBone.Add(k);
                fingerSkinBones.Clear();
                HandSkinOn(body, pose, body.Actor, side, singleBone, handPoints, fingerSkinBones);
                var setB = new HashSet<int>(subB);
                var step = Math.Max(1, handPoints.Count / 16);
                for(var k = 0; k < handPoints.Count; k += step) { points.Add(handPoints[k]); onB.Add(setB.Contains(fingerSkinBones[k])); }
            }
            if(points.Count == 0 && fresh) {
                thickness = fingerThickness;
                var c = thumb ? -1 : BoneIndex(body, pose, $"iv_{digit}_c_{s}");
                var end = Read(pose, c, out var cAt, out _) ? cAt : pivotB + (pivotB - pivotA) * 0.8f;
                points.Add(pivotB); onB.Add(true);
                points.Add(end); onB.Add(true);
                points.Add(end + SafeNormal(end - pivotB, f) * Vector3.Distance(pivotB, end) * 0.9f); onB.Add(true);
            }
            float target;
            if(!fresh) target = float.IsNaN(hold.CurlGoal[i]) ? 0 : hold.CurlGoal[i];
            else {
            // only the part of the digit that curling moves counts: the skin right at its knuckle sits where the palm is
            // (on the skin) whatever the curl - counting it, every curl looks "in" and the finger flew wide open
            var digitLength = 0f;
            foreach(var q in points) digitLength = MathF.Max(digitLength, Vector3.Distance(q, pivotA));
            for(var k = points.Count - 1; k >= 0 && points.Count > 2; k--)
                if(Vector3.Distance(points[k], pivotA) < digitLength * 0.35f) { points.RemoveAt(k); onB.RemoveAt(k); }
            var drawn = fingerDelta;
            float Gap(Vector3 q) {
                q = Vector3.Transform(q, drawn);   // where that point of the finger is drawn
                return contactOn ? SkinGap(q) - thickness : TubeDistance(q) - tubeRadius - thickness;
            }
            // how far the digit is off the skin (its nearest point; negative: in it) at a curl
            float Closest(float t) {
                var ra = Quaternion.CreateFromAxisAngle(digitHinge, t * bendA * MathF.PI / 180);
                var rb = Quaternion.CreateFromAxisAngle(SafeNormal(Vector3.Transform(tipHinge, ra), tipHinge), TipCurl(t) * bendB * MathF.PI / 180);
                var pivotBNow = pivotA + Vector3.Transform(pivotB - pivotA, ra);
                var closest = float.MaxValue;
                for(var k = 0; k < points.Count; k++) {
                    var q = pivotA + Vector3.Transform(points[k] - pivotA, ra);
                    if(onB[k]) q = pivotBNow + Vector3.Transform(q - pivotBNow, rb);
                    closest = MathF.Min(closest, Gap(q));
                }
                return closest;
            }
            // onto the skin: the curl where it just touches - out of it, not floating. Tried across the whole range
            // (both ways: whichever way the skin is), the touch nearest its current curl; can't reach: as close as it
            // gets; in it whatever: the least in
            const int Samples = 12;
            Span<float> tries = stackalloc float[Samples + 1];
            Span<float> gaps = stackalloc float[Samples + 1];
            for(var k = 0; k <= Samples; k++) { tries[k] = CurlMin + (CurlMax - CurlMin) * k / Samples; gaps[k] = Closest(tries[k]); }
            // where it is now (no extra curl): out of the skin - curl in toward the palm until it touches; in it -
            // open until it's out. (Never the other way: no opening away to touch, no curling deeper in.)
            var zero = Samples * (0 - CurlMin) / (CurlMax - CurlMin);   // the sample nearest no extra curl
            var startAt = Math.Clamp((int)MathF.Round(zero), 0, Samples);
            if(gaps[startAt] >= 0) {
                target = tries[startAt];
                var reachedSkin = false;
                for(var k = startAt; k < Samples; k++) {
                    if(gaps[k + 1] >= 0) continue;
                    float clear = tries[k], blocked = tries[k + 1];
                    for(var r = 0; r < 6; r++) { var mid = (clear + blocked) / 2; if(Closest(mid) >= 0) clear = mid; else blocked = mid; }
                    target = clear;
                    reachedSkin = true;
                    break;
                }
                if(!reachedSkin) {
                    // nothing within its bend: as close as it gets curling in
                    var best = startAt;
                    for(var k = startAt + 1; k <= Samples; k++) if(gaps[k] < gaps[best]) best = k;
                    target = tries[best];
                }
            } else {
                target = tries[startAt];
                var outAt = -1;
                for(var k = startAt - 1; k >= 0; k--) if(gaps[k] >= 0) { outAt = k; break; }
                if(outAt >= 0) {
                    float clear = tries[outAt], blocked = tries[outAt + 1];
                    for(var r = 0; r < 6; r++) { var mid = (clear + blocked) / 2; if(Closest(mid) >= 0) clear = mid; else blocked = mid; }
                    target = clear;
                } else {
                    // in even fully open: the least in - opening only as far as it helps (a mm or more each step)
                    var best = startAt;
                    for(var k = startAt - 1; k >= 0; k--) if(gaps[k] > gaps[best] + 0.001f) best = k;
                    target = tries[best];
                }
            }
            hold.CurlGoal[i] = target;
            }
            // eased: opening (getting out of the skin) quicker than closing
            var rate = target < hold.Curl[i] ? 22f : 10f;
            hold.Curl[i] += (target - hold.Curl[i]) * (1 - MathF.Exp(-dt * rate));
            var t = hold.Curl[i];
            if(MathF.Abs(t) < 1e-4f) continue;
            var baseTurn = Quaternion.CreateFromAxisAngle(digitHinge, t * bendA * MathF.PI / 180);
            RotateSubtree(body, pose, a, pivotA, baseTurn, touched);
            if(Read(pose, b, out var bNow, out _))
                RotateSubtree(body, pose, b, bNow, Quaternion.CreateFromAxisAngle(SafeNormal(Vector3.Transform(tipHinge, baseTurn), tipHinge), TipCurl(t) * bendB * MathF.PI / 180), touched);
        }
    }

    // ---------------------------------------------------------------- breast / butt grips, from the example poses
    // (example poses: a character grabbing herself). Stored for the LEFT part
    // (mirrored for the right one) in the body frame: X = the body's left, Y = up, Z = forward. The palm's spot is
    // measured from the part's bone in spine lengths (j_kosi to j_kubi), so it fits any size.
    // Joints: each finger joint's direction in the hand frame (F, N, S) of a right hand (mirrored for the left).
    private sealed record PartGrip(float Width, Vector3 Offset, Vector3 Palm, Vector3 Fingers, Vector3 OthersFingers,
        (string Joint, string Next, Vector3 Way)[] Joints, Vector3 Elbow);   // Elbow: which way it bends (body frame), on yourself

    private static readonly PartGrip BreastGrip = new(0.4533f,
        new(0.1699f, -0.1192f, 0.4197f), new(-0.416f, 0.54f, -0.731f), new(-0.671f, 0.361f, 0.648f),
        new(0f, 1f, 0f),   // someone else's: your fingers point up her chest (you're in front of her)
        new (string, string, Vector3)[] {
            ("j_hito_a", "j_hito_b", new(0.721f, 0.653f, 0.231f)), ("j_hito_b", "iv_hito_c", new(0.266f, 0.959f, 0.103f)),
            ("j_naka_a", "j_naka_b", new(0.729f, 0.649f, 0.218f)), ("j_naka_b", "iv_naka_c", new(0.265f, 0.963f, 0.054f)),
            ("j_kusu_a", "j_kusu_b", new(0.738f, 0.647f, 0.19f)), ("j_kusu_b", "iv_kusu_c", new(0.242f, 0.969f, -0.053f)),
            ("j_ko_a", "j_ko_b", new(0.721f, 0.673f, 0.162f)), ("j_ko_b", "iv_ko_c", new(0.34f, 0.939f, -0.056f)),
            ("j_oya_a", "j_oya_b", new(0.76f, 0.326f, -0.563f)),
        }, new(0.436f, -0.516f, -0.737f));

    // the balls: cupped from below - the palm up under the ball, the fingers round its front-bottom (someone else's:
    // your fingers pointing back between their legs, you're in front of them)
    private static readonly PartGrip BallsGrip = new(0.4533f,
        new(0.0f, -0.045f, 0.015f), new(0f, 0.97f, -0.24f), new(0f, 0.1f, 0.99f),
        new(0f, 0.15f, -0.99f),
        new (string, string, Vector3)[] {
            ("j_hito_a", "j_hito_b", new(0.93f, 0.36f, 0.05f)), ("j_hito_b", "iv_hito_c", new(0.6f, 0.8f, 0.02f)),
            ("j_naka_a", "j_naka_b", new(0.94f, 0.34f, 0.02f)), ("j_naka_b", "iv_naka_c", new(0.58f, 0.81f, 0.0f)),
            ("j_kusu_a", "j_kusu_b", new(0.94f, 0.33f, -0.03f)), ("j_kusu_b", "iv_kusu_c", new(0.6f, 0.8f, -0.03f)),
            ("j_ko_a", "j_ko_b", new(0.93f, 0.35f, -0.08f)), ("j_ko_b", "iv_ko_c", new(0.62f, 0.78f, -0.05f)),
            ("j_oya_a", "j_oya_b", new(0.76f, 0.33f, -0.56f)),
        }, new(0.3f, -0.9f, -0.3f));

    private static readonly PartGrip ButtGrip = new(0.4533f,
        new(0.108f, -0.232f, -0.075f), new(-0.141f, 0.989f, -0.036f), new(-0.254f, -0.001f, 0.967f),
        new(0f, -1f, 0f),   // someone else's: your fingers point down their cheek
        new (string, string, Vector3)[] {
            ("j_hito_a", "j_hito_b", new(0.985f, 0.149f, -0.092f)), ("j_hito_b", "iv_hito_c", new(0.864f, 0.496f, -0.084f)),
            ("j_naka_a", "j_naka_b", new(0.993f, 0.119f, 0.029f)), ("j_naka_b", "iv_naka_c", new(0.73f, 0.683f, 0.027f)),
            ("j_kusu_a", "j_kusu_b", new(0.992f, 0.087f, 0.093f)), ("j_kusu_b", "iv_kusu_c", new(0.754f, 0.653f, 0.079f)),
            ("j_ko_a", "j_ko_b", new(0.988f, 0.128f, 0.092f)), ("j_ko_b", "iv_ko_c", new(0.79f, 0.608f, 0.082f)),
            ("j_oya_a", "j_oya_b", new(0.759f, 0.339f, -0.556f)),
        }, new(0.307f, -0.896f, -0.318f));

    // tuned in game on top of the example poses (side, up, forward cm; turn, tilt, roll; finger, thumb curl; elbow)
    private static readonly float[] ButtBase = { -2.5f, 8.5f, -5.3f, 16.2f, 90f, 20.3f, 0f, 0f, -90f };
    private static readonly float[] BreastBase = new float[Settings.TuneLength];
    private static float[] BaseTune(ZoneKind kind) => kind == ZoneKind.Butt ? ButtBase : BreastBase;

    private const float PartFollow = 0.8f;
    private const float GlideSpeed = 9f;                            // how quickly the hand glides to a new spot (higher: quicker)
    private const float GlideSpring = 15f;                          // (the same for the hand on the skin - a spring's: as quick, smoother)
    private const float HandTurnEase = 16f;                         // how quickly the hand turns to a new way (higher: quicker)
    private const float MaxShoulderTurn = 10f * MathF.PI / 180;
    private const float ShoulderDrop = 0.2f;                        // how much of a downward reach the collarbone follows    // the collarbone turns at most this much
    private const float SlapWindTime = 0.16f, SlapSwingTime = 0.07f, SlapBackTime = 0.45f;   // a slap: the wind-up, the swing in, back to the animation
    private const float SlapWindBack = 0.24f, SlapWindUp = 0.10f;   // (wound up: the palm this far back off the spot, and up)
    private const float ReachTime = 0.25f, ReleaseTime = 0.6f;     // seconds to take hold / to go back to the animation
    private const float PalmThickness = 0.013f, FingerThickness = 0.008f;   // palm / finger bone line to its skin, model units
    private const float SkinTouch = 0.002f;                                  // the hand's own skin this far off the part's
    private readonly HashSet<int> singleBone = new();
    private readonly List<Vector3> handPoints = new();   // how much of the part's bone turn the hand follows

    private static PartGrip? PartGripFor(ZoneKind kind) => kind switch {
        ZoneKind.Breasts => BreastGrip, ZoneKind.Butt => ButtGrip, ZoneKind.Balls => BallsGrip, _ => null,
    };

    /// <summary>Hands only grab these (the rest: the normal grab).</summary>
    private static bool HandsGrab(ZoneDef def) => def.Kind is ZoneKind.Breasts or ZoneKind.Butt or ZoneKind.Skin or ZoneKind.Hand or ZoneKind.Penis
        or ZoneKind.Ears or ZoneKind.Tail or ZoneKind.Balls;

    /// <summary>A part's bone and its body's frame (world): left, up, forward, and the width the grip is measured in.</summary>
    private bool PartFrame(nint actor, ZoneDef def, out Vector3 anchor, out Vector3 left, out Vector3 up, out Vector3 forward, out float width) {
        anchor = left = up = forward = default; width = 0;
        if(!Root(actor, out var at, out var turn, out var scale)) return false;
        var body = BodyFor(actor);
        Vector3 World(Vector3 model) => at + Vector3.Transform(model * scale, turn);
        var breasts = def.Kind == ZoneKind.Breasts;
        if(!ModelPoint(actor, body, def.Bone, out var bone) ||
            !ModelPoint(actor, body, breasts ? "j_ude_a_l" : "j_asi_a_l", out var l) || !ModelPoint(actor, body, breasts ? "j_ude_a_r" : "j_asi_a_r", out var r) ||
            !ModelPoint(actor, body, breasts ? "j_sebo_c" : "j_kosi", out var low) || !ModelPoint(actor, body, breasts ? "j_kubi" : "j_sebo_a", out var high) ||
            !ModelPoint(actor, body, "j_kosi", out var pelvis) || !ModelPoint(actor, body, "j_kubi", out var neck)) return false;
        anchor = World(bone);
        width = Vector3.Distance(World(pelvis), World(neck));   // the spine: the size the grip is measured in
        var across = World(l) - World(r);
        if(width < 1e-4f || across.LengthSquared() < 1e-8f) return false;
        left = Vector3.Normalize(across);
        var rise = World(high) - World(low);
        up = SafeNormal(rise - left * Vector3.Dot(rise, left), Vector3.UnitY);
        forward = Vector3.Cross(left, up);
        return true;
    }

    // the thumb opened wide, in the hand frame (right hand): forward, off the palm, out to the side
    private static readonly Vector3 ThumbOpen = Vector3.Normalize(new(0.5f, -0.1f, -0.86f));

    private readonly List<Target> scratch = new();

    /// <summary>One part's circle (centre, outward...) on a character, whatever the part toggles say.</summary>
    private bool TargetFor(nint actor, int zone, out Target target) {
        target = default;
        if(!CameraPosition(out var camera)) return false;
        scratch.Clear();
        AddTargets(actor, camera, scratch, everything: true);
        foreach(var t in scratch) if(t.Zone == zone) { target = t; return true; }
        return false;
    }

    private static bool ToSelfModel(nint actor, Vector3 world, out Vector3 local) {
        local = default;
        if(!Root(actor, out var at, out var turn, out var scale)) return false;
        local = Vector3.Transform(world - at, Quaternion.Inverse(turn)) / scale;
        return true;
    }

    /// <summary>Can that hand get its wrist near <paramref name="world"/>? (shoulder to point, against arm length)</summary>
    private bool HandReaches(nint actor, int side, Vector3 world, out float reach, out float distance) {
        reach = distance = 0;
        var body = HandBody(actor);
        var s = SideName[side];
        if(!ModelPoint(actor, body, $"j_ude_a_{s}", out var shoulder) || !ModelPoint(actor, body, $"j_ude_b_{s}", out var elbow) ||
            !ModelPoint(actor, body, $"j_te_{s}", out var wrist) || !ToSelfModel(actor, world, out var local)) return false;
        reach = Vector3.Distance(shoulder, elbow) + Vector3.Distance(elbow, wrist);
        distance = Vector3.Distance(shoulder, local);
        // a little slack: the palm sits past the wrist - and as far past your arm's length as a held spot can get before
        // the hand lets go (a hair less, so it doesn't take hold and let go straight away): grabbing reaches as far as holding
        if(distance <= reach * GrabStretch + 0.06f) return true;
        // (out of the arm's reach as you stand - but the legs take you to it: stepped in, crouched, down on the knees - KissLegs.cs;
        // anything from the floor up to as high as the hand goes, not much more than half your height off)
        if(!config.GrabCrouchOn || SelfRiding()) return false;
        var size = shoulder.Y / 1.29f;
        var flat = MathF.Sqrt(local.X * local.X + local.Z * local.Z);
        return size > 0.1f && local.Y > -0.15f * size && local.Y < shoulder.Y + reach && flat <= reach * 0.9f + 0.35f * size;   // (bowed over, down on the knees: that much further forward - nobody's slid over to it)
    }

    /// <summary>How far past your arm's length you can take hold (times its length): the let-go distance, a hair less.</summary>
    private float GrabStretch => 1 + MathF.Max(0, config.LetGoPast / 100f - 0.05f);

    // ---------------------------------------------------------------- posing (render hook)

    private static unsafe int[] Subtree(Body body, hkaPose* pose, int root) {
        if(body.Subtrees.TryGetValue(root, out var cached)) return cached;
        var parents = pose->Skeleton->ParentIndices;
        var list = new List<int> { root };
        // bones come after their parents, so one pass collects every descendant
        var inTree = new HashSet<int> { root };
        for(var i = root + 1; i < parents.Length; i++)
            if(inTree.Contains(parents[i])) { inTree.Add(i); list.Add(i); }
        return body.Subtrees[root] = list.ToArray();
    }

    /// <summary>Turns a bone and everything hanging off it round <paramref name="pivot"/> (model space).</summary>
    private static unsafe void RotateSubtree(Body body, hkaPose* pose, int root, Vector3 pivot, Quaternion turn, HashSet<int> touched) {
        if(turn == Quaternion.Identity) return;
        foreach(var index in Subtree(body, pose, root)) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            touched.Add(index);
            var at = pivot + Vector3.Transform(ToVector(bone->Translation) - pivot, turn);
            bone->Translation.X = at.X; bone->Translation.Y = at.Y; bone->Translation.Z = at.Z;
            var rotation = Quaternion.Normalize(turn * new Quaternion(bone->Rotation.X, bone->Rotation.Y, bone->Rotation.Z, bone->Rotation.W));
            bone->Rotation.X = rotation.X; bone->Rotation.Y = rotation.Y; bone->Rotation.Z = rotation.Z; bone->Rotation.W = rotation.W;
        }
    }

    /// <summary>Rolls the upper arm round its own length so the inside of the elbow (its front, from the skeleton's
    /// rest pose: the side facing forward there) faces the way the forearm goes.</summary>
    private unsafe void AlignElbow(Body body, hkaPose* pose, int upper, int fore, Vector3 shoulder, Vector3 elbow, Vector3 reached, HashSet<int> touched) {
        var axis = elbow - shoulder;
        if(axis.LengthSquared() < 1e-8f) return;
        axis = Vector3.Normalize(axis);
        var bendTo = reached - elbow;
        bendTo -= axis * Vector3.Dot(bendTo, axis);
        if(bendTo.LengthSquared() < 1e-6f) return;   // (straight: no bend to line up with)
        // the elbow's inside in the upper arm's own space (rest pose: forward, across the arm)
        var key = ((nint)pose->Skeleton, upper);
        if(!elbowFront.TryGetValue(key, out var front)) {
            var restUpper = RestTransform(pose, upper);
            var restFore = RestTransform(pose, fore);
            var restAxis = SafeNormal(restFore.At - restUpper.At, -Vector3.UnitY);
            var forward = Vector3.UnitZ - restAxis * Vector3.Dot(Vector3.UnitZ, restAxis);
            front = Vector3.Transform(SafeNormal(forward, Vector3.UnitZ), Quaternion.Inverse(restUpper.Turn));
            elbowFront[key] = front;
        }
        if(!Read(pose, upper, out _, out var turnNow)) return;
        var frontNow = Vector3.Transform(front, turnNow) * (config.ElbowFlip ? -1 : 1);
        frontNow -= axis * Vector3.Dot(frontNow, axis);
        if(frontNow.LengthSquared() < 1e-8f) return;
        Vector3 a = Vector3.Normalize(frontNow), b = Vector3.Normalize(bendTo);
        var roll = MathF.Atan2(Vector3.Dot(Vector3.Cross(a, b), axis), Vector3.Dot(a, b));
        RotateSubtree(body, pose, upper, shoulder, Quaternion.CreateFromAxisAngle(axis, roll), touched);
    }

    private readonly Dictionary<(nint Skeleton, int Bone), Vector3> elbowFront = new();

    private static unsafe bool Read(hkaPose* pose, int index, out Vector3 at, out Quaternion rotation) {
        at = default; rotation = Quaternion.Identity;
        if(index < 0 || pose == null) return false;
        // only read, when the skeleton's in sync (the "access" call is for changing a bone: it marks it changed - from
        // the UI, on someone else's hands while picking, that disturbed what Customize+ and the bone update saw next)
        if(pose->ModelInSync != 0 && PeekModel(pose, index, out var peeked)) {
            at = ToVector(peeked.Translation);
            rotation = new Quaternion(peeked.Rotation.X, peeked.Rotation.Y, peeked.Rotation.Z, peeked.Rotation.W);
            return float.IsFinite(rotation.W);
        }
        var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
        if(bone == null) return false;
        at = ToVector(bone->Translation);
        rotation = new Quaternion(bone->Rotation.X, bone->Rotation.Y, bone->Rotation.Z, bone->Rotation.W);
        return true;
    }

    /// <summary>The shortest turn taking direction <paramref name="from"/> to <paramref name="to"/>.</summary>
    private static Quaternion FromTo(Vector3 from, Vector3 to) {
        if(from.LengthSquared() < 1e-10f || to.LengthSquared() < 1e-10f) return Quaternion.Identity;
        from = Vector3.Normalize(from); to = Vector3.Normalize(to);
        var dot = Vector3.Dot(from, to);
        if(dot > 0.99999f) return Quaternion.Identity;
        if(dot < -0.99999f) {
            var axis = Vector3.Cross(from, Vector3.UnitX);
            if(axis.LengthSquared() < 1e-6f) axis = Vector3.Cross(from, Vector3.UnitY);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
        }
        var cross = Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(cross, 1 + dot));
    }

    /// <summary>The palm's facing (model space), from the knuckles: out of the palm, the way the fingers curl.</summary>
    private unsafe bool PalmNormal(Body body, hkaPose* pose, int side, out Vector3 normal, out Vector3 fingers, out Vector3 palmCentre) {
        normal = fingers = palmCentre = default;
        var s = SideName[side];
        if(!Read(pose, BoneIndex(body, pose, $"j_te_{s}"), out var wrist, out _) ||
            !Read(pose, BoneIndex(body, pose, $"j_naka_a_{s}"), out var middle, out _) ||
            !Read(pose, BoneIndex(body, pose, $"j_hito_a_{s}"), out var index, out _) ||
            !Read(pose, BoneIndex(body, pose, $"j_ko_a_{s}"), out var little, out _)) return false;
        fingers = middle - wrist;
        var n = Vector3.Cross(fingers, index - little);
        if(n.LengthSquared() < 1e-10f) return false;
        normal = Vector3.Normalize(n) * (side == 0 ? 1 : -1) * (config.FlipPalm ? -1 : 1);
        palmCentre = Vector3.Lerp(wrist, middle, 0.6f);
        return true;
    }

    /// <summary>Puts a bone and everything under it back in the skeleton's own rest pose, hanging off its parent as it
    /// is now - so the hand and fingers ignore whatever the animation does with them.</summary>

    /// <summary>Your Customize+ size on a hand (its own change, as measured), as one number; 1 if none.</summary>
    private unsafe float HandGrowNow(nint actor, Body body, hkaPose* pose, int side) {
        var local = BodyFor(actor).LocalDelta;
        var index = BoneIndex(body, pose, $"j_te_{SideName[side]}");
        if(local == null || index < 0 || index >= local.Length) return 1;
        var m = local[index];
        var size = new Vector3(new Vector3(m.M11, m.M12, m.M13).Length(), new Vector3(m.M21, m.M22, m.M23).Length(), new Vector3(m.M31, m.M32, m.M33).Length());
        var grow = (size.X + size.Y + size.Z) / 3;
        return float.IsFinite(grow) ? Math.Clamp(grow, 0.5f, 2f) : 1;
    }

    /// <summary>A bone's turn at the skeleton's rest (model space): its parents' rest turns and its own, all the way up.</summary>
    private static unsafe bool ReferenceModelTurn(hkaPose* pose, int index, out Quaternion turn) {
        turn = Quaternion.Identity;
        if(pose == null || pose->Skeleton == null || index < 0) return false;
        var parents = pose->Skeleton->ParentIndices;
        var reference = pose->Skeleton->ReferencePose;
        if(index >= reference.Length) return false;
        for(var i = index; i >= 0 && i < reference.Length; i = parents[i]) {
            var local = reference[i].Rotation;
            turn = Quaternion.Normalize(new Quaternion(local.X, local.Y, local.Z, local.W) * turn);
        }
        return float.IsFinite(turn.W);
    }

    private static unsafe void ResetToReference(Body body, hkaPose* pose, int root, HashSet<int> touched, float rootGrow = 1) {
        // only the TURNS go back to the skeleton's rest: each bone's place against its parent (its length) and its size
        // stay as they are (the animation's, the body's, Customize+'s) - set from the rest too, the fingers came out
        // shorter and the palm bigger than drawn
        var parents = pose->Skeleton->ParentIndices;
        var reference = pose->Skeleton->ReferencePose;
        var tree = Subtree(body, pose, root);
        // (each bone against its parent as they are now - read all before any is moved)
        var kept = new Dictionary<int, (Vector3 At, Vector3 Scale)>(tree.Length);
        foreach(var index in tree) {
            int parentIndex = parents[index];
            if(parentIndex < 0 || index >= reference.Length) continue;
            var parent = BoneAt(pose, parentIndex, hkaPose.PropagateOrNot.DontPropagate);
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(parent == null || bone == null) continue;
            var parentTurn = new Quaternion(parent->Rotation.X, parent->Rotation.Y, parent->Rotation.Z, parent->Rotation.W);
            var parentScale = Vector3.Max(ToVector(parent->Scale), new Vector3(1e-4f));
            var at = Vector3.Transform(ToVector(bone->Translation) - ToVector(parent->Translation), Quaternion.Inverse(parentTurn)) / parentScale;
            kept[index] = (at, ToVector(bone->Scale) / parentScale);
        }
        foreach(var index in tree) {
            if(!kept.TryGetValue(index, out var own)) continue;
            var parent = BoneAt(pose, parents[index], hkaPose.PropagateOrNot.DontPropagate);
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(parent == null || bone == null) continue;
            var local = reference[index];
            var parentTurn = new Quaternion(parent->Rotation.X, parent->Rotation.Y, parent->Rotation.Z, parent->Rotation.W);
            var parentScale = ToVector(parent->Scale);
            var at = ToVector(parent->Translation) + Vector3.Transform(own.At * parentScale, parentTurn);
            var turn = Quaternion.Normalize(parentTurn * new Quaternion(local.Rotation.X, local.Rotation.Y, local.Rotation.Z, local.Rotation.W));
            var scale = parentScale * own.Scale * (index == root ? rootGrow : 1);
            if(!float.IsFinite(at.X) || !float.IsFinite(scale.X)) continue;
            bone->Translation.X = at.X; bone->Translation.Y = at.Y; bone->Translation.Z = at.Z;
            bone->Rotation.X = turn.X; bone->Rotation.Y = turn.Y; bone->Rotation.Z = turn.Z; bone->Rotation.W = turn.W;
            bone->Scale.X = scale.X; bone->Scale.Y = scale.Y; bone->Scale.Z = scale.Z;
            touched.Add(index);
        }
    }

    private bool handsCheapNow;                 // (the hands being posed right now: a pair's, some way off - without the fine work)
    private Vector2 viewAt, viewSize;           // (the screen, as the UI last had it)
    private const float HandsFullWithin = 10f;  // metres from the camera: nearer, hands are posed in full
    private const float HandsOffBeyond = 25f;   // ...and further than this, not at all

    /// <summary>How much of someone's hands is posed this frame: 0 in full, 1 without the fine work, 2 not at all - by
    /// how far from the camera they and what they hold are, and whether any of it is on the screen. Yours, and anything
    /// on you: always in full.</summary>
    private unsafe int HandsDetail(nint actor, HandHold?[] set) {
        if(!CameraPosition(out var camera) || viewSize.X < 1 || viewSize.Y < 1) return 0;
        var me = SelfActor()?.Address ?? 0;
        var nearest = float.MaxValue;
        var seen = false;
        for(var i = -1; i < 2; i++) {
            var who = i < 0 ? actor : set[i]?.Actor ?? 0;
            if(who == 0 || (i >= 0 && who == actor)) continue;
            if(who == me && me != 0) return 0;
            if(!Root(who, out var at, out _, out var scale)) continue;
            var size = MathF.Max(scale.Y, 0.3f);
            var middle = at + Vector3.UnitY * (0.9f * size);
            var away = Vector3.Distance(camera, middle);
            nearest = MathF.Min(nearest, away);
            if(seen) continue;
            // (on the screen: a round shape their whole body's in, anywhere on it - right by the camera: yes)
            var around = 1.8f * size;
            if(away < around + 1f) { seen = true; continue; }
            if(!GameGui.WorldToScreen(middle, out var screen, out _)) continue;   // (behind the camera)
            var sideways = SafeNormal(Vector3.Cross(SafeNormal(middle - camera, Vector3.UnitZ), Vector3.UnitY), Vector3.UnitX);
            if(!GameGui.WorldToScreen(middle + sideways * around, out var edge, out _) || !float.IsFinite(screen.X + screen.Y + edge.X + edge.Y)) { seen = true; continue; }
            var wide = Vector2.Distance(screen, edge);
            seen = screen.X > viewAt.X - wide && screen.X < viewAt.X + viewSize.X + wide && screen.Y > viewAt.Y - wide && screen.Y < viewAt.Y + viewSize.Y + wide;
        }
        if(nearest == float.MaxValue) return 0;   // (nothing to go by: as ever)
        if(!seen || nearest > HandsOffBeyond) return 2;
        return nearest > HandsFullWithin ? 1 : 0;
    }

    private unsafe void ApplyHands() {
        for(var i = 0; i < 2; i++) handDebug[i].Valid = false;
        handsPosedNow.Clear();
        var followed = new List<nint>();
        if(AnyHand) {
            var self = SelfActor();
            if(self == null) hands[0] = hands[1] = null;
            else using(Time("hands: yours")) ApplyHandSet(self.Address, hands, true, followed, true);
        }
        // paired players' hands (sync): the same, on their characters
        // (off the screen or far from the camera: not posed at all; some way off: posed, without the fine work - the
        // fingers wrapped, the hand stuck to the skin's own points. Anything with you in it: always in full)
        foreach(var remote in remotes.Values)
            if(remote.Owner != 0 && (remote.Hands[0] != null || remote.Hands[1] != null) && HandsDetail(remote.Owner, remote.Hands) is var detail and < 2)
                using(Time("hands: pairs'")) {
                    handsCheapNow = detail == 1;
                    try { ApplyHandSet(remote.Owner, remote.Hands, false, followed, true); } finally { handsCheapNow = false; }
                }
        // hands being held: their arms come to meet the hand holding them
        using(Time("hands: partners find")) UpdatePartners();
        foreach(var (who, set) in partners)
            if((set[0] != null || set[1] != null) && HandsDetail(who, set) is var detail and < 2)
                using(Time("hands: held ones' arms")) {
                    handsCheapNow = detail == 1;
                    try { ApplyHandSet(who, set, false, followed); } finally { handsCheapNow = false; }
                }
        // ...and look at you (off for now - to be picked up again: see HeadLook.cs)
        if(HeadLookOn) UpdateHeadLooks();
        if(followed.Count == 0) return;
        // the bones as we leave them (the hands' owners, and whoever is held): compared with how they're drawn, for Customize+ & co
        using(Time("hands: C+ record")) foreach(var a in followed) RecordPre(a);
        deltaActors = followed.ToArray();
    }

    /// <summary>Poses one character's arms and hands onto what they hold. <paramref name="local"/>: yours (the debug
    /// overlay is drawn for these).</summary>
    private unsafe void ApplyHandSet(nint actor, HandHold?[] hands, bool local, List<nint> followed, bool legs = false) {
        var pose = Pose(actor, out _);
        if(pose == null || pose->ModelInSync == 0 || !Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return;
        var body = HandBody(actor);
        var dt = lastDt;
        // put back what the game had, if it didn't pose the arms again since our last change (a frozen pose)
        var touched = new HashSet<int>();
        var starts = new Dictionary<int, hkQsTransformf>();
        for(var side = 0; side < 2; side++) {
            if(hands[side] == null) continue;
            var upper = BoneIndex(body, pose, $"j_ude_a_{SideName[side]}");
            if(upper < 0) { hands[side] = null; continue; }
            // (from the collarbone down - it's turned toward the reach too, so it eases back with the arm on letting go)
            foreach(var index in Subtree(body, pose, ArmTop(body, pose, side, upper))) {
                var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
                if(bone == null) continue;
                var start = StartOf(body, index, *bone);
                *bone = start;
                starts[index] = start;
            }
        }
        // (a grab too low or too far for the arms: the legs first - stepped in, crouched, down on the knees, as for a kiss: KissLegs.cs)
        if(legs) HandsLegs(actor, body, pose, hands, rootAt, rootTurn, rootScale);
        Vector3 ToWorld(Vector3 model) => rootAt + Vector3.Transform(model * rootScale, rootTurn);
        var bodyUp = Vector3.UnitY;
        if(Read(pose, BoneIndex(body, pose, "j_kosi"), out var pelvis, out _) && Read(pose, BoneIndex(body, pose, "j_sebo_c"), out var chest, out _))
            bodyUp = SafeNormal(chest - pelvis, Vector3.UnitY);

        for(var side = 0; side < 2; side++) {
            var hold = hands[side];
            if(hold == null) continue;
            // a slap: wound up (the hand drawn back, up and out), then swung in hard - the hit - and straight back
            if(hold.Slap && !hold.SlapHit) {
                hold.SlapT += dt;
                hold.Weight = SmoothStep(Math.Clamp(hold.SlapT / SlapWindTime, 0, 1));
            } else hold.Weight = Math.Clamp(hold.Weight + (hold.Releasing || hold.Away ? -dt / (hold.Slap ? SlapBackTime : ReleaseTime) : dt / ReachTime), 0, 1);   // (eased: see the blend)
            if(hold.Slap && !hold.SlapHit && hold.SlapT >= SlapWindTime + SlapSwingTime) {
                hold.SlapHit = true;
                hold.Releasing = true;
                try { hold.SlapImpact?.Invoke(); } catch(Exception ex) { Log.Warning($"[hands] the slap's hit failed ({ex.Message})"); }
                hold.SlapImpact = null;
            }
            var s = SideName[side];
            int upper = BoneIndex(body, pose, $"j_ude_a_{s}"), fore = BoneIndex(body, pose, $"j_ude_b_{s}"), hand = BoneIndex(body, pose, $"j_te_{s}");
            if(!Read(pose, upper, out var shoulder, out _) || !Read(pose, fore, out _, out _) || !Read(pose, hand, out _, out _)) {
                if(local) Log.Warning($"[hands] hand dropped (side {side}): its arm bones couldn't be read");
                hands[side] = null;
                continue;
            }
            wrapHold = null;   // (see below: no other hand's wrapping carried over)
            tubeOn = contactOn = false;
            if(hold.Leash) {
                // a leash: the arm as animated, the hand closed round the handle (the leash follows the hand)
                GripFingersPose(body, pose, side, touched, 0.1f);
                if(PalmNormal(body, pose, side, out _, out _, out var leashPalm))
                    hold.IntendedPalm = rootAt + Vector3.Transform(leashPalm * rootScale, rootTurn);
                var lw = SmoothStep(hold.Weight);
                if(lw < 0.999f)
                    foreach(var index in Subtree(body, pose, ArmTop(body, pose, side, upper))) {
                        if(!touched.Contains(index) || !starts.TryGetValue(index, out var from)) continue;
                        var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
                        if(bone != null) *bone = Blend(from, *bone, lw);
                    }
                if(hold.Releasing && hold.Weight <= 0) hands[side] = null;
                continue;
            }
            // Customize+ & co change your arm / hand after us. Their turns are cancelled bone by bone at the end; their
            // sizes and shifts stay (your profile's bigger hand / longer arm) - so the hand is aimed through what they do
            // to it: how it was drawn last frame against how we posed it (its size, and where the arm's sizes put it)
            var cancelling = config.CancelArmChanges && BodyFor(actor).LocalDelta != null;
            Matrix4x4 handDelta;
            if(!cancelling) handDelta = DeltaOf(BodyFor(actor), hand);   // (measured on your character's own record, same skeleton)
            else handDelta = hold.HasWantedHand && DrawnNow(BodyFor(actor), hand, out var drawnHand) && Matrix4x4.Invert(hold.WantedHand, out var wantedUndo)
                ? wantedUndo * drawnHand : Matrix4x4.Identity;
            if(!float.IsFinite(handDelta.M11) || !float.IsFinite(handDelta.M41)) handDelta = Matrix4x4.Identity;
            // (the hand's size as drawn, for the palm's and fingers' thickness)
            var handGrow = Math.Clamp((new Vector3(handDelta.M11, handDelta.M12, handDelta.M13).Length() + new Vector3(handDelta.M21, handDelta.M22, handDelta.M23).Length() +
                new Vector3(handDelta.M31, handDelta.M32, handDelta.M33).Length()) / 3, 0.5f, 2f);
            if(!float.IsFinite(handGrow)) handGrow = 1;
            // where the palm should go (own model space): just off the surface, facing it
            var surface = Vector3.Transform(hold.SurfaceWorld - rootAt, Quaternion.Inverse(rootTurn)) / rootScale;
            var outward = SafeNormal(Vector3.Transform(hold.OutwardWorld, Quaternion.Inverse(rootTurn)), -Vector3.UnitZ);
            var handDistance = hold.Distance(config);
            var palmTarget = surface + outward * (0.03f + handDistance);
            // where the fingers point: round the part from its body's "up", by the part's finger angle (flat to the surface);
            // mirrored on the right-hand parts, so 90 always means toward the body's middle
            var def = ZoneDef.All[hold.Zone];
            var partUp = SafeNormal(Vector3.Transform(hold.UpWorld, Quaternion.Inverse(rootTurn)), bodyUp);
            var along = SafeNormal(partUp - outward * Vector3.Dot(partUp, outward), SafeNormal(Vector3.Cross(outward, Vector3.UnitX), Vector3.UnitY));
            var across = Vector3.Cross(outward, along);
            var angle = (def.FingerAngle + config.PalmTurn) * MathF.PI / 180;
            if(def.Bone.EndsWith("_r", StringComparison.Ordinal)) angle = -angle;
            var fingerWay = SafeNormal(along * MathF.Cos(angle) + across * MathF.Sin(angle), along);
            var palmFace = -outward;
            tubeOn = false;
            // the penis: the grip from the animation - round the shaft, palm toward it, fingers wrapped
            var grip = def.Kind == ZoneKind.Penis && hold.HasChain && !hold.Slap;   // (a slap: an open palm against it, not the grip)
            if(grip) {
                // the shaft where the hand is (it follows the hand: see the chain posing)
                var gripPoint = Vector3.Transform(hold.GripPointWorld - rootAt, Quaternion.Inverse(rootTurn)) / rootScale;
                var z = SafeNormal(Vector3.Transform(hold.ShaftDirWorld, Quaternion.Inverse(rootTurn)), Vector3.UnitZ);
                ShaftFrame(hold, rootTurn, z, out var x, out var y);
                var mirror = side == 0 ? -1f : 1f;
                var scaleBy = hold.Size / GripSize;
                palmFace = SafeNormal(x * GripPalm.X * mirror + y * GripPalm.Y + z * GripPalm.Z, palmFace);
                fingerWay = SafeNormal(x * GripFingers.X * mirror + y * GripFingers.Y + z * GripFingers.Z, fingerWay);
                // the tube: the shaft's thickness (the wheel sets it), grown with its bones' scale; the palm sits on it
                tubeOn = true;
                tubeAt = gripPoint;
                tubeDir = z;
                // measured from the character's model when that's done (times how snug), else the thickness setting
                var measured = MeasuredRadius(hold.Actor);
                tubeRadius = (measured > 0 ? measured * config.PenisFit : config.PenisRadius) * hold.ShaftScale / MathF.Max(rootScale.Y, 0.01f);
                fingerThickness = 0.008f * scaleBy * handGrow;
                // the palm sits on the same side of the shaft as in the animation (that side, off the surface by a palm's
                // thickness) - so a thicker shaft only moves it straight out, it never slides round
                var radial = SafeNormal(x * GripOffset.X * mirror + y * GripOffset.Y, -x * mirror);
                // (made for where your arm comes from - in front, behind, the side, above, your own: see ShaftGripFromArm)
                var armGrip = ShaftGripFromArm(hold, side, gripPoint, z, x, y, shoulder, out var armRadial, out var armPalm, out var armFingers);
                if(armGrip) {
                    radial = armRadial;
                    fingerWay = armFingers;
                }
                palmTarget = gripPoint + radial * (tubeRadius + 0.01f * scaleBy + config.PenisHandDistance / MathF.Max(rootScale.Y, 0.01f));
                // (the shaft across the fingers' base, not the palm's middle: there the fingers reach right round it)
                if(armGrip) palmTarget -= fingerWay * GripHandLength(body, pose, side) * GripContact;
                // the palm faces the shaft's middle (flat against it), the fingers carry on round it
                palmFace = -radial;
                surface = gripPoint;
            }
            // an ear / the tail: held like a rope - the palm on it from your side, the fingers wrapped round it
            var looseGrip = !grip && def.Kind is ZoneKind.Ears or ZoneKind.Tail && hold.Loose;
            if(looseGrip && Read(pose, upper, out var looseShoulder, out _)) {
                var gripPoint = Vector3.Transform(hold.GripPointWorld - rootAt, Quaternion.Inverse(rootTurn)) / rootScale;
                var z = SafeNormal(Vector3.Transform(hold.ShaftDirWorld, Quaternion.Inverse(rootTurn)), Vector3.UnitY);
                var toMe = looseShoulder - gripPoint;
                var radial = SafeNormal(toMe - z * Vector3.Dot(toMe, z), SafeNormal(Vector3.Cross(z, Vector3.UnitX), Vector3.UnitZ));
                // the fingers go round it: down if they can (an overhand grip), else toward your middle
                var wrapWay = SafeNormal(Vector3.Cross(z, radial), Vector3.UnitY);
                var downness = Vector3.Dot(wrapWay, -bodyUp);
                if(downness < -0.2f || (MathF.Abs(downness) <= 0.2f && Vector3.Dot(wrapWay, side == 0 ? -Vector3.UnitX : Vector3.UnitX) < 0)) wrapWay = -wrapWay;
                var looseUnit = 1 / MathF.Max(rootScale.Y, 0.01f);
                var looseRadius = (def.Kind == ZoneKind.Tail ? config.TailRadius : config.EarRadius) * hold.Size * looseUnit;
                var looseDepth = (PalmDepth(actor, side) is var pd && pd > 0 ? pd : PalmThickness) * handGrow;
                tubeOn = true;
                tubeAt = gripPoint;
                tubeDir = z;
                tubeRadius = looseRadius;
                fingerThickness = FingerThickness * handGrow;
                palmTarget = gripPoint + radial * (looseRadius + looseDepth);
                palmFace = -radial;
                fingerWay = wrapWay;
                surface = gripPoint + radial * looseRadius;
            } else looseGrip = false;
            // breasts / butt: the hand as in the example poses
            var partGrip = grip || looseGrip ? null : PartGripFor(def.Kind);
            var fallbackShift = Vector3.Zero;
            var partForward = Vector3.UnitZ;   // the grabbed body's forward (your model space)
            Vector3? elbowWay = null;
            float[]? tune = null;
            var mirrorSide = def.Bone.EndsWith("_r", StringComparison.Ordinal) ? -1f : 1f;
            // your hand on your own other side (left hand on the right breast / cheek): the example grip is the other
            // hand's - mirrored over it'd be the wrong way round (the palm turned out, the wrist twisted). Its own shape,
            // flat on the skin, the fingers round the part as in the example poses (TouchPresets: SelfCross...)
            var crossingPart = hold.Actor == actor && def.Kind is ZoneKind.Breasts or ZoneKind.Butt &&
                (def.Bone.EndsWith("_r", StringComparison.Ordinal) ? side == 0 : def.Bone.EndsWith("_l", StringComparison.Ordinal) && side == 1);
            if(partGrip != null && PartFrame(hold.Actor, def, out var anchorWorld, out var leftWorld, out var upWorld, out var forwardWorld, out var widthWorld)) {
                var toModel = Quaternion.Inverse(rootTurn);
                Vector3 lm = Vector3.Transform(leftWorld, toModel), um = Vector3.Transform(upWorld, toModel), fm = Vector3.Transform(forwardWorld, toModel);
                var mirrorPart = def.Bone.EndsWith("_r", StringComparison.Ordinal) ? -1f : 1f;
                Vector3 InBody(Vector3 v) => lm * v.X * mirrorPart + um * v.Y + fm * v.Z;
                var anchor = Vector3.Transform(anchorWorld - rootAt, toModel) / rootScale;
                // the tuned defaults (from testing) plus the sliders on top
                var saved = config.TuneFor(def.Kind);
                var baseTune = BaseTune(def.Kind);
                tune = new float[saved.Length];
                // (the tuning is for grabbing yourself - someone else's part: the grip from their body, untuned)
                if(hold.Actor == actor && !crossingPart)
                    for(var i = 0; i < tune.Length; i++) tune[i] = saved[i] + (i < baseTune.Length ? baseTune[i] : 0);
                // tuning: cm on a usual body (spine about 0.35 m)
                var offset = partGrip.Offset + new Vector3(tune[0], tune[1], tune[2]) / 100f / 0.35f * partGrip.Width / 0.4533f;
                var k = widthWorld / partGrip.Width / MathF.Max(rootScale.Y, 0.01f);
                palmFace = SafeNormal(InBody(partGrip.Palm), palmFace);
                fingerWay = SafeNormal(InBody(hold.Actor == actor ? partGrip.Fingers : partGrip.OthersFingers), fingerWay);
                if(crossingPart && PartShapeFor(def.Kind, false, 0, true) is { } crossShape) {
                    // (the palm on the part's middle, facing it - flattened onto the skin below; the fingers as posed)
                    palmFace = SafeNormal(InBody(partGrip.Palm * new Vector3(-1, 1, 1)), palmFace);   // (from its inner side, not the outer)
                    fingerWay = SafeNormal(InBody(crossShape.Dir), fingerWay);
                }
                // the wheel / hand distance setting: closer or further than the example (3 cm = as in it)
                // the wheel / hand distance: the butt moves forward / back (+ = back, away from it), the breasts off the palm
                var away = def.Kind == ZoneKind.Butt ? -fm : -palmFace;
                var palmFromBone = InBody(offset) * k;
                fallbackShift = away * handDistance / MathF.Max(rootScale.Y, 0.01f);   // (the wheel, off the skin)
                partForward = fm;
                // the part pulled / jiggling: the hand moves the way the part's own bone does (its slide is already in the
                // bone's spot; its turn and swell carried here) - a bit less than the bone, as the skin only partly follows it
                if(bodies.TryGetValue(hold.Actor, out var partBody) && partBody.Springs[hold.Zone] is { } partSpring &&
                    Root(hold.Actor, out _, out var partTurn, out _)) {
                    var turnInMine = Quaternion.Normalize(toModel * partTurn * partSpring.Rotation * Quaternion.Inverse(partTurn) * rootTurn);
                    palmFromBone = Vector3.Transform(palmFromBone, Quaternion.Slerp(Quaternion.Identity, turnInMine, PartFollow)) *
                        (1 + partSpring.Bulge * PartFollow);
                }
                palmTarget = anchor + palmFromBone;
                surface = anchor;
                if(hold.Actor == actor && !crossingPart) elbowWay = InBody(partGrip.Elbow);   // (across: the examples' elbow - ArmPoses.cs)
                // tuning: turn (round the palm's facing), tilt (fingers toward / away from it), roll (round the fingers) -
                // mirrored on the right-hand parts so both sides tune alike
                var sideAxis = SafeNormal(Vector3.Cross(palmFace, fingerWay), Vector3.UnitX);
                const float rad = MathF.PI / 180;
                var adjust = Quaternion.CreateFromAxisAngle(palmFace, tune[3] * rad * mirrorSide) *
                    Quaternion.CreateFromAxisAngle(sideAxis, tune[4] * rad) *
                    Quaternion.CreateFromAxisAngle(SafeNormal(fingerWay, Vector3.UnitY), tune[5] * rad * mirrorSide);
                palmFace = Vector3.Normalize(Vector3.Transform(palmFace, adjust));
                fingerWay = Vector3.Normalize(Vector3.Transform(fingerWay, adjust));
            } else partGrip = null;
            // onto the real mesh, followed exactly this frame: the palm on it (its own skin's depth off it), flat to it;
            // the fingers then curl until they touch it. Nothing eased or nudged - it's where the mesh is.
            contactOn = false;
            var onSkin = false;
            var unit = 1 / MathF.Max(rootScale.Y, 0.01f);
            var wheel = (def.Kind == ZoneKind.Butt ? 0 : handDistance) * unit;   // the butt's wheel slides the spot instead
            var measuredDepth = PalmDepth(actor, side);
            var palmDepth = (measuredDepth > 0 ? measuredDepth : PalmThickness) * handGrow;
            var touch = def.Kind == ZoneKind.Skin;   // resting on the skin anywhere: flat on it, nothing pulled
            hold.OwnBody = hold.Actor == actor;
            // holding hands: both hands meet between you, as in the example (their arm comes too - see the partners)
            // (holding both hands: face to face - each pair of hands between you on its side)
            // (which way of holding them: /slappy cpose - HoldPoses.cs)
            var meetFacing = def.Kind == ZoneKind.Hand && FacingPair(actor, hold.Actor);
            var meetKind = def.Kind == ZoneKind.Hand ? HoldKindFor(actor, hold.Actor, meetFacing) : -1;
            (string Joint, Quaternion K)[]? meetShape = null;
            Vector3 meetPalm = default, meetFace = default, meetFingers = default;
            bool met = false, meetLead = false;
            if(def.Kind == ZoneKind.Hand) {
                if(meetKind >= 0) met = PoseMeet(meetKind, actor, side, hold.Actor, ZoneDef.HandSideOf(hold.Zone), out meetPalm, out meetFace, out meetFingers, out meetLead, out meetShape);
                if(!met) {
                    meetShape = null;
                    met = meetFacing
                        ? FaceMeet(actor, side, hold.Actor, ZoneDef.HandSideOf(hold.Zone), out meetPalm, out meetFace, out meetFingers, out meetLead)
                        : HandMeet(actor, side, hold.Actor, ZoneDef.HandSideOf(hold.Zone), out meetPalm, out meetFace, out meetFingers, out meetLead);
                }
            }
            if(met) {
                var toMineMeet = Quaternion.Inverse(rootTurn);
                palmTarget = Vector3.Transform(meetPalm - rootAt, toMineMeet) / rootScale;
                palmFace = SafeNormal(Vector3.Transform(meetFace, toMineMeet), palmFace);
                fingerWay = SafeNormal(Vector3.Transform(meetFingers, toMineMeet), fingerWay);
                surface = palmTarget;
                onSkin = true;
                hold.MeetLead = meetLead;
                hold.MeetShape = meetShape;
                hold.MeetOnBody = meetShape != null && meetKind >= 0 && HoldKinds[meetKind].OnBody;
            }
            if(config.SnapToSkin && (grip || partGrip != null || touch) && skins.TryGetValue(hold.Actor, out var skinCloud) && skinCloud.Done &&
                Root(hold.Actor, out var tAt, out var tTurn, out var tScale)) {
                var toMineTurn = Quaternion.Inverse(rootTurn);
                Vector3 ToMine(Vector3 targetModel) => Vector3.Transform(tAt + Vector3.Transform(targetModel * tScale, tTurn) - rootAt, toMineTurn) / rootScale;
                Vector3 TurnToMine(Vector3 targetDir) => Vector3.Transform(Vector3.Transform(targetDir, tTurn), toMineTurn);
                Vector3 FromMine(Vector3 mine) => Vector3.Transform(rootAt + Vector3.Transform(mine * rootScale, rootTurn) - tAt, Quaternion.Inverse(tTurn)) / tScale;
                if(grip) {
                    // the penis: its cross-section where the hand is, from the skin points that far along it
                    if(PenisRing(hold, skinCloud, out var ringCentre, out var ringAxis, out var ringRadius)) {
                        tubeAt = ToMine(ringCentre);
                        tubeDir = SafeNormal(TurnToMine(ringAxis), tubeDir);
                        tubeRadius = ringRadius * tScale.Y / MathF.Max(rootScale.Y, 0.01f);
                        var shaftZ = tubeDir;
                        ShaftFrame(hold, rootTurn, shaftZ, out var shaftX, out var shaftY);
                        var gripMirror = side == 0 ? -1f : 1f;
                        // the palm on the same side of it as in the animation, flat against it; the fingers round it
                        var radial = SafeNormal(shaftX * GripOffset.X * gripMirror + shaftY * GripOffset.Y, -shaftX * gripMirror);
                        fingerWay = SafeNormal(shaftX * GripFingers.X * gripMirror + shaftY * GripFingers.Y + shaftZ * GripFingers.Z, fingerWay);
                        // (made for where your arm comes from - see ShaftGripFromArm)
                        var armGrip = ShaftGripFromArm(hold, side, tubeAt, shaftZ, shaftX, shaftY, shoulder, out var armRadial, out _, out var armFingers);
                        if(armGrip) {
                            radial = armRadial;
                            fingerWay = armFingers;
                        }
                        // (the penis has its own hand distance - 0: the palm right on it - not the general one)
                        palmTarget = tubeAt + radial * (tubeRadius + palmDepth + config.PenisHandDistance * unit);
                        if(armGrip) palmTarget -= fingerWay * GripHandLength(body, pose, side) * GripContact;
                        palmFace = -radial;
                        fingerThickness = FingerThickness * handGrow;
                        surface = tubeAt + radial * tubeRadius;
                        onSkin = true;
                    }
                } else {
                    // breasts / butt: stuck to the skin points it landed on (landing again when the butt's wheel slides it)
                    var slide = def.Kind == ZoneKind.Butt ? handDistance : 0;
                    if(hold.Anchor == null || hold.AnchorCloud != skinCloud || hold.AnchorWheel != slide) {
                        // (moving from one spot to another: where it was, to glide over from)
                        Vector3 oldSpot = default, oldFacing = default;
                        var hadSpot = hold.Anchor != null && hold.AnchorCloud == skinCloud &&
                            AnchorNow(hold, ToMine, TurnToMine, out oldSpot, out oldFacing);
                        // land where the grip puts it; the butt's wheel then slides that spot along the skin, forward /
                        // back across the cheek (+: back), and lands again there
                        // where it lands: the spot you clicked on the skin (as it is now), else where the grip puts it
                        // (someone else, not clicked on the skin: the middle of the part - its circle's spot; your own
                        // grip's spot is for reaching round yourself)
                        // (the balls: always where the cupping hand goes - under them - not their middle)
                        var landAt = hold.Actor == actor || def.Kind == ZoneKind.Balls ? FromMine(palmTarget)
                            : FromMine(Vector3.Transform(hold.SurfaceWorld - rootAt, Quaternion.Inverse(rootTurn)) / rootScale);
                        if(hold.ClickedVertex >= 0 && hold.ClickedCloud == skinCloud && hold.ClickedVertex < skinCloud.Vertices.Count) {
                            var clickPose = Pose(hold.Actor, out _);
                            if(clickPose != null && SkinPointNow(BodyFor(hold.Actor), clickPose, skinCloud, skinCloud.Vertices[hold.ClickedVertex], out var clickedAt, out _))
                                landAt = clickedAt;
                        }
                        if(AnchorHand(hold, skinCloud, def.Kind, landAt)) {
                            hold.AnchorWheel = slide;
                            if(slide != 0 && AnchorNow(hold, ToMine, TurnToMine, out var baseSpot, out var baseFacing)) {
                                var forwardThere = Vector3.Transform(Vector3.Transform(partForward, rootTurn), Quaternion.Inverse(tTurn));
                                var slideWay = SafeNormal(forwardThere - baseFacing * Vector3.Dot(forwardThere, baseFacing), forwardThere);
                                AnchorHand(hold, skinCloud, def.Kind, baseSpot - slideWay * slide / MathF.Max(tScale.Y, 0.01f));
                            }
                            // glide over from the old spot (what's left of it is added on, fading out)
                            if(hadSpot && AnchorNow(hold, ToMine, TurnToMine, out var newSpot, out var newFacing)) {
                                hold.SpotLag += oldSpot - newSpot;
                                hold.FacingFrom = SafeNormal(Vector3.Lerp(oldFacing, newFacing, hold.FacingBlend), newFacing);
                                hold.FacingBlend = 0;
                            }
                        }
                    }
                    // the glide fades out: then it's exactly on the skin again
                    // (a spring, not a plain fade: it keeps its speed from one landing to the next - dragged with the middle
                    // button, it slides on smoothly instead of a jump and a slowdown every few frames)
                    var glideDt = Math.Clamp(dt, 0, 0.1f);
                    var fade = MathF.Exp(-glideDt * GlideSpring);
                    var push = (hold.SpotLagSpeed + hold.SpotLag * GlideSpring) * glideDt;
                    hold.SpotLagSpeed = (hold.SpotLagSpeed - push * GlideSpring) * fade;
                    hold.SpotLag = (hold.SpotLag + push) * fade;
                    fade = MathF.Exp(-glideDt * GlideSpeed);
                    hold.FacingBlend = 1 - (1 - hold.FacingBlend) * fade;
                    if(AnchorNow(hold, ToMine, TurnToMine, out var spot, out var facing)) {
                        spot += hold.SpotLag;
                        if(hold.FacingBlend < 1 && hold.FacingFrom != Vector3.Zero)
                            facing = SafeNormal(Vector3.Lerp(hold.FacingFrom, facing, hold.FacingBlend), facing);
                        var spotMine = ToMine(spot);
                        var outMine = SafeNormal(TurnToMine(facing), -palmFace);
                        palmTarget = spotMine + outMine * (palmDepth + wheel);
                        // yourself: the example's palm, mostly flat on the skin; someone else: flat on their skin
                        palmFace = hold.Actor == actor && !touch && !crossingPart ? SafeNormal(Vector3.Lerp(palmFace, -outMine, 0.75f), -outMine) : -outMine;
                        if(touch && Read(pose, upper, out var shoulderAtNow, out _)) {
                            // resting on the skin: flat on the skin under the whole palm (its facing averaged over a palm's
                            // width, not just the spot); the fingers the way the arm reaches - and on a rounded part (an
                            // arm, a thigh, a waist) turned to go round it, so they wrap it
                            var reachOn = SafeNormal(spotMine - shoulderAtNow, fingerWay);
                            // the area's hand shape (cheek, head, shoulder, back...): its fingers' way on that body
                            // (someone else: from in front of them, behind or beside - each its own hand shapes)
                            var approach = hold.Actor != actor ? ApproachOf(actor, hold.Actor) : 0;
                            if(hold.PresetVertex != hold.ClickedVertex || hold.PresetApproach != approach) {
                                hold.PresetVertex = hold.ClickedVertex;
                                hold.PresetApproach = approach;
                                hold.Preset = hold.ClickedVertex >= 0 && hold.ClickedCloud == skinCloud && hold.ClickedVertex < skinCloud.Vertices.Count
                                    ? PresetFor(skinCloud, skinCloud.Vertices[hold.ClickedVertex], approach, out hold.PresetSide, hold.Actor != actor, side) : null;
                            }
                            Vector3? presetWay = null;
                            if(hold.Preset is { } preset && BodyFrameNow(hold.Actor, out var bodyLeft, out var areaUp, out var bodyForward)) {
                                var d = hold.PresetSide == 0 ? preset.Dir : new Vector3(-preset.Dir.X, preset.Dir.Y, preset.Dir.Z);
                                var way = SafeNormal(TurnToMine(bodyLeft * d.X + areaUp * d.Y + bodyForward * d.Z), reachOn);
                                way = SafeNormal(way - outMine * Vector3.Dot(way, outMine), way);
                                // (on yourself as posed; on someone else, unless it'd twist your wrist right round)
                                if(hold.Actor == actor || Vector3.Dot(way, reachOn) > -0.3f) presetWay = way;
                            }
                            if(SurfaceAround(spotMine, 0.05f / MathF.Max(rootScale.Y, 0.01f), out var skinFacing, out var roundWay, out var roundness)) {
                                outMine = SafeNormal(Vector3.Lerp(outMine, skinFacing, 0.7f), outMine);
                                palmTarget = spotMine + outMine * (palmDepth + wheel);
                                palmFace = -outMine;
                                if(Vector3.Dot(roundWay, reachOn) < 0) roundWay = -roundWay;
                                reachOn = SafeNormal(Vector3.Lerp(reachOn, roundWay, roundness * 0.85f), reachOn);
                            }
                            fingerWay = presetWay ?? SafeNormal(reachOn - outMine * Vector3.Dot(reachOn, outMine), fingerWay);
                        } else if(hold.Actor != actor && Read(pose, upper, out var shoulderNow, out _)) {
                            // someone else: the fingers carry on the way your arm reaches (the wrist stays fairly
                            // straight), leaning down or up by where the part is against your own chest
                            var reachWay = SafeNormal(spotMine - shoulderNow, fingerWay);
                            // below your chest: the fingers point down; above it: up (smoothly in between)
                            var flipAt = shoulderNow.Y + (def.Kind == ZoneKind.Butt ? config.FlipHeightButt : config.FlipHeightBreasts) / 100f;
                            var lean = Vector3.UnitY * Math.Clamp((spotMine.Y - flipAt) / MathF.Max(config.FlipBlend / 100f, 0.01f), -1f, 1f);
                            var wanted = SafeNormal(reachWay * 0.5f + lean * 0.5f, fingerWay);
                            fingerWay = SafeNormal(wanted - outMine * Vector3.Dot(wanted, outMine), fingerWay);
                        }
                        contactOn = true;
                        fingerThickness = FingerThickness * handGrow;
                        surface = spotMine;
                        onSkin = true;
                    }
                }
            }
            if(onSkin) tubeOn = grip;
            else palmTarget += fallbackShift;
            // a slap: the palm drawn back off the spot (and up) while it winds up, then swung in - speeding up - a little
            // into it at the hit
            // (the penis slapped: the hand flat on its side, fingers on along the shaft toward the tip - not stood up across it)
            if(hold.Slap && def.Kind == ZoneKind.Penis && hold.HasChain) {
                var shaftMine = SafeNormal(Vector3.Transform(hold.ShaftDirWorld, Quaternion.Inverse(rootTurn)), fingerWay);
                // (whichever way along it carries on from your arm: reaching from in front of it, toward its base - from
                // behind / beside, toward the tip - never bent back at the wrist)
                if(Vector3.Dot(shaftMine, palmTarget - shoulder) < 0) shaftMine = -shaftMine;
                fingerWay = SafeNormal(shaftMine - palmFace * Vector3.Dot(shaftMine, palmFace), fingerWay);
            }
            if(hold.Slap && !hold.SlapHit && !grip) {
                var back = -palmFace * SlapWindBack + bodyUp * SlapWindUp;
                var swing = Math.Clamp((hold.SlapT - SlapWindTime) / SlapSwingTime, 0, 1);
                palmTarget += Vector3.Lerp(back, palmFace * 0.02f, swing * swing);
            }
            // the fingers must lie across the palm: where the way they're meant to point is nearly the way the palm faces
            // (the very top of a breast - the palm facing down onto it, the example's fingers pointing down too) which
            // way is "forward" is a coin toss and the hand flips over. There they go the way your arm reaches instead
            // (eased between the two, so nothing jumps)
            {
                var flat = fingerWay - palmFace * Vector3.Dot(fingerWay, palmFace);
                var sure = Math.Clamp(flat.Length() / 0.5f, 0, 1);   // (more than 30 degrees off the palm's facing: as meant)
                if(sure < 1) {
                    var armWay = palmTarget - shoulder;
                    armWay -= palmFace * Vector3.Dot(armWay, palmFace);
                    if(armWay.LengthSquared() > 1e-8f) {
                        armWay = Vector3.Normalize(armWay);
                        var meant = flat.LengthSquared() > 1e-8f ? Vector3.Normalize(flat) : armWay;
                        // turned from the arm's way toward the meant one, round the palm's facing - as far as it's sure of it
                        var palmAxis = Vector3.Normalize(palmFace);
                        var apart = MathF.Atan2(Vector3.Dot(Vector3.Cross(armWay, meant), palmAxis), Vector3.Dot(armWay, meant));
                        fingerWay = SafeNormal(Vector3.Transform(armWay, Quaternion.CreateFromAxisAngle(palmAxis, apart * sure)), fingerWay);
                    }
                }
            }
            // the hand's turn eased too: a new spot's hand shape, or the skin's facing there, came in all at once - sliding
            // over the skin (and a pair's hand, a few spots a second over the network) it flicked about. Not a slap's swing,
            // not holding hands (the two hands must stay together)
            if(!hold.Slap && def.Kind != ZoneKind.Hand) {
                if(hold.SmoothFace == Vector3.Zero || hold.SmoothFingers == Vector3.Zero) { hold.SmoothFace = palmFace; hold.SmoothFingers = fingerWay; }
                else {
                    var turnStep = 1 - MathF.Exp(-Math.Clamp(dt, 0, 0.1f) * HandTurnEase);
                    hold.SmoothFace = SafeNormal(Vector3.Lerp(hold.SmoothFace, palmFace, turnStep), palmFace);
                    hold.SmoothFingers = SafeNormal(Vector3.Lerp(hold.SmoothFingers, fingerWay, turnStep), fingerWay);
                }
                palmFace = hold.SmoothFace;
                fingerWay = SafeNormal(hold.SmoothFingers - palmFace * Vector3.Dot(hold.SmoothFingers, palmFace), fingerWay);
            }
            // aimed so the hand as drawn (after Customize+'s sizes) lands there
            fingerDelta = handDelta;
            if(Matrix4x4.Invert(handDelta, out var handUndo)) {
                palmTarget = Vector3.Transform(palmTarget, handUndo);
                palmFace = SafeNormal(Vector3.TransformNormal(palmFace, handUndo), palmFace);
                fingerWay = SafeNormal(Vector3.TransformNormal(fingerWay, handUndo), fingerWay);
            }
            float distance = 0, reach = 0;
            Vector3 newElbow = default, reached = default;
            // the shoulder helps a little: the collarbone turns toward where the hand is going (forward / in when
            // reaching across, down when reaching down...) - then the arm does the rest
            var collar = BoneIndex(body, pose, $"j_sako_{s}");
            if(collar >= 0 && config.ShoulderHelp > 0 && Read(pose, collar, out var collarAt, out _) && Read(pose, upper, out var shoulderAt, out _)) {
                // (down only a little: a collarbone hardly drops - reaching low, the arm does that, not the shoulder)
                var shoulderNowWay = SafeNormal(shoulderAt - collarAt, Vector3.UnitX);
                var shoulderGoWay = SafeNormal(palmTarget - collarAt, shoulderNowWay);
                if(shoulderGoWay.Y < shoulderNowWay.Y)
                    shoulderGoWay = SafeNormal(new Vector3(shoulderGoWay.X, shoulderNowWay.Y + (shoulderGoWay.Y - shoulderNowWay.Y) * ShoulderDrop, shoulderGoWay.Z), shoulderGoWay);
                var shoulderFull = FromTo(shoulderNowWay, shoulderGoWay);
                var shoulderWanted = Quaternion.Slerp(Quaternion.Identity, shoulderFull, config.ShoulderHelp);
                var shoulderAngle = 2 * MathF.Acos(Math.Clamp(MathF.Abs(shoulderWanted.W), 0, 1));
                if(shoulderAngle > MaxShoulderTurn) shoulderWanted = Quaternion.Slerp(Quaternion.Identity, shoulderWanted, MaxShoulderTurn / shoulderAngle);
                hold.Shoulder = Quaternion.Normalize(Quaternion.Slerp(hold.Shoulder, shoulderWanted, 1 - MathF.Exp(-Math.Clamp(dt, 0, 0.1f) * config.ElbowEase)));
                RotateSubtree(body, pose, collar, collarAt, hold.Shoulder, touched);
            }
            var torsoOn = config.SnapToSkin && BuildTorso(actor);
            // (someone else held - a hug, a hand on their back: their body too, for your arm to go round)
            // (the penis grip made for the arm: theirs too - reaching round from beside / behind them, the arm went
            // through their hip)
            var gripRound = grip && config.PenisAdaptiveGrip && hold.Actor != actor;
            if(torsoOn && hold.Actor != actor && def.Kind != ZoneKind.Hand && (!grip || gripRound)) AddTorsoOf(hold.Actor, rootAt, rootTurn, rootScale);
            // holding hands: the elbow back and a little out, like an arm hanging relaxed (not wherever the walk / idle
            // animation had it - near straight, that can be forward, and the arm looks broken)
            if(def.Kind == ZoneKind.Hand) elbowWay = (side == 0 ? Vector3.UnitX : -Vector3.UnitX) * 0.35f - Vector3.UnitZ - Vector3.UnitY * 0.25f;
            // steady elbows: how your upper body is turned from its rest (the animation's lean / twist) - the elbow's way
            // is kept against that, so it goes with you as you lean, but an emote's arm swing doesn't drag it about
            var chestTurn = Quaternion.Identity;
            var chestBone = BoneIndex(body, pose, "j_sebo_c");
            if(config.SteadyElbows && chestBone >= 0 && Read(pose, chestBone, out _, out var chestNow) && ReferenceModelTurn(pose, chestBone, out var chestRest))
                chestTurn = Quaternion.Normalize(chestNow * Quaternion.Inverse(chestRest));
            var lastPole = config.SteadyElbows && hold.ChestPole != Vector3.Zero ? Vector3.Transform(hold.ChestPole, chestTurn) : hold.Pole;
            // (on your own body: the elbow's way where it was, not the animation's elbow - once it has one)
            var ownSteady = config.SteadyElbows && hold.Actor == actor && def.Kind != ZoneKind.Hand && !hold.Slap && lastPole != Vector3.Zero;
            // a few rounds: bend the arm so the palm (not the wrist) lands on the spot, with the hand posed as it'll end up
            for(var round = 0; round < 3; round++) {
                Read(pose, upper, out shoulder, out _);
                Read(pose, fore, out var elbow, out _);
                Read(pose, hand, out var wrist, out _);
                var palmNow = round == 0 ? wrist : PalmCentre(body, pose, side, wrist);
                var wristTarget = palmTarget - (palmNow - wrist);
                float upperLength = Vector3.Distance(shoulder, elbow), foreLength = Vector3.Distance(elbow, wrist);
                var toTarget = wristTarget - shoulder;
                distance = toTarget.Length();
                reach = upperLength + foreLength;
                var dir = SafeNormal(toTarget, -Vector3.UnitY);
                var d = Math.Clamp(distance, MathF.Abs(upperLength - foreLength) + 0.001f, reach * 0.999f);
                // keep the elbow on the side it bends now, a bit lower (steady, on your own body: where it was)
                Vector3 pole;
                if(ownSteady) pole = SafeNormal(lastPole - dir * Vector3.Dot(lastPole, dir), SafeNormal(Vector3.Cross(dir, Vector3.UnitX), -bodyUp));
                else {
                    pole = elbow - shoulder;
                    pole -= dir * Vector3.Dot(pole, dir);
                    pole -= bodyUp * config.ElbowDrop * MathF.Max(pole.Length(), 0.05f);
                    pole -= dir * Vector3.Dot(pole, dir);
                    pole = SafeNormal(pole, SafeNormal(Vector3.Cross(dir, Vector3.UnitX), -bodyUp));
                }
                // the example pose's elbow, where there is one
                if(elbowWay is { } way) pole = SafeNormal(way - dir * Vector3.Dot(way, dir), pole);
                // the example poses' elbows (ArmPoses.cs): a hand on someone else (hugging them, round their back, their
                // breasts from behind...) or reaching across yourself to your other side - the elbow out round the body
                // as posed there, by how near an example the reach is; your own same-side grips keep theirs (above)
                var crossing = hold.Actor == actor && (side == 0 ? wristTarget.X < -0.02f : wristTarget.X > 0.02f);
                var byExamples = !grip && !looseGrip && def.Kind != ZoneKind.Hand && (hold.Actor != actor || crossing);
                if(round == 0 && byExamples) {
                    var examplePole = ArmExamplePole(wristTarget - shoulder, side, hold.Actor == actor, out var sure);
                    if(sure > 0 && examplePole != Vector3.Zero)
                        pole = SafeNormal(Vector3.Lerp(pole, SafeNormal(examplePole - dir * Vector3.Dot(examplePole, dir), pole), sure), pole);
                }
                // the penis grip: the elbow out to the side, a bit down and back (steady - not wherever the animation had it)
                if(grip) {
                    var outSide = side == 0 ? Vector3.UnitX : -Vector3.UnitX;
                    var steady = Vector3.Transform(outSide * config.ElbowOut - Vector3.UnitY * config.ElbowDown - Vector3.UnitZ * config.ElbowBack, chestTurn);
                    pole = SafeNormal(steady - dir * Vector3.Dot(steady, dir), pole);
                    if(config.ElbowTurn != 0)
                        pole = Vector3.Transform(pole, Quaternion.CreateFromAxisAngle(dir, config.ElbowTurn * MathF.PI / 180 * (side == 0 ? 1 : -1)));
                }
                if(tune != null && tune[8] != 0) pole = Vector3.Transform(pole, Quaternion.CreateFromAxisAngle(dir, tune[8] * MathF.PI / 180 * mirrorSide));
                // the wheel's correction: the elbow turned round the shoulder-to-hand line (mirrored for the left arm)
                if(hold.ElbowTwist != 0) pole = Vector3.Transform(pole, Quaternion.CreateFromAxisAngle(dir, hold.ElbowTwist * MathF.PI / 180 * (side == 0 ? -1 : 1)));
                // round your body, not through it (your torso's skin)
                if(round == 0 && torsoOn && config.AvoidBody && grip) pole = ClearPole(shoulder, shoulder + dir * d, upperLength, foreLength, dir, d, pole, lastPole, wide: gripRound);
                // the palm has to face the skin: with the elbow where it is, the forearm may come at the spot so that the
                // wrist would have to bend right back (the top of a breast from an elbow down at the waist: the forearm
                // points up, the palm has to face down) - past what a wrist does, the hand stops short, turned wrong. So
                // the elbow goes where the forearm can lie along the palm instead (out / up), as little moved as will do
                if(round == 0 && !grip && def.Kind != ZoneKind.Hand) pole = PalmFriendlyPole(shoulder, dir, d, upperLength, foreLength, wristTarget, palmFace, pole);
                // then out of both bodies - yours and theirs: an arm round someone, not through them (and across
                // yourself, over your chest, not into it)
                if(round == 0 && torsoOn && config.AvoidBody && byExamples)
                    pole = ClearPole(shoulder, shoulder + dir * d, upperLength, foreLength, dir, d, pole, lastPole, wide: true);
                // eased between frames, so the elbow never flips over
                if(round == 0) {
                    if(lastPole != Vector3.Zero) pole = SafeNormal(Vector3.Lerp(lastPole, pole, 1 - MathF.Exp(-Math.Clamp(dt, 0, 0.1f) * config.ElbowEase)), pole);
                    hold.Pole = pole;
                    hold.ChestPole = Vector3.Transform(pole, Quaternion.Inverse(chestTurn));
                } else pole = hold.Pole;
                pole = SafeNormal(pole - dir * Vector3.Dot(pole, dir), pole);
                var cos = Math.Clamp((upperLength * upperLength + d * d - foreLength * foreLength) / (2 * upperLength * d), -1, 1);
                newElbow = shoulder + dir * upperLength * cos + pole * upperLength * MathF.Sqrt(1 - cos * cos);
                reached = shoulder + dir * d;
                RotateSubtree(body, pose, upper, shoulder, FromTo(elbow - shoulder, newElbow - shoulder), touched);
                // the upper arm rolled round its length so the elbow's inside faces where the forearm goes (a real
                // elbow only bends one way) - aiming alone would leave the animation's twist, bending it sideways
                AlignElbow(body, pose, upper, fore, shoulder, newElbow, reached, touched);
                Read(pose, fore, out var elbowNow, out _);
                Read(pose, hand, out var wristNow, out _);
                RotateSubtree(body, pose, fore, elbowNow, FromTo(wristNow - elbowNow, reached - elbowNow), touched);
                // the hand and fingers: the skeleton's rest pose (none of the animation's), then turned to face the part
                ResetToReference(body, pose, hand, touched);
                if(!PalmNormal(body, pose, side, out var normal, out var fingers, out _)) break;
                // one turn taking the hand's palm and fingers both where they go at once (two separate turns - the
                // palm first - flipped about when the palm had to turn right round: a hand that twitched)
                var turnHand = TurnFrame(fingers, normal, fingerWay, palmFace);
                Read(pose, hand, out wristNow, out _);
                if(round < 2) { RotateSubtree(body, pose, hand, wristNow, turnHand, touched); continue; }
                // the last round: like a real arm - the hand's roll comes mostly from the forearm turning (shared out
                // along it: the forearm, its wrist helper, the hand), the wrist itself only bends so far; past what an
                // arm can do the hand stops short instead of snapping round
                WristLimited(body, pose, side, fore, hand, elbowNow, wristNow, turnHand, touched, hold);
            }
            // the fingers curl toward the palm side; the thumb comes round a little less
            if(PalmNormal(body, pose, side, out var palmFacing, out _, out var palmAt)) {
                hold.IntendedPalm = ToWorld(palmAt);
                wrapHold = hold;
                if(grip || looseGrip) GripFingersPose(body, pose, side, touched, 0);
                else if(def.Kind == ZoneKind.Hand) ExactHand(body, pose, side, hold.MeetShape ?? HoldShape(hold.MeetLead, side), touched);
                else if(def.Kind == ZoneKind.Skin) {
                    // resting on the skin: the area's hand shape (else the open hand), then each finger (and the thumb)
                    // curls until it lies on it
                    if(hold.Preset is { } shape) ExactHand(body, pose, side, side == 0 ? shape.Left : shape.Right, touched);
                    if(contactOn && config.WrapFingers && !handsCheapNow) using(Time("hands: fingers wrap")) WrapFingers(body, pose, side, touched, hold);
                }
                else if(partGrip != null && PartShapeFor(def.Kind, hold.Actor != actor, hold.Actor != actor ? ApproachOf(actor, hold.Actor) : 0,
                            hold.Actor == actor && (def.Bone.EndsWith("_r", StringComparison.Ordinal) ? side == 0 : def.Bone.EndsWith("_l", StringComparison.Ordinal) && side == 1)) is { } partShape) {
                    // someone else's breasts / butt, or across yourself: the fitted hand (fingers and thumb on the skin),
                    // then curled onto it as it is now
                    ExactHand(body, pose, side, side == 0 ? partShape.Left : partShape.Right, touched);
                    if(contactOn && config.WrapFingers && !handsCheapNow) using(Time("hands: fingers wrap")) WrapFingers(body, pose, side, touched, hold);
                }
                else if(partGrip != null) {
                    PoseFingers(body, pose, side, touched, 0, partGrip.Joints);
                    if(tune != null) {
                        // touching the skin decides the fingers' curl then (extra curl would push them in)
                        if(!contactOn) foreach(var finger in Fingers)
                            Curl(body, pose, new[] { $"j_{finger}_a_{s}", $"j_{finger}_b_{s}", $"iv_{finger}_c_{s}" }, palmFacing, tune[6], touched);
                        Curl(body, pose, new[] { $"j_oya_a_{s}", $"j_oya_b_{s}" }, palmFacing, tune[7], touched);
                    }
                }
                else {
                    foreach(var finger in Fingers)
                        Curl(body, pose, new[] { $"j_{finger}_a_{s}", $"j_{finger}_b_{s}", $"iv_{finger}_c_{s}" }, palmFacing, config.FingerCurl, touched);
                    Curl(body, pose, new[] { $"j_oya_a_{s}", $"j_oya_b_{s}" }, palmFacing, config.ThumbCurl, touched);
                }
                // out of your arm's reach (they walked off): let go for now - the part springs back - and take hold again
                // once they're back in reach (a bit inside it: no flickering at the edge)
                // (and someone else round behind you - you turned away: the same)
                if(!hold.Test && reach > 0) {
                    var turnedAway = 0f;
                    if(hold.Actor != actor && def.Kind != ZoneKind.Hand) {
                        // (from your chest, against the way your chest faces as animated - not the model's +Z: sat on a
                        // chair the body's turned round from that, and everyone in front of you read as behind)
                        var from = Vector3.Zero;
                        var ahead = new Vector2(0, 1);
                        var chestIx = BoneIndex(body, pose, "j_sebo_c");
                        if(chestIx >= 0 && Read(pose, chestIx, out var chestAt, out var chestTurnNow)) {
                            var f = Vector3.Transform(Vector3.UnitZ, Quaternion.Normalize(chestTurnNow * Quaternion.Inverse(RestTurn(pose, chestIx))));
                            if(f.X * f.X + f.Z * f.Z > 0.05f) ahead = Vector2.Normalize(new Vector2(f.X, f.Z));
                            from = chestAt;
                        }
                        var to = palmTarget - from;
                        var flat = new Vector2(to.X, to.Z);
                        if(flat.LengthSquared() > 1e-6f) turnedAway = MathF.Acos(Math.Clamp(Vector2.Dot(Vector2.Normalize(flat), ahead), -1, 1)) * 180 / MathF.PI;
                    }
                    if(def.Kind == ZoneKind.Hand && hold.MeetOnBody) turnedAway = 0;
                    // (crouched or knelt to it - KissLegs.cs: the body's been turned and bowed to the spot, its chest faces the floor;
                    // which way that points says nothing of whether they're turned away)
                    if(kissStances.TryGetValue(actor, out var crouched) && crouched.W > 0.05f) turnedAway = 0;   // (an arm round them: behind them is where it goes)
                    if(!hold.Away) {
                        // (and you on a mount: someone else's let go of while you ride - they're on the seat behind
                        // you, or gone till you get off)
                        // (both their hands: they come round to face you - out of reach for a moment meanwhile)
                        var letGo = def.Kind == ZoneKind.Hand && FacingPair(actor, hold.Actor) ? 0.8f : config.LetGoPast / 100f;
                        var off = distance > reach * (1 + letGo) || turnedAway > config.FaceAwayAngle ||
                            (local && hold.Actor != actor && SelfRiding());
                        // (on the way down to it - the legs are still taking the body there: not let go of meanwhile)
                        if(crouched != null && crouched.KissedFrame == renderFrame && crouched.To.Ok && crouched.To.Miss < 0.05f && turnedAway <= config.FaceAwayAngle) off = false;
                        hold.FarFor = off ? hold.FarFor + Math.Clamp(dt, 0, 0.1f) : 0;
                        if(hold.FarFor > 0.3f) {
                            hold.Away = true; LetPartGoForNow(hold);
                            if(local) Log.Warning(FormattableString.Invariant($"[hands] let go for now (side {side}): distance {distance:0.000} reach {reach:0.000} (past by {letGo:0.00}), turned away {turnedAway:0}° (most {config.FaceAwayAngle:0}), riding {SelfRiding()}, self {hold.Actor == actor}, target {palmTarget}"));
                        }
                    } else if(distance < reach * (1 + config.LetGoPast / 100f - 0.13f) && turnedAway < config.FaceAwayAngle - 10 &&
                        !(local && hold.Actor != actor && SelfRiding())) {
                        hold.Away = false; hold.FarFor = 0; TakePartAgain(hold);
                    }
                }
                if(local) handDebug[side] = new HandDebug {
                    Valid = true, Shoulder = ToWorld(shoulder), Elbow = ToWorld(newElbow), Wrist = ToWorld(reached),
                    Target = ToWorld(palmTarget), Surface = ToWorld(surface), PalmCentre = ToWorld(palmAt),
                    PalmNormal = Vector3.Normalize(Vector3.Transform(palmFacing, rootTurn)),
                    Reach = reach * rootScale.Y, Distance = distance * rootScale.Y, InReach = distance <= reach,
                    Tube = tubeOn, TubeAt = ToWorld(tubeAt), TubeDir = Vector3.Normalize(Vector3.Transform(tubeDir, rootTurn)),
                    TubeRadius = tubeRadius * rootScale.Y,
                    SkinInfo = !config.SnapToSkin ? string.Empty : onSkin
                        ? string.Create(System.Globalization.CultureInfo.InvariantCulture,
                            $"skin: {(grip ? $"shaft {tubeRadius * rootScale.Y * 200:0.0} cm thick here" : $"{contactAt.Count} skin pts round the hand")}, palm skin {(measuredDepth > 0 ? $"{measuredDepth * rootScale.Y * 100:0.0} cm deep" : "unknown")}, Customize+ moves your hand {Vector3.Distance(palmAt, Vector3.Transform(palmAt, handDelta)) * rootScale.Y * 100:0.0} cm")
                        : "skin: not on it (not read yet / none near)",
                    ContactPoints = DebugPoints(contactAt, 150, ToWorld),
                    HandPoints = HandSkin(body, pose, actor, side, null, handPoints) > 0 ? DebugPoints(handPoints, 150, ToWorld) : null,
                    DrawnHand = CaptureHand(handPoints, handDelta, ToWorld),
                    TubeNote = tubeOn ? string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"tube {tubeRadius * rootScale.Y * 200:0.0} cm thick = {(MeasuredRadius(hold.Actor) > 0 ? $"measured {MeasuredRadius(hold.Actor) * 200:0.0} x fit {config.PenisFit:0.00}" : $"setting {config.PenisRadius * 200:0.0}")} x scale {hold.ShaftScale:0.00}") +
                        (MeasuredRadius(hold.Actor) > 0 ? string.Empty : $"\n{(measuring.ContainsKey(hold.Actor) ? "measuring..." : measureNote)}") : string.Empty,
                };
            }
            // blend in / out: between the animation's arm and ours
            // (a slap's swing speeds up into the hit - eased in, not out)
            var w = hold.Slap && !hold.SlapHit ? hold.Weight : SmoothStep(hold.Weight);
            if(w < 0.999f) {
                foreach(var index in Subtree(body, pose, ArmTop(body, pose, side, upper))) {
                    if(!touched.Contains(index) || !starts.TryGetValue(index, out var from)) continue;
                    var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
                    if(bone == null) continue;
                    *bone = Blend(from, *bone, w);
                }
            }
            // Customize+'s own turns on the arm bones (carried down to the hand and fingers) undone, so the arm is
            // drawn just as posed here. After the blend - so what's measured next frame (the hand as wanted against as
            // drawn) is the arm as it really is - and blended in / out with it: letting go, its turns come back
            // smoothly instead of all at once when the hand's gone
            // (the wrapping is this hand's only: left set, the next fingers posed anywhere - a leash fist, a phone, someone
            // else's hand - wrapped onto THIS hand's skin with THIS hand's curls, and the two took turns: every posed
            // finger shook)
            wrapHold = null;
            tubeOn = contactOn = false;
            if(cancelling) {
                var tree = Subtree(body, pose, upper);
                hkQsTransformf[]? plain = null;
                if(w < 0.999f) {
                    plain = new hkQsTransformf[tree.Length];
                    for(var k = 0; k < tree.Length; k++) {
                        var bone = BoneAt(pose, tree[k], hkaPose.PropagateOrNot.DontPropagate);
                        if(bone != null) plain[k] = *bone;
                    }
                }
                hold.HasWantedHand = CancelAfterUs(BodyFor(actor), body, pose, upper, hand, out hold.WantedHand);
                if(plain != null)
                    for(var k = 0; k < tree.Length; k++) {
                        var bone = BoneAt(pose, tree[k], hkaPose.PropagateOrNot.DontPropagate);
                        if(bone == null) continue;
                        *bone = Blend(plain[k], *bone, w);
                    }
            }
            if(hold.Releasing && hold.Weight <= 0) hands[side] = null;
        }
        // remember what was written on top of what, so a frozen pose doesn't stack it
        foreach(var (index, start) in starts) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            if(touched.Contains(index)) body.Last[index] = new Written { Valid = true, Base = start, Result = *bone };
            else body.Last.Remove(index);
        }
        // (what the hands posed this frame: the leash's bends and the phone, later in the frame, carry on from it - they
        // used to put the whole upper body back as the game had it first, wiping a grab with the other hand)
        if(!handsPosedNow.TryGetValue(actor, out var posedNow)) handsPosedNow[actor] = posedNow = new HashSet<int>();
        posedNow.UnionWith(touched);
        if(!followed.Contains(actor)) followed.Add(actor);
        foreach(var h in hands) if(h != null && !followed.Contains(h.Actor)) followed.Add(h.Actor);
    }

    private readonly Dictionary<nint, HashSet<int>> handsPosedNow = new();

    private bool HandsPosed(nint actor, int index) => handsPosedNow.TryGetValue(actor, out var set) && set.Contains(index);

    /// <summary>(Later in the frame than the hands) a bone's start: as the hands left it if they posed it this frame,
    /// else put back as the game had it.</summary>
    private hkQsTransformf StartAfterHands(Body body, nint actor, int index, hkQsTransformf current) =>
        HandsPosed(actor, index) ? current : StartOf(body, index, current);

    /// <summary>(Later in the frame than the hands) what was written on top of what: a bone the hands posed keeps the
    /// game's pose under it as the hands had it.</summary>
    private void RememberAfterHands(Body body, nint actor, int index, hkQsTransformf start, hkQsTransformf result, bool touched) {
        if(HandsPosed(actor, index)) {
            if(touched && body.Last.TryGetValue(index, out var handsHad) && handsHad.Valid)
                body.Last[index] = new Written { Valid = true, Base = handsHad.Base, Result = result };
            return;
        }
        if(touched) body.Last[index] = new Written { Valid = true, Base = start, Result = result };
        else body.Last.Remove(index);
    }

    /// <summary>Where an arm's posed from: the collarbone (it's turned toward a far reach), else the upper arm.</summary>
    private unsafe int ArmTop(Body body, hkaPose* pose, int side, int upper) {
        var collar = BoneIndex(body, pose, $"j_sako_{SideName[side]}");
        return collar >= 0 ? collar : upper;
    }

    private nint[] deltaActors = Array.Empty<nint>();

    /// <summary>Your hand's skin points as they end up drawn: our pose (fingers wrapped) with Customize+'s change on top.</summary>
    private static Vector3[]? CaptureHand(List<Vector3> points, Matrix4x4 delta, Func<Vector3, Vector3> toWorld) {
        if(points.Count == 0) return null;
        var result = new Vector3[points.Count];
        for(var i = 0; i < points.Count; i++) result[i] = toWorld(Vector3.Transform(points[i], delta));
        return result;
    }

    private static Vector3[] DebugPoints(List<Vector3> points, int most, Func<Vector3, Vector3> toWorld) {
        var step = Math.Max(1, points.Count / most);
        var result = new List<Vector3>();
        for(var i = 0; i < points.Count; i += step) result.Add(toWorld(points[i]));
        return result.ToArray();
    }

    private unsafe Vector3 PalmCentre(Body body, hkaPose* pose, int side, Vector3 wrist) =>
        Read(pose, BoneIndex(body, pose, $"j_naka_a_{SideName[side]}"), out var middle, out _) ? Vector3.Lerp(wrist, middle, 0.6f) : wrist;

    private static hkQsTransformf Blend(hkQsTransformf a, hkQsTransformf b, float t) {
        var result = b;
        var at = Vector3.Lerp(ToVector(a.Translation), ToVector(b.Translation), t);
        var turn = Quaternion.Slerp(new Quaternion(a.Rotation.X, a.Rotation.Y, a.Rotation.Z, a.Rotation.W),
            new Quaternion(b.Rotation.X, b.Rotation.Y, b.Rotation.Z, b.Rotation.W), t);
        var scale = Vector3.Lerp(ToVector(a.Scale), ToVector(b.Scale), t);
        result.Translation.X = at.X; result.Translation.Y = at.Y; result.Translation.Z = at.Z;
        result.Rotation.X = turn.X; result.Rotation.Y = turn.Y; result.Rotation.Z = turn.Z; result.Rotation.W = turn.W;
        result.Scale.X = scale.X; result.Scale.Y = scale.Y; result.Scale.Z = scale.Z;
        return result;
    }

    /// <summary>Bends a finger: each joint turns toward the palm side by <paramref name="degrees"/>, carrying the rest.</summary>
    private static unsafe void Curl(Body body, hkaPose* pose, string[] joints, Vector3 palmNormal, float degrees, HashSet<int> touched) {
        if(MathF.Abs(degrees) < 0.01f) return;
        var lastDir = Vector3.Zero;
        for(var j = 0; j < joints.Length; j++) {
            var index = BoneIndex(body, pose, joints[j]);
            if(!Read(pose, index, out var at, out _)) break;
            // which way this joint points: toward the next one (the last joint: the way the one before pointed)
            var dir = j + 1 < joints.Length && Read(pose, BoneIndex(body, pose, joints[j + 1]), out var next, out _) ? next - at : lastDir;
            if(dir.LengthSquared() < 1e-10f) break;
            lastDir = dir;
            var axis = Vector3.Cross(dir, palmNormal);
            if(axis.LengthSquared() < 1e-10f) continue;
            RotateSubtree(body, pose, index, at, Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), degrees * MathF.PI / 180), touched);
        }
    }

    private static float SmoothStep(float x) => x * x * (3 - 2 * x);

    /// <summary>Test mode: the arm, the target and the palm's facing drawn over the game.</summary>
    private void DrawHandDebug() {
        DrawLeadDebug();
        DrawLeashSpots();
        if(!config.HandDebug) return;
        var draw = ImGui.GetForegroundDrawList();
        uint bone = ImGui.GetColorU32(new Vector4(0.4f, 0.9f, 1f, 1f)), target = ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.3f, 1f));
        uint palm = ImGui.GetColorU32(new Vector4(1f, 0.4f, 0.7f, 1f)), far = ImGui.GetColorU32(new Vector4(1f, 0.3f, 0.3f, 1f));
        for(var side = 0; side < 2; side++) {
            var d = handDebug[side];
            if(!d.Valid) continue;
            if(GameGui.WorldToScreen(d.Shoulder, out var s) && GameGui.WorldToScreen(d.Elbow, out var e) && GameGui.WorldToScreen(d.Wrist, out var w)) {
                draw.AddLine(s, e, d.InReach ? bone : far, 2f);
                draw.AddLine(e, w, d.InReach ? bone : far, 2f);
                draw.AddCircleFilled(s, 4, bone);
                draw.AddCircleFilled(e, 4, bone);
                draw.AddCircleFilled(w, 4, bone);
                draw.AddText(s + new Vector2(6, -6), d.InReach ? bone : far,
                    $"{(side == 0 ? "L" : "R")} hand: {d.Distance:0.00} / {d.Reach:0.00} m{(d.InReach ? "" : "  TOO FAR")}");
            }
            if(GameGui.WorldToScreen(d.Surface, out var surface)) draw.AddCircle(surface, 5, target, 12, 2f);
            if(GameGui.WorldToScreen(d.Target, out var t)) {
                draw.AddLine(t - new Vector2(6, 0), t + new Vector2(6, 0), target, 2f);
                draw.AddLine(t - new Vector2(0, 6), t + new Vector2(0, 6), target, 2f);
            }
            if(d.Tube && GameGui.WorldToScreen(d.TubeAt, out var tubeLabel))
                draw.AddText(tubeLabel + new Vector2(12, 12), target, d.TubeNote);
            if(d.Tube) {
                // the tube: three rings along it
                var side1 = SafeNormal(Vector3.Cross(d.TubeDir, Vector3.UnitY), Vector3.UnitX);
                var side2 = Vector3.Cross(d.TubeDir, side1);
                for(var ring = -1; ring <= 1; ring++) {
                    var centre = d.TubeAt + d.TubeDir * ring * 0.04f;
                    Vector2? last = null;
                    for(var k = 0; k <= 16; k++) {
                        var a = k / 16f * MathF.Tau;
                        if(!GameGui.WorldToScreen(centre + (side1 * MathF.Cos(a) + side2 * MathF.Sin(a)) * d.TubeRadius, out var q)) { last = null; continue; }
                        if(last is { } l) draw.AddLine(l, q, target, 1.5f);
                        last = q;
                    }
                }
            }
            // the part's skin near the hand (gold) and the hand's own skin (white)
            uint dotPart = ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.3f, 0.8f)), dotHand = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.9f));
            if(d.ContactPoints != null) foreach(var q in d.ContactPoints) if(GameGui.WorldToScreen(q, out var sq)) draw.AddCircleFilled(sq, 1.5f, dotPart);
            if(d.HandPoints != null) foreach(var q in d.HandPoints) if(GameGui.WorldToScreen(q, out var sq)) draw.AddCircleFilled(sq, 1.5f, dotHand);
            if(!string.IsNullOrEmpty(d.SkinInfo) && GameGui.WorldToScreen(d.Target, out var info)) draw.AddText(info + new Vector2(12, -24), target, d.SkinInfo);
            if(GameGui.WorldToScreen(d.PalmCentre, out var p) && GameGui.WorldToScreen(d.PalmCentre + d.PalmNormal * 0.08f, out var tip)) {
                draw.AddCircleFilled(p, 3, palm);
                draw.AddLine(p, tip, palm, 2f);
            }
        }
    }
}
