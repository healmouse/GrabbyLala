using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.Havok.Animation.Rig;

namespace GrabbySlappy;

// Kissing, the legs: how the body gets its lips to a spot too low (or too far) for a lean - worked out from the spot,
// on the body's own lengths (the "kneeling to kiss" simulation). Two ways, the cheaper one that reaches taken:
//   - standing: stepped in up to 30 cm, leant forward from the ankles, the hips lowered by bent knees;
//   - on both knees: the knees slid forward (never past the spot), the thighs from leant a little forward, through
//     upright, to sat right back on the heels.
// Worked out flat, side on (forward / up, in the plane through the body and the spot), once for a spot; then the real
// legs are put there every frame, and the back, neck and head do the rest as ever (Kiss.cs).
public sealed partial class Plugin {
    private struct KissLegs {
        public bool Ok, Kneel;
        public float Step, Lean, Drop, Sit, KneeZ, Hinge, Miss;   // (lengths: of the body's size 1; Drop below 0: up on tiptoes by that much)
        public float Bow;                                         // (down by hand, past sat on the heels: folded forward over the knees - radians at the hips)
        public float Cost;                                        // (how hard it is on the body: the least of the ways tried)
        public Vector2 Spot;                                      // (what it was worked out for)
        public float Yaw;                                         // (which way the body's turned for it)
    }

    /// <summary>How someone's legs are for kissing, kept from one kiss to the next: down on the knees, they stay down
    /// after a kiss (till they walk off) - and the next kiss takes them up or down from there, not from standing.</summary>
    private sealed class KissStance {
        public KissLegs From, To;      // (going from one way of standing / kneeling to another...)
        public float T = 1f;           // (...this far along)
        public float W;                // (how far into any of it - 0: as the game has the legs)
        public bool Held;              // (no kiss on, still down on the knees)
        public Vector3 At;             // (where they were when the kiss ended: walked off from there, they get up)
        public int KissedFrame = -1, DoneFrame = -1;
        // (where the legs are drawn: gliding after where the spot wants them - a hand slid down a body takes them down smoothly)
        public bool Shown;
        public float BowShown;
        public float YawShown, HingeShown, KneelShown;   // (KneelShown: how far down on the knees - 0 to 1, glided to like the rest)
        public Vector3 HaraShown;
        public readonly Vector3[] KneeShown = new Vector3[2], AnkleShown = new Vector3[2], FootShown = new Vector3[2];
    }

    private readonly Dictionary<nint, KissStance> kissStances = new();
    private readonly Dictionary<nint, (Vector3 At, int Frame, int Moved)> kissMoves = new();   // (where each one stood last frame - and when they last moved)

    private readonly Dictionary<nint, KissLegs> kissLegs = new();
    private const float KissKneeUp = 0.055f, KissAnkleUp = 0.045f;   // (a knee / an ankle joint above the floor it rests on)
    private static readonly float[] KissStandMost = { 38f, 26f, 26f, 34f, 30f }, KissKneelMost = { 95f, 30f, 30f, 38f, 34f }, KissBackMost = { 12f, 6f, 6f, 20f, 25f };
    private static readonly float[] KissSits = { -12f, 0f, 12f, 24f, 36f, 48f, 58f, 68f };

    // (the body side on, at rest - size 1: x forward, y up)
    private struct KissSide {
        public Vector2 Hara, Hip, Knee, Ankle;
        public Vector2 S0, S1, S2, S3, S4;   // (up the back: hips' joint -> lower back -> upper back -> neck -> head -> lips)
        public float Thigh, Shin;
    }

    private static Vector2 Pitch(float angle, Vector2 v) {   // (a positive angle: forward and down)
        float c = MathF.Cos(angle), s = MathF.Sin(angle);
        return new Vector2(c * v.X + s * v.Y, -s * v.X + c * v.Y);
    }

    private static float Wrap(float a) => a - MathF.Tau * MathF.Floor((a + MathF.PI) / MathF.Tau);

    private static void SideBody(in KissSide b, Vector2 hips, ReadOnlySpan<float> ang, Span<Vector2> p, out float total) {
        p[0] = hips;
        total = ang[0]; p[1] = p[0] + Pitch(total, b.S0);
        total += ang[1]; p[2] = p[1] + Pitch(total, b.S1);
        total += ang[2]; p[3] = p[2] + Pitch(total, b.S2);
        total += ang[3]; p[4] = p[3] + Pitch(total, b.S3);
        total += ang[4]; p[5] = p[4] + Pitch(total, b.S4);
    }

    /// <summary>The lean, side on (as Kiss.cs does it in the round): each joint a share of the way, the head turned to
    /// face the skin, the rest putting the lips back. Returns how far short the lips end up.</summary>
    private static float SideReach(in KissSide b, Vector2 hips, Vector2 target, Vector2 facing, float[] most, Span<float> ang, out Vector2 headAt, out Vector2 lipsAt) {
        Span<Vector2> p = stackalloc Vector2[6];
        const float deg = MathF.PI / 180f;
        for(var j = 0; j < 5; j++) ang[j] = 0f;
        float total;
        for(var pass = 0; pass < 8; pass++)
            for(var j = 0; j < 5; j++) {
                SideBody(b, hips, ang, p, out total);
                Vector2 a = p[5] - p[j], c = target - p[j];
                if(a.LengthSquared() < 1e-10f || c.LengthSquared() < 1e-10f) continue;
                var d = Wrap(MathF.Atan2(a.Y, a.X) - MathF.Atan2(c.Y, c.X));
                ang[j] = Math.Clamp(ang[j] + d * (pass < 7 ? 0.4f : 1f), -KissBackMost[j] * deg, most[j] * deg);
            }
        if(facing != Vector2.Zero) {
            SideBody(b, hips, ang, p, out total);
            var looks = Pitch(total, Vector2.UnitX);
            var turn = Wrap(MathF.Atan2(looks.Y, looks.X) - MathF.Atan2(-facing.Y, -facing.X));
            ang[4] = Math.Clamp(ang[4] + Math.Clamp(turn, -40f * deg, 40f * deg), -KissBackMost[4] * deg, (most[4] + 25f) * deg);
            for(var pass = 0; pass < 6; pass++)
                for(var j = 0; j < 4; j++) {
                    SideBody(b, hips, ang, p, out total);
                    Vector2 a = p[5] - p[j], c = target - p[j];
                    if(a.LengthSquared() < 1e-10f || c.LengthSquared() < 1e-10f) continue;
                    var d = Wrap(MathF.Atan2(a.Y, a.X) - MathF.Atan2(c.Y, c.X));
                    ang[j] = Math.Clamp(ang[j] + d * (pass < 5 ? 0.5f : 1f), -KissBackMost[j] * deg, (most[j] + 8f) * deg);
                }
        }
        SideBody(b, hips, ang, p, out total);
        headAt = p[4];
        lipsAt = p[5];
        return Vector2.Distance(p[5], target);
    }

    /// <summary>For a hand: the back bent only as far as brings the shoulder (the end of the chain here) within reach of
    /// the spot - the hips' hinge and the two joints of the back; within reach already: not at all. Returns how far out
    /// of reach it's left.</summary>
    private static float SideReachHand(in KissSide b, Vector2 hips, Vector2 target, float within, float[] most, Span<float> ang) {
        Span<Vector2> p = stackalloc Vector2[6];
        const float deg = MathF.PI / 180f;
        for(var j = 0; j < 5; j++) ang[j] = 0f;
        for(var pass = 0; pass < 10; pass++)
            for(var j = 0; j < 3; j++) {
                SideBody(b, hips, ang, p, out _);
                var far = Vector2.Distance(p[5], target);
                if(far <= within) { pass = 10; break; }
                var want = target + (p[5] - target) / far * within;
                Vector2 a = p[5] - p[j], c = want - p[j];
                if(a.LengthSquared() < 1e-10f || c.LengthSquared() < 1e-10f) continue;
                var d = Wrap(MathF.Atan2(a.Y, a.X) - MathF.Atan2(c.Y, c.X));
                ang[j] = Math.Clamp(ang[j] + d * (pass < 9 ? 0.4f : 1f), -KissBackMost[j] * deg, most[j] * deg);
            }
        SideBody(b, hips, ang, p, out _);
        return MathF.Max(0f, Vector2.Distance(p[5], target) - within);
    }

    private static float SideBowed(ReadOnlySpan<float> ang, float[] most, out float sum) {
        const float deg = MathF.PI / 180f;
        var cost = 0f;
        sum = 0f;
        for(var j = 0; j < 3; j++) { var part = MathF.Max(ang[j], 0f) / (most[j] * deg); cost += part * part; sum += ang[j]; }
        return cost;
    }

    private static float SideStrain(ReadOnlySpan<float> ang, float[] most) {
        const float deg = MathF.PI / 180f;
        var sum = 0f;
        for(var j = 0; j < 5; j++) {
            var part = ang[j] >= 0 ? ang[j] / (most[j] * deg) : -ang[j] / (KissBackMost[j] * deg);
            sum += part * part;
        }
        return sum;
    }

    /// <summary>Standing: where the hips' joint goes (and the knee, for what's in its way).</summary>
    private static Vector2 SideStanding(in KissSide b, float drop, float lean, float step, out Vector2 knee) {
        var ankle = b.Ankle + new Vector2(step, 0f);
        var hip = ankle + Pitch(lean, b.Hip - b.Ankle) - new Vector2(0.3f * drop, drop);
        var far = MathF.Min(Vector2.Distance(hip, ankle), b.Thigh + b.Shin - 1e-4f);
        var bend = MathF.Acos(Math.Clamp((b.Thigh * b.Thigh + far * far - b.Shin * b.Shin) / (2 * b.Thigh * far), -1f, 1f));
        knee = hip + b.Thigh * Pitch(-bend, (ankle - hip) / MathF.Max(far, 1e-4f));
        return hip - (b.Hip - b.Hara);
    }

    private static Vector2 SideKneeling(in KissSide b, float kneeZ, float sit) =>
        new Vector2(kneeZ, KissKneeUp) + b.Thigh * new Vector2(-MathF.Sin(sit), MathF.Cos(sit)) - (b.Hip - b.Hara);

    /// <summary>The legs for a spot (side on, size 1): standing if that's the easier - else on the knees.</summary>
    private static KissLegs SideSolve(in KissSide b, Vector2 target, Vector2 facing, float stop, float within = 0f, bool tiptoe = false, bool bend = true) {
        var hand = within > 0f;   // (for a hand: the shoulder within that far of the spot - the back bent no more than that takes)
        const float deg = MathF.PI / 180f;
        Span<float> ang = stackalloc float[5];
        var best = new KissLegs { Spot = target };
        var least = float.MaxValue;
        // (up and down only: nobody's slid forward or back to a spot - not stepped in, not leant from the ankles; the knees go
        // down where they'd drop, a hand's width ahead of the feet)
        for(var step = 0f; step <= 0.001f; step += 0.1f) {
            for(var lean = 0f; lean <= 0.01f; lean += 5f)
                for(var d = bend && tiptoe && !hand ? -2 : 0; d < (bend ? 5 : 1); d++) {
                    // (below 0: up on tiptoes - for the shorter of two whose mouths meet; dearer than a bent knee, by the height)
                    var drop = d switch { -2 => -KissTiptoe, -1 => -KissTiptoe * 0.5f, 0 => 0f, 1 => 0.06f, 2 => 0.12f, 3 => 0.2f, _ => 0.28f };
                    var hips = SideStanding(b, drop, lean * deg, step, out var knee);
                    var miss = hand ? SideReachHand(b, hips, target, within, KissStandMost, ang) : SideReach(b, hips, target, facing, KissStandMost, ang, out _, out _);
                    var cost = (hand ? SideBowed(ang, KissStandMost, out _) : SideStrain(ang, KissStandMost)) + (drop < 0f ? -6f * drop : 3.5f * drop) + 0.5f * (lean / 10f) * (lean / 10f) + 0.5f * (step / 0.3f) * (step / 0.3f) + 40f * miss
                        + 30f * MathF.Max(0f, knee.X - (stop - 0.10f));   // (bent knees never pushed into the other one's legs)
                    if(cost < least) { least = cost; best = new KissLegs { Ok = true, Kneel = false, Step = step, Lean = lean * deg, Drop = drop, Hinge = ang[0], Miss = miss, Spot = target }; }
                }
        }
        foreach(var sitDeg in KissSits)
            for(var k = 0; k < (bend ? 1 : 0); k++) {
                var kneeZ = MathF.Min(0.12f, MathF.Max(stop, 0f));
                var sit = sitDeg * deg;
                var hips = SideKneeling(b, kneeZ, sit);
                if(hand) {
                    // (1.6: getting down on the knees for a grab - a bow's the easier, till it's a deep one; folded right over
                    // on the knees: dear - sat back is how a low reach is made)
                    var out_ = SideReachHand(b, hips, target, within, KissKneelMost, ang);
                    var price = 1.6f + SideBowed(ang, KissKneelMost, out var bowed) + 0.5f * (sitDeg / 68f) * (sitDeg / 68f) + 0.6f * MathF.Max(0f, kneeZ - 0.15f) + 40f * out_
                        + 1.5f * MathF.Max(0f, bowed - 55f * deg) / (30f * deg);
                    if(price < least) { least = price; best = new KissLegs { Ok = true, Kneel = true, Sit = sit, KneeZ = kneeZ, Hinge = ang[0], Miss = out_, Spot = target }; }
                    continue;
                }
                var miss = SideReach(b, hips, target, facing, KissKneelMost, ang, out var headAt, out var lipsAt);
                // (0.8: getting down on the knees at all; sat back, the knees a long way forward: a little each; the face through the floor: no)
                var cost = 0.8f + SideStrain(ang, KissKneelMost) + 0.5f * (sitDeg / 68f) * (sitDeg / 68f) + 0.6f * MathF.Max(0f, kneeZ - 0.15f) + 40f * miss;
                if(headAt.Y < 0.07f || lipsAt.Y < 0.015f) cost += 5f;
                if(cost < least) { least = cost; best = new KissLegs { Ok = true, Kneel = true, Sit = sit, KneeZ = kneeZ, Hinge = ang[0], Miss = miss, Spot = target }; }
            }
        best.Cost = least;
        return best;
    }

    private const float KissTiptoe = 0.055f;   // (heels off the floor: the body that much higher, at size 1)
    private bool kissLegsTiptoe;               // (the legs asked for next may go up on tiptoes: the shorter of two, mouth to mouth)

    private static unsafe Vector2 KissFlat(hkaPose* pose, float unit, int index) { var at = RestTransform(pose, index).At; return new Vector2(at.Z, at.Y) / unit; }

    private static unsafe void MoveSubtree(Body body, hkaPose* pose, int root, Vector3 by, HashSet<int> touched) {
        if(by == Vector3.Zero) return;
        foreach(var index in Subtree(body, pose, root)) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            touched.Add(index);
            bone->Translation.X += by.X; bone->Translation.Y += by.Y; bone->Translation.Z += by.Z;
        }
    }

    /// <summary>The legs put where the spot (the body's own axes) wants them: the body turned to it, stepped in or
    /// lowered - or down on the knees; eased from how they were for the last spot. No kiss on (<paramref name="kissing"/>
    /// false): held as they were left. False: out of reach whatever they do, and nothing of the legs' to keep up
    /// (nothing touched).</summary>
    private unsafe bool KissLegsApply(nint actor, Body body, hkaPose* pose, int count, float unit, Vector3 lips, Vector3 goal, Vector3 facing, float w, bool kissing, out bool kneels, float armsWithin = 0f) {
        kneels = false;
        kissStances.TryGetValue(actor, out var stance);
        if(!kissing && stance == null) return false;
        // (walking: no crouching, no kneeling - whatever's held or kissed; they get up as they go)
        if(Root(actor, out var rootNow, out _, out _)) {
            if(kissMoves.Count > 64) kissMoves.Clear();
            kissMoves.TryGetValue(actor, out var move);
            if(move.Frame == renderFrame - 1 && Vector3.Distance(rootNow, move.At) > 0.004f) move.Moved = renderFrame;
            if(move.Frame != renderFrame) { move.At = rootNow; move.Frame = renderFrame; }
            kissMoves[actor] = move;
            if(move.Moved > 0 && move.Moved >= renderFrame - 20) {
                if(stance == null) return kissing;
                kissing = false; stance.Held = false; stance.KissedFrame = -100;
            }
        }
        int hara = BoneIndex(body, pose, "n_hara"), back1 = BoneIndex(body, pose, "j_sebo_b"), back2 = BoneIndex(body, pose, "j_sebo_c"),
            neck = BoneIndex(body, pose, "j_kubi"), head = BoneIndex(body, pose, "j_kao");
        Span<int> thigh = stackalloc int[2], knee = stackalloc int[2], ankle = stackalloc int[2], toe = stackalloc int[2];
        for(var side = 0; side < 2; side++) {
            var n = SideName[side];
            thigh[side] = BoneIndex(body, pose, "j_asi_a_" + n); knee[side] = BoneIndex(body, pose, "j_asi_b_" + n);
            ankle[side] = BoneIndex(body, pose, "j_asi_d_" + n); toe[side] = BoneIndex(body, pose, "j_asi_e_" + n);
            if(thigh[side] < 0 || knee[side] < 0 || ankle[side] < 0 || toe[side] < 0 || thigh[side] >= count || knee[side] >= count || ankle[side] >= count || toe[side] >= count) return kissing;   // (no legs to move: the lean alone)
        }
        if(hara < 0 || back1 < 0 || back2 < 0 || neck < 0 || head < 0 || hara >= count) return kissing;

        // the body at rest, side on, at size 1
        var b = new KissSide { Hara = KissFlat(pose, unit, hara), Hip = KissFlat(pose, unit, thigh[0]), Knee = KissFlat(pose, unit, knee[0]), Ankle = KissFlat(pose, unit, ankle[0]) };
        b.S0 = KissFlat(pose, unit, back1) - b.Hara; b.S1 = KissFlat(pose, unit, back2) - KissFlat(pose, unit, back1); b.S2 = KissFlat(pose, unit, neck) - KissFlat(pose, unit, back2); b.S3 = KissFlat(pose, unit, head) - KissFlat(pose, unit, neck);
        b.S4 = new Vector2(lips.Z, lips.Y) / unit;
        if(armsWithin > 0f) {
            // (for a hand: it's the shoulder that's brought within reach, not the lips)
            var shoulder = BoneIndex(body, pose, "j_ude_a_l");
            if(shoulder < 0 || shoulder >= count) return kissing;
            b.S2 = KissFlat(pose, unit, shoulder) - KissFlat(pose, unit, back2);
            b.S3 = b.S4 = Vector2.Zero;
        }
        b.Thigh = Vector2.Distance(b.Hip, b.Knee); b.Shin = Vector2.Distance(b.Knee, b.Ankle);
        if(b.Thigh < 0.05f || b.Shin < 0.05f || !float.IsFinite(b.Thigh) || !float.IsFinite(b.Shin)) return kissing;

        var dt = Math.Clamp(lastDt, 0.001f, 0.1f);
        if(kissing && float.IsNaN(goal.X)) {
            // (carried on as they are - the legs put there early in the frame, for the arms' sake: HandsLegs)
            if(stance == null) return false;
            stance.KissedFrame = renderFrame;
            stance.Held = false;
        } else if(kissing && kissLegsManual is { } manual) {
            // (down by hand - the crouch key and the wheel: just these legs)
            if(stance == null) kissStances[actor] = stance = new KissStance();
            stance.From = stance.To = manual;
            stance.KissedFrame = renderFrame;
            stance.Held = false;
        } else if(kissing) {
            // which way the spot is (never turned further round than 70 degrees to it); worked out once for a spot
            // (again if it's moved a good way)
            var yawTo = new Vector2(goal.X, goal.Z).LengthSquared() > 0.0025f * unit * unit ? Math.Clamp(MathF.Atan2(goal.X, goal.Z), -1.22f, 1.22f) : 0f;
            var ahead = new Vector3(MathF.Sin(yawTo), 0f, MathF.Cos(yawTo));
            var target = new Vector2(Vector3.Dot(goal, ahead), goal.Y) / unit;
            if(stance == null || !stance.To.Ok || stance.KissedFrame < renderFrame - 2 || Vector2.Distance(stance.To.Spot, target) > 0.06f) {
                var faces = new Vector2(Vector3.Dot(facing, ahead), facing.Y);
                faces = faces.LengthSquared() > 0.04f ? Vector2.Normalize(faces) : Vector2.Zero;
                var found = SideSolve(b, target, faces, MathF.Min(target.X - 0.02f, 0.6f), armsWithin / unit, kissLegsTiptoe && armsWithin <= 0f);   // (the knees never slid further than 60 cm from where they stand)
                found.Yaw = yawTo;
                if(!found.Ok || found.Miss > 0.25f) {
                    if(stance == null) return false;   // (out of reach, and no legs of theirs to keep as they are)
                } else {
                    if(stance == null) kissStances[actor] = stance = new KissStance();
                    stance.From = stance.To = found;
                }
            }
            stance!.KissedFrame = renderFrame;
            stance.Held = false;
        } else {
            // no kiss on: down on the knees, they stay down - till they've walked off
            if(!Root(actor, out var standsAt, out _, out _)) return false;
            if(stance!.KissedFrame >= renderFrame - 1 && stance.To.Kneel && stance.W > 0.5f) { stance.Held = true; stance.At = standsAt; }
            else if(stance.Held && Vector3.Distance(standsAt, stance.At) > 0.05f) stance.Held = false;
        }
        if(stance.DoneFrame == renderFrame) return true;   // (once a frame)
        stance.DoneFrame = renderFrame;
        var slow = stance.To.Kneel;
        stance.W = Math.Clamp(stance.W + (kissing || stance.Held || CrouchLevelOf(actor) > 0.001f ? dt : -dt) / (slow ? 0.9f : 0.5f), 0f, 1f);
        if(stance.W <= 0f && !kissing) { kissStances.Remove(actor); return false; }
        kneels = stance.To.Kneel;
        var all = SmoothStep(stance.W);
        var glide = 1f - MathF.Exp(-dt * 3f);   // (how much of the way to where they're wanted the legs go, a frame)
        w = Math.Clamp(w, 0f, 1f);

        if(!Read(pose, hara, out var haraAt, out _)) return true;
        if(!stance.Shown) { stance.YawShown = 0f; stance.HingeShown = 0f; stance.KneelShown = 0f; stance.BowShown = 0f; stance.HaraShown = haraAt; }
        stance.BowShown += ((stance.To.Kneel ? stance.To.Bow : 0f) - stance.BowShown) * glide;
        stance.YawShown += (stance.To.Yaw - stance.YawShown) * glide;
        stance.HingeShown += ((stance.To.Kneel ? MathF.Max(stance.To.Hinge, 0f) : 0f) - stance.HingeShown) * glide;
        stance.KneelShown += ((stance.To.Kneel ? 1f : 0f) - stance.KneelShown) * glide;
        var yaw = stance.YawShown;
        var forward = new Vector3(MathF.Sin(yaw), 0f, MathF.Cos(yaw));
        var left = new Vector3(MathF.Cos(yaw), 0f, -MathF.Sin(yaw));
        // turned to the spot; down on the knees: the hips tipped forward with the bow (most of the hinge is theirs - it
        // comes back up with the kiss, the legs don't)
        RotateSubtree(body, pose, hara, haraAt, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw * all), kissTouched);
        if(stance.HingeShown > 0.02f && w > 0f) RotateSubtree(body, pose, hara, haraAt, Quaternion.CreateFromAxisAngle(left, 0.6f * stance.HingeShown * w * all), kissTouched);
        // folded forward (the crouch key, all the way down): over at the hips, the back and the neck curled on a little more -
        // whatever else is going on; the arms go with it (hung straight down, they'd be through the floor)
        armsHang = 1f;
        if(stance.BowShown > 0.005f) {
            var folded = stance.BowShown * all;
            RotateSubtree(body, pose, hara, haraAt, Quaternion.CreateFromAxisAngle(left, folded), kissTouched);
            for(var curl = 0; curl < 3; curl++) {
                var joint = curl == 0 ? back1 : curl == 1 ? back2 : neck;
                if(Read(pose, joint, out var curlAt, out _)) RotateSubtree(body, pose, joint, curlAt, Quaternion.CreateFromAxisAngle(left, folded * (curl == 2 ? 0.12f : 0.15f)), kissTouched);
            }
            armsHang = 1f - Math.Clamp(folded / CrouchBowMost, 0f, 1f);
        }

        // the hips: where this way of standing / kneeling has them
        var hipsTo = stance.To.Kneel ? SideKneeling(b, stance.To.KneeZ, stance.To.Sit) : SideStanding(b, stance.To.Drop, stance.To.Lean, stance.To.Step, out _);
        var haraTo = forward * (hipsTo.X * unit) + Vector3.UnitY * (hipsTo.Y * unit);
        stance.HaraShown += (haraTo - stance.HaraShown) * glide;

        for(var side = 0; side < 2; side++) {
            if(!Read(pose, thigh[side], out var hipNow, out _) || !Read(pose, knee[side], out var kneeNow, out _) || !Read(pose, ankle[side], out var ankleNow, out _) ||
               !Read(pose, toe[side], out var toeNow, out _)) continue;
            var aside = RestTransform(pose, thigh[side]).At.X;   // (how far to its own side this leg is)
            float upper = Vector3.Distance(hipNow, kneeNow), lower = Vector3.Distance(kneeNow, ankleNow);
            var footNow = SafeNormal(toeNow - ankleNow, forward);
            if(!stance.Shown) { stance.KneeShown[side] = kneeNow; stance.AnkleShown[side] = ankleNow; stance.FootShown[side] = footNow; }
            var legs = stance.To;
            Vector3 kneeAt, ankleAt, footAt;
            if(legs.Kneel) {
                // (sat back: the knees a little apart - the other one's feet go between them)
                var apart = aside * (1f + 0.5f * Math.Clamp(legs.Sit / (68f * MathF.PI / 180f), 0f, 1f));
                kneeAt = left * apart + forward * (legs.KneeZ * unit) + Vector3.UnitY * (KissKneeUp * unit);
                var flat = MathF.Sqrt(MathF.Max(b.Shin * b.Shin - (KissKneeUp - KissAnkleUp) * (KissKneeUp - KissAnkleUp), 0f)) * unit;
                ankleAt = kneeAt - forward * flat + Vector3.UnitY * ((KissAnkleUp - KissKneeUp) * unit);
                footAt = SafeNormal(-forward * 0.11f - Vector3.UnitY * 0.03f, -forward);
            } else {
                // (the foot stays where it stands - stepped in: that much further on; the knee: forward of the line from the hip to it)
                ankleAt = ankleNow + forward * (legs.Step * unit);
                // (on tiptoes: the heel up and a little forward, over the ball of the foot - the toes stay where they stand)
                var heel = legs.Drop < 0f ? -legs.Drop * unit : 0f;
                if(heel > 0f) ankleAt += Vector3.UnitY * heel + forward * (0.3f * heel);
                var hipAt = haraTo + (hipNow - haraAt);
                var toAnkle = ankleAt - hipAt;
                var far = Math.Clamp(toAnkle.Length(), MathF.Abs(upper - lower) + 0.005f, (upper + lower) * 0.999f);
                var bend = MathF.Acos(Math.Clamp((upper * upper + far * far - lower * lower) / (2 * upper * far), -1f, 1f));
                var along = SafeNormal(toAnkle, -Vector3.UnitY);
                var outward = SafeNormal(forward - along * Vector3.Dot(forward, along), forward);
                kneeAt = hipAt + (along * MathF.Cos(bend) + outward * MathF.Sin(bend)) * upper;
                footAt = heel > 0f ? SafeNormal(toeNow - ankleAt, footNow) : footNow;
            }
            stance.KneeShown[side] += (kneeAt - stance.KneeShown[side]) * glide;
            stance.AnkleShown[side] += (ankleAt - stance.AnkleShown[side]) * glide;
            stance.FootShown[side] = SafeNormal(stance.FootShown[side] + (footAt - stance.FootShown[side]) * glide, footAt);
            // (kept for after the hips have gone: where this leg's joints are to be)
            kissLegKnee[side] = Vector3.Lerp(kneeNow, stance.KneeShown[side], all);
            kissLegAnkle[side] = Vector3.Lerp(ankleNow, stance.AnkleShown[side], all);
            kissLegFoot[side] = SafeNormal(Vector3.Lerp(footNow, stance.FootShown[side], all), footNow);
        }
        stance.Shown = true;
        MoveSubtree(body, pose, hara, (stance.HaraShown - haraAt) * all, kissTouched);
        for(var side = 0; side < 2; side++) {
            if(!Read(pose, thigh[side], out var hipNow, out _) || !Read(pose, knee[side], out var kneeNow, out _)) continue;
            var first = FromTo(kneeNow - hipNow, kissLegKnee[side] - hipNow);
            if(float.IsFinite(first.W) && float.IsFinite(first.X)) RotateSubtree(body, pose, thigh[side], hipNow, first, kissTouched);
            if(!Read(pose, knee[side], out var kneeAfter, out _) || !Read(pose, ankle[side], out var ankleAfter, out _)) continue;
            var second = FromTo(ankleAfter - kneeAfter, kissLegAnkle[side] - kneeAfter);
            if(float.IsFinite(second.W) && float.IsFinite(second.X)) RotateSubtree(body, pose, knee[side], kneeAfter, second, kissTouched);
            if(!Read(pose, ankle[side], out var ankleLast, out _) || !Read(pose, toe[side], out var toeLast, out _)) continue;
            var third = FromTo(toeLast - ankleLast, kissLegFoot[side]);
            if(float.IsFinite(third.W) && float.IsFinite(third.X)) RotateSubtree(body, pose, ankle[side], ankleLast, third, kissTouched);
        }
        return true;
    }

    private static readonly string[] HandsLegsBack = { "j_sebo_a", "j_sebo_b", "j_sebo_c" };

    // (the arms as they hang, kept so while the legs tip the body under them - else they swing with the hips' lean, and
    // swing back the moment something else has the legs: ArmsNote before, ArmsPutBack after)
    private float armsHang = 1f;   // (how much of that: less, folded forward by hand - KissLegsApply says)
    private const float CrouchBowMost = 80f * MathF.PI / 180f;
    private readonly Quaternion[] armsWere = new Quaternion[2];
    private readonly bool[] armsHad = new bool[2];

    private unsafe void ArmsNote(Body body, hkaPose* pose, int count) {
        for(var side = 0; side < 2; side++) {
            var upper = BoneIndex(body, pose, "j_ude_a_" + SideName[side]);
            armsHad[side] = upper >= 0 && upper < count && Read(pose, upper, out _, out armsWere[side]);
        }
    }

    private unsafe void ArmsPutBack(Body body, hkaPose* pose, int count, HandHold?[]? holds) {
        ArmsPutBackNow(body, pose, count, holds);
        armsHang = 1f;
    }

    private unsafe void ArmsPutBackNow(Body body, hkaPose* pose, int count, HandHold?[]? holds) {
        for(var side = 0; side < 2; side++) {
            if(!armsHad[side] || (holds != null && side < holds.Length && holds[side] is { Releasing: false })) continue;
            var upper = BoneIndex(body, pose, "j_ude_a_" + SideName[side]);
            if(upper < 0 || upper >= count || !Read(pose, upper, out var at, out var now)) continue;
            var back = Quaternion.Normalize(armsWere[side] * Quaternion.Inverse(now));
            if(armsHang < 0.999f) back = Quaternion.Slerp(Quaternion.Identity, back.W < 0 ? Quaternion.Negate(back) : back, MathF.Max(armsHang, 0f));
            if(float.IsFinite(back.W) && float.IsFinite(back.X) && MathF.Abs(back.W) < 0.999999f) RotateSubtree(body, pose, upper, at, back, kissTouched);
        }
    }

    private readonly Dictionary<nint, int> handsBowFrame = new();   // (the frame each one's bow was last seen to)

    /// <summary>Whoever's bow nobody saw to this frame (their hands not posed any more - let go, and done): let out here.</summary>
    private unsafe void HandsBowsLeft() {
        if(handsBowLast.Count == 0) { if(handsBowFrame.Count > 0) handsBowFrame.Clear(); return; }
        kissScratch.Clear();
        foreach(var who in handsBowLast.Keys) if(!handsBowFrame.TryGetValue(who, out var seen) || seen != renderFrame) kissScratch.Add(who);
        foreach(var who in kissScratch) {
            hkaPose* pose = ObjectAlive(who) ? Pose(who, out _) : null;
            if(pose == null || pose->ModelInSync == 0 || pose->Skeleton == null) { handsBowLast.Remove(who); handsBow.Remove(who); handsBowFrame.Remove(who); continue; }
            var count = Math.Min(Math.Min(pose->Skeleton->Bones.Length, pose->ModelPose.Length), Math.Min(pose->LocalPose.Length, pose->Skeleton->ReferencePose.Length));
            if(count <= 0 || count > 4096) continue;
            HandsBowOut(who, HandBody(who), pose, count);
        }
    }

    private readonly Dictionary<nint, (Vector3 Goal, float Within, int Shoulder, float All)> handsBowLast = new();   // (what each one last bowed to - let out by, once the hands have let go)

    /// <summary>The hands have let go: the bow to what they held let out over a moment (not gone in a frame - the back
    /// and the arms with it), the legs kept as they are meanwhile.</summary>
    private unsafe void HandsBowOut(nint actor, Body body, hkaPose* pose, int count) {
        if(!handsBowLast.TryGetValue(actor, out var last)) return;
        handsBowFrame[actor] = renderFrame;
        var bow = (handsBow.TryGetValue(actor, out var had) ? had : 1f) - Math.Clamp(lastDt, 0.001f, 0.1f) / 0.45f;
        var unit = KissUnit(body, pose, count);
        if(bow <= 0f || unit <= 0f || kissWeight.ContainsKey(actor)) { handsBowLast.Remove(actor); handsBow.Remove(actor); return; }
        handsBow[actor] = bow;
        kissBefore.Clear();
        for(var i = 0; i < count; i++) {
            var bone = BoneAt(pose, i, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) return;
            kissBefore[i] = StartOf(body, i, *bone);
        }
        kissTouched.Clear();
        ArmsNote(body, pose, count);
        // (the head: held up as it was while the hands held - let down to how the legs alone leave it, with the bow)
        var head = BoneIndex(body, pose, "j_kao");
        Quaternion? headWas = head >= 0 && head < count && Read(pose, head, out _, out var headTurn) ? headTurn : null;
        if(kissStances.ContainsKey(actor)) KissLegsApply(actor, body, pose, count, unit, Vector3.Zero, default, Vector3.Zero, 0f, false, out _);
        HandsBack(body, pose, count, last.Goal, last.Within, last.Shoulder, last.All * SmoothStep(bow), headWas, SmoothStep(bow));
        ArmsPutBack(body, pose, count, null);
        if(kissTouched.Count > 0) KissDone(actor, body, pose, count);
    }

    private readonly Dictionary<nint, float> handsBow = new();   // (how much of the bow to a grab each one's got: let out for a kiss, back after)

    /// <summary>The back bent only as far as it takes to get the shoulder within reach of what the hands hold (each
    /// joint a share, none past 30 degrees - <paramref name="all"/> of that), and the head held most of the way up.</summary>
    private unsafe void HandsBack(Body body, hkaPose* pose, int count, Vector3 goal, float within, int shoulderOf, float all, Quaternion? headBefore, float headUp = 1f) {
        var head = BoneIndex(body, pose, "j_kao");
        var headWas = Quaternion.Identity;
        var hasHead = head >= 0 && head < count;
        if(hasHead && headBefore is { } given) headWas = given;
        else if(hasHead) hasHead = Read(pose, head, out _, out headWas);
        if(all > 0.001f && shoulderOf >= 0) {
            Span<float> used = stackalloc float[3];
            for(var pass = 0; pass < 4; pass++)
                for(var j = 0; j < HandsLegsBack.Length; j++) {
                    var joint = BoneIndex(body, pose, HandsLegsBack[j]);
                    if(joint < 0 || joint >= count || !Read(pose, joint, out var pivot, out _) || !Read(pose, shoulderOf, out var shoulderNow, out _)) continue;
                    var far = Vector3.Distance(shoulderNow, goal);
                    if(far <= within) { pass = 4; break; }
                    Vector3 a = shoulderNow - pivot, c = goal + (shoulderNow - goal) / far * within - pivot;
                    if(a.LengthSquared() < 1e-8f || c.LengthSquared() < 1e-8f) continue;
                    var angle = MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(a), Vector3.Normalize(c)), -1f, 1f));
                    var step = MathF.Min(angle * (pass < 3 ? 0.4f : 1f), 30f * MathF.PI / 180f * all - used[j]);
                    if(!(step > 0.0005f) || !float.IsFinite(angle) || angle < 1e-5f) continue;
                    var turn = Quaternion.Slerp(Quaternion.Identity, FromTo(a, c), step / angle);
                    if(!float.IsFinite(turn.W) || !float.IsFinite(turn.X)) continue;
                    RotateSubtree(body, pose, joint, pivot, turn, kissTouched);
                    used[j] += step;
                }
        }
        if(hasHead && kissTouched.Count > 0 && Read(pose, head, out var headAt, out var headNow)) {
            var back = Quaternion.Normalize(headWas * Quaternion.Inverse(headNow));
            var angle = 2f * MathF.Acos(Math.Clamp(MathF.Abs(back.W), 0f, 1f));
            if(angle > 0.02f && float.IsFinite(angle)) {
                // (three quarters of the way back up - never by more than 55 degrees: a neck only goes so far)
                var turn = Quaternion.Slerp(Quaternion.Identity, back.W < 0 ? Quaternion.Negate(back) : back, MathF.Min(0.75f, 55f * MathF.PI / 180f / angle) * Math.Clamp(headUp, 0f, 1f));
                if(float.IsFinite(turn.W) && float.IsFinite(turn.X)) RotateSubtree(body, pose, head, headAt, turn, kissTouched);
            }
        }
    }

    /// <summary>Someone's hands on what they hold: if that's out of the arms' reach as they stand (low down, too far
    /// off), their legs take them to it - and their back bends the rest - before the arms are posed. Down on the knees,
    /// they stay down after, as after a kiss.</summary>
    private unsafe void HandsLegs(nint actor, Body body, hkaPose* pose, HandHold?[] hands, Vector3 rootAt, Quaternion rootTurn, Vector3 rootScale) {
        if(pose->Skeleton == null || carryPosed.Contains(actor) || carryCarriers.Contains(actor)) return;
        // (whether they crouch and kneel to a grab: each one's own setting - yours here, a pair's as they sent it)
        var crouches = SelfActor() is { } me && me.Address == actor ? config.GrabCrouchOn : RemoteFor(actor)?.GrabCrouch ?? false;
        if(CrouchLevelOf(actor) > 0.001f) crouches = false;   // (down by hand - the crouch key: the legs are where the wheel has them, nothing worked out for a grab)
        var count = Math.Min(Math.Min(pose->Skeleton->Bones.Length, pose->ModelPose.Length), Math.Min(pose->LocalPose.Length, pose->Skeleton->ReferencePose.Length));
        var neck = BoneIndex(body, pose, "j_kubi");
        if(count <= 0 || count > 4096 || neck < 0 || neck >= count || !Read(pose, neck, out var neckAt, out _)) return;
        var toModel = Quaternion.Inverse(rootTurn);
        var sum = Vector3.Zero;
        var held = 0;
        var need = false;
        var armLong = 0f;
        int reachSide = -1, firstSide = -1;   // (the shoulder of the hand that can't reach - else of the first that holds)
        var rootScaleless = KissUnit(body, pose, count);
        if(rootScaleless <= 0f) return;
        for(var side = 0; side < 2; side++) {
            var hold = hands[side];
            if(hold == null || hold.Leash || hold.Slap || hold.Releasing || hold.Actor == 0 || hold.Actor == actor || hold.SurfaceWorld == Vector3.Zero) continue;
            if(hold.Zone >= 0 && hold.Zone < ZoneDef.All.Length && ZoneDef.All[hold.Zone].Kind == ZoneKind.Hand) continue;   // (a hand held - walking hand in hand: not something to crouch to)
            var s = SideName[side];
            int upper = BoneIndex(body, pose, "j_ude_a_" + s), fore = BoneIndex(body, pose, "j_ude_b_" + s), hand = BoneIndex(body, pose, "j_te_" + s);
            if(!Read(pose, upper, out var shoulder, out _) || !Read(pose, fore, out var elbow, out _) || !Read(pose, hand, out var wrist, out _)) continue;
            // (where the hand's wanted: the skin point it's on - slid over the body, that's where it's been slid to - as it's drawn now)
            var spotWorld = hold.SurfaceWorld;
            if(hold.ClickedVertex >= 0 && hold.ClickedCloud is { Done: true } on && hold.ClickedVertex < on.Vertices.Count) {
                var theirPose = Pose(hold.Actor, out _);
                if(theirPose != null && theirPose->ModelInSync != 0 && Root(hold.Actor, out var theirAt, out var theirTurn, out var theirScale) &&
                   SkinPointNow(BodyFor(hold.Actor), theirPose, on, on.Vertices[hold.ClickedVertex], out var skinAt, out _))
                    spotWorld = theirAt + Vector3.Transform(skinAt * theirScale, theirTurn);
            }
            var spot = Vector3.Transform(spotWorld - rootAt, toModel) / rootScale;
            if(!float.IsFinite(spot.X) || !float.IsFinite(spot.Y) || !float.IsFinite(spot.Z)) continue;
            var arm = Vector3.Distance(shoulder, elbow) + Vector3.Distance(elbow, wrist);
            arm += 0.07f * rootScaleless;   // (to the middle of the palm)
            if(Vector3.Distance(shoulder, spot) > 0.9f * arm) { need = true; if(reachSide < 0) reachSide = upper; }
            if(firstSide < 0) firstSide = upper;
            armLong = MathF.Max(armLong, arm);
            sum += spot;
            held++;
        }
        kissStances.TryGetValue(actor, out var stance);
        if(!crouches) need = false;   // (off: nobody's taken down to a grab - legs that are down already (a kiss) are still put there first, below)
        if(held == 0) { HandsBowOut(actor, body, pose, count); return; }
        if(!need && stance == null) { handsBowLast.Remove(actor); return; }
        var unit = KissUnit(body, pose, count);
        if(unit <= 0f) return;
        // kissing too: the legs are the kiss's - put where it has them now, before the arms are posed (so the hands land
        // from the body as it'll be), and nothing more asked of them here
        if(stance != null && stance.KissedFrame >= renderFrame - 1 && (kissWeight.ContainsKey(actor) || (kissLegTargets.TryGetValue(actor, out var kissedOn) && kissedOn >= renderFrame - 1))) {
            kissBefore.Clear();
            for(var i = 0; i < count; i++) {
                var bone = BoneAt(pose, i, hkaPose.PropagateOrNot.DontPropagate);
                if(bone == null) return;
                kissBefore[i] = StartOf(body, i, *bone);
            }
            kissTouched.Clear();
            ArmsNote(body, pose, count);
            var kissHead = BoneIndex(body, pose, "j_kao");
            Quaternion? kissHeadWas = kissHead >= 0 && kissHead < count && Read(pose, kissHead, out _, out var kissHeadTurn) ? kissHeadTurn : null;
            KissLegsApply(actor, body, pose, count, unit, Vector3.Zero, new Vector3(float.NaN), Vector3.Zero, 1f, true, out _);
            // (the bow to what the hands hold: let out as the kiss takes the body over - not dropped at once, and not
            // snapped back to once the kiss is done: HandsBack)
            // (as much of it as the kiss isn't on: going as the lips go in, coming back as they come away)
            var bowTo = 1f - Math.Clamp(kissWeight.TryGetValue(actor, out var kissed) ? kissed : 0f, 0f, 1f);
            var bowed = handsBow.TryGetValue(actor, out var bowHad) ? bowHad : 1f;
            var bowStep = Math.Clamp(lastDt, 0.001f, 0.1f) / 0.3f;
            var out_ = handsBow[actor] = bowed + Math.Clamp(bowTo - bowed, -bowStep, bowStep);
            if(crouches && out_ > 0f && held > 0) HandsBack(body, pose, count, sum / held, 0.9f * armLong, reachSide >= 0 ? reachSide : firstSide, SmoothStep(out_), kissHeadWas, SmoothStep(out_));   // (the head held up, too: only as much as the kiss isn't on)
            ArmsPutBack(body, pose, count, null);
            handsBowFrame[actor] = renderFrame;
            if(kissTouched.Count > 0) KissDone(actor, body, pose, count);
            return;
        }
        if(!crouches) {
            // (off: nothing's asked of the legs for a grab - down on the knees still from a kiss, they're put there as they
            // are, here, before the arms)
            if(stance == null) return;
            kissBefore.Clear();
            for(var i = 0; i < count; i++) {
                var bone = BoneAt(pose, i, hkaPose.PropagateOrNot.DontPropagate);
                if(bone == null) return;
                kissBefore[i] = StartOf(body, i, *bone);
            }
            kissTouched.Clear();
            ArmsNote(body, pose, count);
            KissLegsApply(actor, body, pose, count, unit, Vector3.Zero, default, Vector3.Zero, 0f, false, out _);
            ArmsPutBack(body, pose, count, null);
            if(kissTouched.Count > 0) KissDone(actor, body, pose, count);
            return;
        }
        // (the shoulder brought to within nine tenths of an arm of it - and no nearer)
        var goal = sum / held;
        var within = 0.9f * armLong;
        var shoulderOf = reachSide >= 0 ? reachSide : firstSide;
        kissBefore.Clear();
        for(var i = 0; i < count; i++) {
            var bone = BoneAt(pose, i, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) return;
            kissBefore[i] = StartOf(body, i, *bone);
        }
        kissTouched.Clear();
        // (the head: not hung down with the back - held up most of the way to how it was)
        var head = BoneIndex(body, pose, "j_kao");
        var headWas = Quaternion.Identity;
        var hasHead = head >= 0 && head < count && Read(pose, head, out _, out headWas);
        var asked = need || (stance != null && stance.To.Kneel);
        // (after a kiss: bowed to the hands again little by little - half a second of it)
        if(handsBow.Count > 64) handsBow.Clear();
        var bow = handsBow[actor] = MathF.Min(1f, (handsBow.TryGetValue(actor, out var bowWas) ? bowWas : 1f) + Math.Clamp(lastDt, 0.001f, 0.1f) / 0.5f);
        ArmsNote(body, pose, count);
        if(KissLegsApply(actor, body, pose, count, unit, Vector3.Zero, goal, Vector3.Zero, 1f, asked, out _, within) && asked && kissStances.TryGetValue(actor, out stance)) {
            var bent = SmoothStep(Math.Clamp(stance.W, 0f, 1f));
            HandsBack(body, pose, count, goal, within, shoulderOf, bent * SmoothStep(bow), hasHead ? headWas : null);
            if(handsBowLast.Count > 64) handsBowLast.Clear();
            handsBowLast[actor] = (goal, within, shoulderOf, bent);
            handsBowFrame[actor] = renderFrame;
        }
        else handsBowLast.Remove(actor);
        ArmsPutBack(body, pose, count, null);
        if(kissTouched.Count > 0) KissDone(actor, body, pose, count);
    }

    private readonly Vector3[] kissLegKnee = new Vector3[2], kissLegAnkle = new Vector3[2], kissLegFoot = new Vector3[2];

    /// <summary>No kiss on: whoever's still down on their knees from one, kept there (and got up once they walk off).</summary>
    private unsafe void KissStancesHold() {
        if(kissStances.Count == 0) return;
        kissScratch.Clear();
        foreach(var who in kissStances.Keys) kissScratch.Add(who);
        foreach(var who in kissScratch) {
            var stance = kissStances[who];
            if(stance.DoneFrame == renderFrame) continue;   // (kissing: done with the kiss)
            if(!ObjectAlive(who) || carryPosed.Contains(who) || carryCarriers.Contains(who)) { kissStances.Remove(who); continue; }
            var pose = Pose(who, out _);
            if(pose == null || pose->ModelInSync == 0 || pose->Skeleton == null) continue;
            var body = HandBody(who);
            var head = BoneIndex(body, pose, "j_kao");
            var count = Math.Min(Math.Min(pose->Skeleton->Bones.Length, pose->ModelPose.Length), Math.Min(pose->LocalPose.Length, pose->Skeleton->ReferencePose.Length));
            if(head < 0 || count <= 0 || count > 4096 || head >= count) continue;
            var unit = KissUnit(body, pose, count);
            if(unit <= 0f) continue;
            kissBefore.Clear();
            var whole = true;
            for(var i = 0; i < count; i++) {
                var bone = BoneAt(pose, i, hkaPose.PropagateOrNot.DontPropagate);
                if(bone == null) { whole = false; break; }
                kissBefore[i] = StartOf(body, i, *bone);
            }
            if(!whole) continue;
            kissTouched.Clear();
            var restHead = RestTransform(pose, head).Turn;
            ArmsNote(body, pose, count);
            KissLegsApply(who, body, pose, count, unit, KissLipsOf(who, pose, head, restHead, unit), default, default, 0f, false, out _);
            ArmsPutBack(body, pose, count, SelfActor() is { } mine && mine.Address == who ? hands : RemoteFor(who)?.Hands);
            if(kissTouched.Count > 0) KissDone(who, body, pose, count);
        }
    }
}
