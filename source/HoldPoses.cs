using System;
using System.Collections.Generic;
using System.Numerics;

namespace GrabbySlappy;

// Which way of holding hands a pair of characters is in (HoldPoseData.cs), and where each hand goes for it.
// Each player has a step count (/slappy cpose while a hand is held - back to nothing once no hand is); a pair's way
// is the two counts together, so either of them can change it and everyone works out the same one.
public sealed partial class Plugin {
    private int holdPoseStep;

    private int HoldStepOf(nint actor) {
        if(SelfActor() is { } self && self.Address == actor) return holdPoseStep;
        return RemoteFor(actor)?.HoldPoseStep ?? 0;   // (a pair - or their copy)
    }

    /// <summary>The way these two hold hands: an index into HoldKinds, or -1 for the plain one.</summary>
    private int HoldKindFor(nint a, nint b, bool facing) {
        var list = facing ? FaceKinds : SideKinds;
        var step = HoldStepOf(a) + HoldStepOf(b);
        return list[((step % list.Length) + list.Length) % list.Length];
    }

    /// <summary>These two hold each other with an arm round (a hand on the other's body), not hand in hand.</summary>
    private bool HoldKindOnBody(nint a, nint b) => HoldKindFor(a, b, false) is var kind && kind >= 0 && HoldKinds[kind].OnBody;

    /// <summary>The one whose hand you hold, or who holds yours (0: nobody).</summary>
    private nint HandPartner() {
        if(SelfActor() is not { } self) return 0;
        foreach(var h in hands)
            if(h is { Releasing: false, Leash: false } && ZoneDef.All[h.Zone].Kind == ZoneKind.Hand && h.Actor != self.Address) return h.Actor;
        foreach(var remote in remotes.Values) if(remote.Owner != 0 && HoldsMyHandOnly(remote, self.Address)) return remote.Owner;
        return 0;
    }

    /// <summary>(Every frame.) No hand held any more: the next one starts from the first way again.</summary>
    private void HoldPoseTick() {
        if(holdPoseStep != 0 && HandPartner() == 0) holdPoseStep = 0;
    }

    /// <summary>/slappy cpose with a hand held: the next way of holding it. False: no hand held.</summary>
    private bool NextHoldPose() {
        if(SelfActor() is not { } self || HandPartner() is var partner && partner == 0) return false;
        var facing = FacingPair(self.Address, partner);
        if((facing ? FaceKinds : SideKinds).Length < 2) {
            Chat.Print("[Slappy & Grabby] holding both hands: there's only the one way for now.");
            return true;
        }
        holdPoseStep = (holdPoseStep + 1) % (SideKinds.Length * FaceKinds.Length);   // (a multiple of both lists: wraps cleanly in either)
        var kind = HoldKindFor(self.Address, partner, facing);
        var name = kind >= 0 ? HoldKinds[kind].Name : facing ? "both hands held, the plain way" : "hand in hand";
        Chat.Print($"[Slappy & Grabby] holding hands: {name}.");
        Log.Warning($"[hands] hold pose: {name} (step {holdPoseStep})");
        return true;
    }

    /// <summary>As HandMeet, for one of the further ways: where this one's palm goes, its facing, its fingers' way
    /// (world) and every finger joint. The same answer for both characters, either way round.</summary>
    private unsafe bool PoseMeet(int kindIndex, nint me, int mySide, nint other, int otherSide, out Vector3 palm, out Vector3 face, out Vector3 fingers, out bool lead, out (string Joint, Quaternion K)[] shape) {
        palm = face = fingers = default;
        lead = false;
        shape = Array.Empty<(string, Quaternion)>();
        if(kindIndex < 0 || kindIndex >= HoldKinds.Length) return false;
        if(!ShoulderNow(me, mySide, out var myShoulder, out var myArm, out var myForward) ||
           !ShoulderNow(other, otherSide, out var otherShoulder, out var otherArm, out var otherForward)) return false;
        lead = MathF.Abs(myArm - otherArm) > 0.002f ? myArm < otherArm : me < other;
        var (shoulderA, armA, forwardA, leaderSide) = lead ? (myShoulder, myArm, myForward, mySide) : (otherShoulder, otherArm, otherForward, otherSide);
        var (shoulderB, armB) = lead ? (otherShoulder, otherArm) : (myShoulder, myArm);
        var kind = HoldKinds[kindIndex];
        if(kind.OnBody) return BodyMeet(kindIndex, lead, me, mySide, other, shoulderA, shoulderB, armA, armB, forwardA, leaderSide, out palm, out face, out fingers, out shape);
        // the hand it was solved for: the leader's own (both hands: one each) - else the other one's, mirrored
        var entry = 0;
        for(var i = 0; i < kind.Same.Length; i++) if(kind.Same[i].ASide == leaderSide) entry = i;
        HoldHand same = kind.Same[entry], tall = kind.Tall[Math.Min(entry, kind.Tall.Length - 1)];
        var t = Math.Clamp((armB / MathF.Max(armA, 0.01f) - 1) / 0.3f, 0, 1);
        var x = shoulderB - shoulderA;
        x.Y = 0;
        var apart = x.Length();
        var mirrored = leaderSide == 0;
        if(apart > 0.05f) x /= apart;
        else x = SafeNormal(Vector3.Cross(forwardA, Vector3.UnitY) * (mirrored ? -1 : 1), Vector3.UnitX);
        var forward = SafeNormal(Vector3.Cross(Vector3.UnitY, x) * (mirrored ? -1 : 1), Vector3.UnitZ);
        var arm = (armA + armB) / 2;
        float F(float a, float b) => a + (b - a) * t;
        var meet = shoulderA + x * apart * F(same.Along, tall.Along);
        meet.Y = ((shoulderA.Y - F(same.BelowA, tall.BelowA) * armA) + (shoulderB.Y - F(same.BelowB, tall.BelowB) * armB)) / 2;
        meet += forward * F(same.Forward, tall.Forward) * arm;
        // (further apart than it was solved at: as little nearer each as it takes for both arms to reach)
        float reachA = armA * 0.96f, reachB = armB * 0.96f;
        var between = shoulderB - shoulderA;
        if(between.Length() >= reachA + reachB) meet = shoulderA + between * (reachA / (reachA + reachB));
        else
            for(var i = 0; i < 12; i++) {
                var fromA = meet - shoulderA;
                if(fromA.Length() > reachA) meet = shoulderA + fromA * (reachA / fromA.Length());
                var fromB = meet - shoulderB;
                if(fromB.Length() > reachB) meet = shoulderB + fromB * (reachB / fromB.Length());
                if(Vector3.Distance(meet, shoulderA) <= reachA * 1.001f && Vector3.Distance(meet, shoulderB) <= reachB * 1.001f) break;
            }
        Vector3 Pair(Vector3 a, Vector3 b) { var v = Vector3.Lerp(a, b, t); return x * v.X + Vector3.UnitY * v.Y - forward * v.Z; }
        if(lead) {
            palm = meet + Pair(same.APalm, tall.APalm) * arm;
            face = SafeNormal(Pair(same.AFace, tall.AFace), forward);
            fingers = SafeNormal(Pair(same.AFingers, tall.AFingers), -Vector3.UnitY);
        } else {
            palm = meet + Pair(same.BPalm, tall.BPalm) * arm;
            face = SafeNormal(Pair(same.BFace, tall.BFace), -forward);
            fingers = SafeNormal(Pair(same.BFingers, tall.BFingers), -Vector3.UnitY);
        }
        shape = HoldShapeOf(kindIndex, entry, lead, mySide, t);
        return true;
    }

    /// <summary>On the body: this one's hand on the other's body (the smaller one's round the other's waist, the
    /// other's over the smaller one's shoulders) - by the other's joint, in the other's own axes and arm lengths.</summary>
    private unsafe bool BodyMeet(int kindIndex, bool lead, nint me, int mySide, nint other, Vector3 shoulderA, Vector3 shoulderB, float armA, float armB, Vector3 forwardA, int leaderSide,
        out Vector3 palm, out Vector3 face, out Vector3 fingers, out (string Joint, Quaternion K)[] shape) {
        palm = face = fingers = default;
        shape = Array.Empty<(string, Quaternion)>();
        var kind = HoldKinds[kindIndex];
        HoldHand same = kind.Same[0], tall = kind.Tall[0];
        var t = Math.Clamp((armB / MathF.Max(armA, 0.01f) - 1) / 0.3f, 0, 1);
        var mirrored = leaderSide == 0;   // (solved with the smaller one's right hand, the other on its right: the other way round, all of it mirrored)
        var joint = lead ? same.AOnJoint : same.BOnJoint;
        if(mirrored) joint = joint.EndsWith("_l") ? joint[..^1] + "r" : joint.EndsWith("_r") ? joint[..^1] + "l" : joint;
        var pose = Pose(other, out _);
        if(pose == null || !Root(other, out var at, out var turn, out var scale)) return false;
        if(!Read(pose, BoneIndex(BodyFor(other), pose, joint), out var jointAt, out _)) return false;
        var from = Vector3.Lerp(lead ? same.APalm : same.BPalm, lead ? tall.APalm : tall.BPalm, t);
        if(mirrored) from.X = -from.X;   // (model +X: a character's left)
        palm = at + Vector3.Transform(jointAt * scale, turn) + Vector3.Transform(from * (lead ? armB : armA), turn);
        var x = shoulderB - shoulderA;
        x.Y = 0;
        x = x.Length() > 0.05f ? Vector3.Normalize(x) : SafeNormal(Vector3.Cross(forwardA, Vector3.UnitY) * (mirrored ? -1 : 1), Vector3.UnitX);
        var forward = SafeNormal(Vector3.Cross(Vector3.UnitY, x) * (mirrored ? -1 : 1), Vector3.UnitZ);
        Vector3 Pair(Vector3 a, Vector3 b) { var v = Vector3.Lerp(a, b, t); return x * v.X + Vector3.UnitY * v.Y - forward * v.Z; }
        face = SafeNormal(lead ? Pair(same.AFace, tall.AFace) : Pair(same.BFace, tall.BFace), forward);
        fingers = SafeNormal(lead ? Pair(same.AFingers, tall.AFingers) : Pair(same.BFingers, tall.BFingers), -Vector3.UnitY);
        shape = HoldShapeOf(kindIndex, 0, lead, mySide, t);
        return true;
    }

    /// <summary>How far apart they stand for the way they hold hands now (centre to centre) - 0: as ever.</summary>
    private float HoldKindApart(nint me, nint other, float myArm, float otherArm) {
        var index = HoldKindFor(me, other, false);
        if(index < 0 || HoldKinds[index].ApartSame <= 0) return 0;
        float small = MathF.Min(myArm, otherArm), big = MathF.Max(myArm, otherArm);
        var t = Math.Clamp((big / MathF.Max(small, 0.01f) - 1) / 0.3f, 0, 1);
        // (solved with a 0.46 m arm: by the smaller one's)
        return (HoldKinds[index].ApartSame + (HoldKinds[index].ApartTall - HoldKinds[index].ApartSame) * t) * small / 0.4604f;
    }

    private readonly Dictionary<int, (string Joint, Quaternion K)[]> holdShapes = new();

    /// <summary>The fingers for it: between the two sizes' (in eighths), mirrored for the other hand than it was solved for.</summary>
    private (string Joint, Quaternion K)[] HoldShapeOf(int kindIndex, int entry, bool lead, int side, float t) {
        var step = (int)MathF.Round(t * 8);
        var key = ((((kindIndex * 4 + entry) * 2 + (lead ? 1 : 0)) * 2 + side) * 16) + step;
        lock(holdShapes) {
            if(holdShapes.TryGetValue(key, out var made)) return made;
            var kind = HoldKinds[kindIndex];
            HoldHand same = kind.Same[entry], tall = kind.Tall[Math.Min(entry, kind.Tall.Length - 1)];
            var (a, b, solvedSide) = lead ? (same.AJoints, tall.AJoints, same.ASide) : (same.BJoints, tall.BJoints, same.BSide);
            made = new (string, Quaternion)[HoldJoints.Length];
            for(var j = 0; j < HoldJoints.Length; j++) {
                var from = a[j];
                var to = Quaternion.Dot(from, b[j]) < 0 ? Quaternion.Negate(b[j]) : b[j];
                var k = Quaternion.Normalize(Quaternion.Lerp(from, to, step / 8f));
                if(side != solvedSide) k = new Quaternion(k.X, -k.Y, -k.Z, k.W);
                made[j] = (HoldJoints[j], k);
            }
            holdShapes[key] = made;
            return made;
        }
    }
}
