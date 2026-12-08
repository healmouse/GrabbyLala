using System;
using System.Collections.Generic;
using System.Numerics;

namespace GrabbySlappy;

// Holding hands (an example pose: the smaller character's right hand in the taller one's left, the taller 1.3x her size).
// The two hands meet at a spot found from both characters: between their holding shoulders (55% of the way from the
// leader's), at a height between where each arm hangs to (the leader's 57% of an arm below its shoulder, the
// follower's 101%), a little in front of them. Each palm, its facing and its fingers' way are kept in that pair's frame
// (X: leader's shoulder to the follower's, Y: up, Z: back), sizes in arm lengths; the fingers exactly as posed.
public sealed partial class Plugin {
    /// <summary>Can you take this one's hand: with "grab with hands" on, anyone's - and a synced pair's always.</summary>
    private bool HoldsHandsWith(nint actor) => config.UseHands || IsPair(actor);

    private static readonly (string Joint, Quaternion K)[] HoldLead = new (string, Quaternion)[] { ("j_hito_a", new(0.1130f, -0.1130f, 0.4404f, 0.8834f)), ("j_hito_b", new(0.2167f, -0.2402f, 0.7833f, 0.5309f)), ("iv_hito_c", new(0.2167f, -0.2402f, 0.7833f, 0.5309f)), ("j_naka_a", new(0.0804f, -0.0804f, 0.3368f, 0.9347f)), ("j_naka_b", new(0.1591f, -0.2009f, 0.8394f, 0.4793f)), ("iv_naka_c", new(0.1591f, -0.2009f, 0.8394f, 0.4793f)), ("j_kusu_a", new(0.0428f, -0.0428f, 0.3951f, 0.9166f)), ("j_kusu_b", new(0.1154f, -0.1858f, 0.8451f, 0.4878f)), ("iv_kusu_c", new(0.1154f, -0.1858f, 0.8451f, 0.4878f)), ("j_ko_a", new(-0.0443f, 0.0443f, 0.3867f, 0.9201f)), ("j_ko_b", new(0.1010f, -0.0820f, 0.7931f, 0.5950f)), ("iv_ko_c", new(0.1010f, -0.0820f, 0.7931f, 0.5950f)), ("j_oya_a", new(-0.0215f, -0.0755f, -0.1320f, 0.9881f)), ("j_oya_b", new(0.1203f, -0.2021f, 0.1446f, 0.9611f)) };
    private static readonly (string Joint, Quaternion K)[] HoldFollow = new (string, Quaternion)[] { ("j_hito_a", new(0.0889f, 0.0889f, -0.4940f, 0.8603f)), ("j_hito_b", new(0.1023f, 0.1315f, -0.9666f, 0.1949f)), ("iv_hito_c", new(0.1023f, 0.1315f, -0.9666f, 0.1949f)), ("j_naka_a", new(0.0574f, 0.0574f, -0.5533f, 0.8290f)), ("j_naka_b", new(0.0189f, 0.0796f, -0.9741f, 0.2108f)), ("iv_naka_c", new(0.0189f, 0.0796f, -0.9741f, 0.2108f)), ("j_kusu_a", new(0.0026f, 0.0026f, -0.6309f, 0.7759f)), ("j_kusu_b", new(-0.0132f, 0.1063f, -0.9738f, 0.2006f)), ("iv_kusu_c", new(-0.0132f, 0.1063f, -0.9738f, 0.2006f)), ("j_ko_a", new(-0.0460f, -0.0460f, -0.6257f, 0.7773f)), ("j_ko_b", new(0.0147f, 0.2742f, -0.9540f, 0.1207f)), ("iv_ko_c", new(0.0147f, 0.2742f, -0.9540f, 0.1207f)), ("j_oya_a", new(0.0242f, -0.0109f, -0.0283f, 0.9992f)), ("j_oya_b", new(0.5825f, 0.0144f, 0.2192f, 0.7826f)) };

    /// <summary>The fingers for holding hands: the leader's are a right hand's, the follower's a left hand's
    /// (mirrored for the other hand).</summary>
    private static (string Joint, Quaternion K)[] HoldShape(bool lead, int side) {
        var shape = lead ? HoldLead : HoldFollow;
        var shapeSide = lead ? 1 : 0;
        return side == shapeSide ? shape : Array.ConvertAll(shape, j => (j.Joint, new Quaternion(j.K.X, -j.K.Y, -j.K.Z, j.K.W)));
    }

    /// <summary>Two characters holding hands: where this one's palm goes, its facing and its fingers' way (world).
    /// Lead: the smaller one (its hand behind); the bigger one's hand is always the one in front.
    /// The same answer for both characters, either way round.</summary>
    private unsafe bool HandMeet(nint me, int mySide, nint other, int otherSide, out Vector3 palm, out Vector3 face, out Vector3 fingers, out bool lead) {
        palm = face = fingers = default;
        lead = false;
        if(!ShoulderNow(me, mySide, out var myShoulder, out var myArm, out var myForward) ||
           !ShoulderNow(other, otherSide, out var otherShoulder, out var otherArm, out var otherForward)) return false;
        // the smaller one leads (its hand at the back), by arm length (the same size: whichever, but the same for both)
        lead = MathF.Abs(myArm - otherArm) > 0.002f ? myArm < otherArm : me < other;
        var (shoulderA, armA, forwardA, leaderSide) = lead ? (myShoulder, myArm, myForward, mySide) : (otherShoulder, otherArm, otherForward, otherSide);
        var (shoulderB, armB) = lead ? (otherShoulder, otherArm) : (myShoulder, myArm);
        var x = shoulderB - shoulderA;
        x.Y = 0;
        var apart = x.Length();
        // the example's way round: the leader's right hand (the follower on its right); holding with its left, all
        // of it mirrored (the follower on its left) - "in front" comes from that, not from where they face
        var mirrored = leaderSide == 0;
        x = apart > 0.05f ? x / apart : SafeNormal(Vector3.Cross(forwardA, Vector3.UnitY) * (mirrored ? -1 : 1), Vector3.UnitX);
        var forward = SafeNormal(Vector3.Cross(Vector3.UnitY, x) * (mirrored ? -1 : 1), Vector3.UnitZ);
        var arm = (armA + armB) / 2;
        var meet = shoulderA + x * apart * 0.55f;
        meet.Y = ((shoulderA.Y - 0.573f * armA) + (shoulderB.Y - 1.014f * armB)) / 2;
        meet += forward * 0.184f * arm;
        // further apart: the arms reach out to each other (the meeting spot moves up and between them, as little as
        // it takes for both to reach it); only past both arms' full length together does it come apart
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
        Vector3 Pair(float px, float py, float pz) => x * px + Vector3.UnitY * py - forward * pz;
        if(lead) {
            palm = meet + Pair(-0.0125f, -0.0067f, 0.044f) * arm;
            face = SafeNormal(Pair(0.602f, 0.035f, -0.798f), forward);
            fingers = SafeNormal(Pair(0.406f, -0.874f, 0.268f), -Vector3.UnitY);
        } else {
            palm = meet + Pair(0.0125f, 0.0067f, -0.044f) * arm;
            face = SafeNormal(Pair(-0.122f, 0.02f, 0.992f), -forward);
            fingers = SafeNormal(Pair(-0.649f, -0.758f, -0.065f), -Vector3.UnitY);
        }
        return true;
    }

    /// <summary>One holding both the other's hands (yours, or a pair's): they face each other.</summary>
    private bool HoldsBoth(nint holder, nint held) {
        static bool Both(HandHold?[] set, nint held) =>
            set[0] is { Releasing: false, Partner: false } a && a.Actor == held && ZoneDef.All[a.Zone].Kind == ZoneKind.Hand &&
            set[1] is { Releasing: false, Partner: false } b && b.Actor == held && ZoneDef.All[b.Zone].Kind == ZoneKind.Hand;
        if(SelfActor() is { } self && holder == self.Address && Both(hands, held)) return true;
        foreach(var remote in remotes.Values) if(remote.Owner == holder && Both(remote.Hands, held)) return true;
        return false;
    }

    private bool FacingPair(nint a, nint b) => HoldsBoth(a, b) || HoldsBoth(b, a);

    /// <summary>Holding both hands, face to face: each pair of hands meets between the shoulders on that side, at
    /// about the waist, palm to palm (each palm toward the other one, the fingers down and a little out). The same
    /// spot for both characters.</summary>
    private unsafe bool FaceMeet(nint me, int mySide, nint other, int otherSide, out Vector3 palm, out Vector3 face, out Vector3 fingers, out bool lead) {
        palm = face = fingers = default;
        lead = false;
        if(!ShoulderNow(me, mySide, out var myShoulder, out var myArm, out var myForward) ||
           !ShoulderNow(other, otherSide, out var otherShoulder, out var otherArm, out _)) return false;
        lead = MathF.Abs(myArm - otherArm) > 0.002f ? myArm < otherArm : me < other;
        var x = otherShoulder - myShoulder;
        x.Y = 0;
        var apart = x.Length();
        x = apart > 0.05f ? x / apart : SafeNormal(new Vector3(myForward.X, 0, myForward.Z), Vector3.UnitZ);
        // (shared by arm length: the longer arm reaches further)
        var meet = myShoulder + (otherShoulder - myShoulder) * (myArm / (myArm + otherArm));
        meet.Y = ((myShoulder.Y - 0.8f * myArm) + (otherShoulder.Y - 0.8f * otherArm)) / 2;
        float reachA = myArm * 0.96f, reachB = otherArm * 0.96f;
        for(var i = 0; i < 12; i++) {
            var fromA = meet - myShoulder;
            if(fromA.Length() > reachA) meet = myShoulder + fromA * (reachA / fromA.Length());
            var fromB = meet - otherShoulder;
            if(fromB.Length() > reachB) meet = otherShoulder + fromB * (reachB / fromB.Length());
        }
        // out: away from the middle between you, on this hand's side
        Root(me, out var myCentre, out _, out _);
        var outward = meet - myCentre;
        outward -= x * Vector3.Dot(outward, x);
        outward.Y = 0;
        outward = SafeNormal(outward, Vector3.Cross(Vector3.UnitY, x) * (mySide == 0 ? 1 : -1));
        var arm = (myArm + otherArm) / 2;
        // (each palm its own side of the meeting spot, by about a hand's thickness - nearer, they sat inside each other)
        palm = meet - x * 0.045f * arm;
        face = SafeNormal(x + Vector3.UnitY * 0.1f, x);
        fingers = SafeNormal(-Vector3.UnitY * 0.8f + outward * 0.5f, -Vector3.UnitY);
        return true;
    }

    /// <summary>How far apart (centre to centre) two holding hands should stand at most: with a big height gap, closer -
    /// so the smaller one's arm goes up at an angle to the taller one's hanging hand, instead of straight out sideways.
    /// No limit (MaxValue) when they're about the same size.</summary>
    private float CloserApart(nint me, int mySide, nint other, int otherSide) {
        if(!ShoulderNow(me, mySide, out var myShoulder, out var myArm, out _) ||
           !ShoulderNow(other, otherSide, out var otherShoulder, out var otherArm, out _)) return float.MaxValue;
        if(!Root(me, out var myCentre, out _, out _) || !Root(other, out var otherCentre, out _, out _)) return float.MaxValue;
        var meSmall = myArm <= otherArm;
        var (shoulderA, armA, centreA) = meSmall ? (myShoulder, myArm, myCentre) : (otherShoulder, otherArm, otherCentre);
        var (shoulderB, armB, centreB) = meSmall ? (otherShoulder, otherArm, otherCentre) : (myShoulder, myArm, myCentre);
        // the taller one's hand at its lowest (arm hanging) against where the smaller one's would sit relaxed
        var lowest = shoulderB.Y - 0.96f * armB;
        if(lowest <= shoulderA.Y - 0.55f * armA) return float.MaxValue;
        // the smaller one's hand up there: reaching out only part of what its arm could, the rest of it going up
        var reach = 0.92f * armA;
        var rise = Math.Clamp(lowest - shoulderA.Y, -reach, reach);
        var outSmall = MathF.Sqrt(MathF.Max(reach * reach - rise * rise, 0)) * 0.6f;
        var outTall = 0.12f * armB;
        static float Width(Vector3 shoulder, Vector3 centre) => new Vector2(shoulder.X - centre.X, shoulder.Z - centre.Z).Length();
        return MathF.Max(Width(shoulderA, centreA) + outSmall + outTall + Width(shoulderB, centreB), 0.3f);
    }

    /// <summary>How far apart two holding hands stand comfortably: shoulder to shoulder, each arm hanging out a little
    /// (not stretched out straight to reach) - by their own sizes.</summary>
    private float NaturalApart(nint me, int mySide, nint other, int otherSide) {
        if(!ShoulderNow(me, mySide, out var myShoulder, out var myArm, out _) ||
           !ShoulderNow(other, otherSide, out var otherShoulder, out var otherArm, out _)) return float.MaxValue;
        if(!Root(me, out var myCentre, out _, out _) || !Root(other, out var otherCentre, out _, out _)) return float.MaxValue;
        // (arms round each other - /slappy cpose: close, as it was solved - HoldPoses.cs)
        var close = FacingPair(me, other) ? 0 : HoldKindApart(me, other, myArm, otherArm);
        if(close > 0) return Math.Clamp(close, 0.25f, 0.95f);
        static float Width(Vector3 shoulder, Vector3 centre) => new Vector2(shoulder.X - centre.X, shoulder.Z - centre.Z).Length();
        // (each hand ~25 degrees out from hanging straight down)
        return Math.Clamp(Width(myShoulder, myCentre) + Width(otherShoulder, otherCentre) + 0.42f * (myArm + otherArm), 0.4f, 0.95f);
    }

    /// <summary>A character's shoulder (world), its arm's length (world) and where it faces.</summary>
    private unsafe bool ShoulderNow(nint actor, int side, out Vector3 shoulder, out float arm, out Vector3 forward) {
        shoulder = forward = default;
        arm = 0;
        var pose = Pose(actor, out _);
        if(pose == null || !Root(actor, out var at, out var turn, out var scale)) return false;
        var body = BodyFor(actor);
        var s = SideName[side];
        if(!Read(pose, BoneIndex(body, pose, $"j_ude_a_{s}"), out var upper, out _) || !Read(pose, BoneIndex(body, pose, $"j_ude_b_{s}"), out var elbow, out _) ||
           !Read(pose, BoneIndex(body, pose, $"j_te_{s}"), out var wrist, out _)) return false;
        shoulder = at + Vector3.Transform(upper * scale, turn);
        arm = (Vector3.Distance(upper, elbow) + Vector3.Distance(elbow, wrist)) * scale.Y;
        forward = Vector3.Transform(Vector3.UnitZ, turn);
        return true;
    }

    // ---------------------------------------------------------------- the held hand's arm

    private readonly Dictionary<nint, HandHold?[]> partners = new();

    /// <summary>Each hand being held (by your hand or a pair's) gets its arm moved to meet the one holding it; it lets
    /// go (blending back) when that hand does.</summary>
    private void UpdatePartners() {
        var wanted = new Dictionary<(nint Actor, int Side), (nint Owner, HandHold By)>();
        void Consider(nint owner, HandHold?[] set) {
            foreach(var h in set)
                if(h is { Releasing: false, Away: false, Partner: false, Leash: false } && ZoneDef.All[h.Zone].Kind == ZoneKind.Hand)
                    wanted[(h.Actor, ZoneDef.HandSideOf(h.Zone))] = (owner, h);
        }
        if(SelfActor() is { } self) Consider(self.Address, hands);
        foreach(var remote in remotes.Values) if(remote.Owner != 0) Consider(remote.Owner, remote.Hands);
        foreach(var ((who, side), (owner, by)) in wanted) {
            // (its own hand busy with something else: it stays with that)
            if(SelfActor() is { } me && who == me.Address && hands[side] != null) continue;
            if(!partners.TryGetValue(who, out var set)) partners[who] = set = new HandHold?[2];
            var held = set[side];
            if(held == null || held.Releasing || held.Actor != owner || held.Zone != ZoneDef.HandZone(by.Side)) {
                set[side] = new HandHold {
                    Side = side, Actor = owner, Zone = ZoneDef.HandZone(by.Side), Partner = true, HasTarget = true, Size = 1,
                    Weight = held != null && held.Actor == owner ? held.Weight : 0,
                    SurfaceWorld = by.IntendedPalm, OutwardWorld = Vector3.UnitZ, UpWorld = Vector3.UnitY,
                };
            }
        }
        foreach(var (who, set) in partners)
            for(var side = 0; side < 2; side++)
                if(set[side] is { Releasing: false } held && !wanted.ContainsKey((who, side))) held.Releasing = true;
        foreach(var who in new List<nint>(partners.Keys))
            if(partners[who][0] == null && partners[who][1] == null) partners.Remove(who);
    }
}
