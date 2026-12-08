using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;

namespace GrabbySlappy;

// The fight's poses, put on the bones each frame (the render hook, after the hands):
//   - a punch / a kick: wound up, thrown, held a moment, taken back - the arm or leg aimed bone by bone, the body turned
//     or leaned with it; a block: both forearms up; a hit taken: the body jolts back; staggered: it sways, bent over.
//   - knocked out: the death falls (FightData.cs - made in a simulation: floor poses, and a way down into them from any
//     pose). Each bone's turn against its parent goes from what the animation has to the floor pose's, by way of a
//     passing pose, slow at first and stopping dead on the floor - arms, head and tail a little behind the body, each
//     bouncing a touch as it lands; the hips are put where the pose has them. Getting up: the same, eased back.
public sealed partial class Plugin {
    private sealed class FightSkeleton {
        public int Count;
        public int[] Data = Array.Empty<int>(), Mirror = Array.Empty<int>();   // each bone's place in the poses' bone list (-1: none) - and its other side's
        public byte[] Group = Array.Empty<byte>();
        public bool[] RestIfMissing = Array.Empty<bool>();
        public int Hara = -1;
    }

    private readonly Dictionary<nint, FightSkeleton> fightSkeletons = new();

    // (how far each part runs behind the hips on the way down, seconds - and how much of the way it bounces back)
    private static readonly float[] FightLag = { 0f, 0.05f, 0f, 0.02f, 0.04f, 0.03f, 0.06f, 0.09f, 0.12f, 0.06f, 0.10f, 0.14f, 0.18f, 0.22f };
    private static readonly float[] FightBounce = { 0.02f, 0.05f, 0.02f, 0.035f, 0.05f, 0.03f, 0.06f, 0.08f, 0.10f, 0.10f, 0.10f, 0.10f, 0.10f, 0.10f };
    private const float FightFallTime = 0.75f;   // (40% faster than the simulation had it)
    // (bones the floor poses don't name that still belong to the body's own shape: back at rest against their parent)
    private static readonly string[] FightRestBones = { "j_kosi", "j_sebo_", "j_sako_", "j_asi_c_", "j_asi_e_", "n_hkata_", "n_hhiji_", "n_hte_", "n_hizasoubi_", "j_oya_" };

    private static byte FightGroupOf(string name) {
        if(name.StartsWith("j_kubi", StringComparison.Ordinal) || name == "j_kao") return 1;
        if(name.StartsWith("j_asi_a", StringComparison.Ordinal)) return 2;
        if(name.StartsWith("j_asi_b", StringComparison.Ordinal) || name.StartsWith("j_asi_c", StringComparison.Ordinal)) return 3;
        if(name.StartsWith("j_asi_d", StringComparison.Ordinal) || name.StartsWith("j_asi_e", StringComparison.Ordinal)) return 4;
        if(name.StartsWith("j_sako", StringComparison.Ordinal)) return 5;
        if(name.StartsWith("j_ude_a", StringComparison.Ordinal)) return 6;
        if(name.StartsWith("j_ude_b", StringComparison.Ordinal)) return 7;
        if(name.StartsWith("j_te_", StringComparison.Ordinal)) return 8;
        if(name.StartsWith("n_sippo_", StringComparison.Ordinal) && name.Length == 9 && name[8] is >= 'a' and <= 'e') return (byte)(9 + (name[8] - 'a'));
        return 255;   // (as its parent)
    }

    private unsafe FightSkeleton FightSkeletonOf(hkaPose* pose, int count) {
        var key = (nint)pose->Skeleton;
        if(fightSkeletons.TryGetValue(key, out var known) && known.Count == count) return known;
        if(fightSkeletons.Count > 32) fightSkeletons.Clear();
        var made = new FightSkeleton { Count = count, Data = new int[count], Mirror = new int[count], Group = new byte[count], RestIfMissing = new bool[count] };
        var bones = pose->Skeleton->Bones;
        var parents = pose->Skeleton->ParentIndices;
        for(var i = 0; i < count; i++) {
            var name = bones[i].Name.String ?? string.Empty;
            made.Data[i] = Array.IndexOf(FightData.Bones, name);
            var other = name.EndsWith("_l", StringComparison.Ordinal) ? name[..^2] + "_r" : name.EndsWith("_r", StringComparison.Ordinal) ? name[..^2] + "_l" : name;
            made.Mirror[i] = Array.IndexOf(FightData.Bones, other);
            if(name == "n_hara") made.Hara = i;
            foreach(var rest in FightRestBones) if(name.StartsWith(rest, StringComparison.Ordinal)) made.RestIfMissing[i] = true;
            var group = FightGroupOf(name);
            int parent = parents[i];
            made.Group[i] = group != 255 ? group : parent >= 0 && parent < i ? made.Group[parent] : (byte)0;
        }
        return fightSkeletons[key] = made;
    }

    /// <summary>How far down a part is (0: as animated, 1: on the floor), <paramref name="t"/> seconds into the fall.</summary>
    private static float FightFallAmount(double t, float lag, float bounce) {
        var x = (float)t - lag;
        if(x <= 0) return 0;
        if(x < FightFallTime) { var s = x / FightFallTime; return s * s; }
        var after = x - FightFallTime;
        return 1 - bounce * MathF.Exp(-after / 0.11f) * MathF.Abs(MathF.Sin(MathF.PI * after / 0.17f));
    }

    private static Quaternion FightTurn(Quaternion q, bool mirror) => mirror ? new Quaternion(q.X, -q.Y, -q.Z, q.W) : q;

    /// <summary>Every frame (render): the fighters posed - you, and the pairs who say they fight.</summary>
    private unsafe void ApplyFight() {
        var now = clock.Elapsed.TotalSeconds;
        if((FightActive || now - fightMe.UpAt < FightUpTime) && SelfActor() is { } self) PoseFighter(self.Address, fightMe, now);
        if(testClone != 0 && (fightDummy.In || fightDummy.Down || now - fightDummy.UpAt < FightUpTime)) PoseFighter(testClone, fightDummy, now);
        foreach(var remote in remotes.Values) {
            var f = remote.Fight;
            if(remote.Owner != 0 && (f.In || f.Down || now - f.UpAt < FightUpTime)) PoseFighter(remote.Owner, f, now);
        }
    }

    private unsafe void PoseFighter(nint actor, FightSide f, double now) {
        var pose = Pose(actor, out _);
        if(pose == null || pose->ModelInSync == 0 || pose->Skeleton == null || !Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return;
        var body = HandBody(actor);
        var head = BoneIndex(body, pose, "j_kao");   // (first: a new skeleton forgets what was written on the old one)
        var dt = Math.Clamp(lastDt, 0f, 0.1f);
        f.BlockWeight = Math.Clamp(f.BlockWeight + (f.Block && !f.Down ? dt : -dt) / 0.1f, 0f, 1f);
        var downNow = f.Down || now - f.UpAt < FightUpTime;
        var swingT = (float)(now - f.AttackAt);
        var swinging = !downNow && f.AttackKind >= 0 && f.AttackKind < FightMoves.Length && swingT >= 0 &&
                       swingT < FightMoves[f.AttackKind].Wind + FightMoves[f.AttackKind].Out + FightMoves[f.AttackKind].Hold + FightMoves[f.AttackKind].Back;
        var flinchT = (float)(now - f.FlinchAt);
        var flinching = !downNow && flinchT >= 0 && flinchT < 0.35f;
        var staggering = !downNow && f.Stagger;
        if(downNow || swinging || flinching || staggering || f.BlockWeight > 0) {
            var count = Math.Min(Math.Min(pose->Skeleton->Bones.Length, pose->ModelPose.Length), Math.Min(pose->LocalPose.Length, pose->Skeleton->ReferencePose.Length));
            if(count <= 0 || count > 4096) return;
            // everything from what the game has (not from what was put on it last frame)
            var starts = new hkQsTransformf[count];
            var before = new Dictionary<int, hkQsTransformf>(count);
            for(var i = 0; i < count; i++) {
                var bone = BoneAt(pose, i, hkaPose.PropagateOrNot.DontPropagate);
                if(bone == null) return;
                starts[i] = StartOf(body, i, *bone);
                *bone = starts[i];
                before[i] = starts[i];
            }
            var touched = new HashSet<int>();
            if(downNow) FightFall(pose, starts, count, f, now, touched);
            else {
                var waist = BoneIndex(body, pose, "j_sebo_a");
                const float deg = MathF.PI / 180;
                if(flinching) {
                    var k = 1 - flinchT / 0.35f;
                    FightTurnAt(body, pose, waist, Vector3.UnitX, -11 * deg * k * k * Math.Clamp(f.FlinchSize, 0.2f, 2f), touched);
                }
                if(staggering) {
                    FightTurnAt(body, pose, waist, Vector3.UnitX, 17 * deg, touched);
                    FightTurnAt(body, pose, waist, Vector3.UnitZ, MathF.Sin((float)(now * 6.5)) * 9 * deg, touched);
                    FightTurnAt(body, pose, BoneIndex(body, pose, "j_kubi"), Vector3.UnitX, 18 * deg, touched);
                }
                if(f.BlockWeight > 0 && !swinging) {
                    var w = SmoothStep(f.BlockWeight);
                    for(var side = 0; side < 2; side++) {
                        var sx = side == 0 ? 1f : -1f;   // (left: +X)
                        var n = SideName[side];
                        FightAim(body, pose, $"j_ude_a_{n}", $"j_ude_b_{n}", new Vector3(sx * 0.22f, -0.6f, 0.75f), w, touched);
                        FightAim(body, pose, $"j_ude_b_{n}", $"j_te_{n}", new Vector3(-sx * 0.2f, 0.95f, 0.25f), w, touched);
                        if(w > 0.5f) FightFist(body, pose, side, touched);
                    }
                }
                if(swinging) FightSwing(body, pose, f, swingT, waist, touched);
            }
            foreach(var index in touched) {
                if(index < 0 || index >= count) continue;
                var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
                if(bone != null) body.Last[index] = new Written { Valid = true, Base = starts[index], Result = *bone };
            }
            // (the face's, the hair's, a hat's skeleton: carried along with the bone each hangs on)
            MoveHungSkeletons(actor, pose, before);
        }
        if(Read(pose, head, out var headAt, out _)) {
            f.Head = rootAt + Vector3.Transform(headAt * rootScale, rootTurn);
            f.HeadAt = now;
        }
    }

    private unsafe void FightTurnAt(Body body, hkaPose* pose, int index, Vector3 axis, float angle, HashSet<int> touched) {
        if(index < 0 || !float.IsFinite(angle) || !Read(pose, index, out var at, out _)) return;
        RotateSubtree(body, pose, index, at, Quaternion.CreateFromAxisAngle(axis, angle), touched);
    }

    /// <summary>A bone (and what hangs off it) turned so it points from itself to <paramref name="next"/> the way given.</summary>
    private unsafe void FightAim(Body body, hkaPose* pose, string bone, string next, Vector3 way, float weight, HashSet<int> touched) {
        var index = BoneIndex(body, pose, bone);
        if(index < 0 || weight <= 0 || !Read(pose, index, out var at, out _) || !Read(pose, BoneIndex(body, pose, next), out var nextAt, out _)) return;
        var turn = FromTo(nextAt - at, way);
        RotateSubtree(body, pose, index, at, Quaternion.Slerp(Quaternion.Identity, turn, Math.Clamp(weight, 0f, 1f)), touched);
    }

    private unsafe void FightFist(Body body, hkaPose* pose, int side, HashSet<int> touched) {
        wrapHold = null;   // (no grab's finger wrapping carried over)
        tubeOn = contactOn = false;
        GripFingersPose(body, pose, side, touched, 0f);
    }

    /// <summary>A punch or a kick, <paramref name="t"/> seconds in.</summary>
    private unsafe void FightSwing(Body body, hkaPose* pose, FightSide f, float t, int waist, HashSet<int> touched) {
        const float deg = MathF.PI / 180;
        var move = FightMoves[f.AttackKind];
        float w, s;   // how much of it is on (0: the animation's own pose), and where from wound up (0) to thrown (1)
        if(t < move.Wind) { w = SmoothStep(t / move.Wind); s = 0; }
        else if(t < move.Wind + move.Out) { w = 1; s = SmoothStep((t - move.Wind) / move.Out); }
        else if(t < move.Wind + move.Out + move.Hold) { w = 1; s = 1; }
        else { w = 1 - SmoothStep(Math.Clamp((t - move.Wind - move.Out - move.Hold) / move.Back, 0f, 1f)); s = 1; }
        var heavy = f.AttackKind >= 2;
        // (light ones: left, right, left... - heavy ones: the right)
        var side = heavy ? 1 : f.AttackCount & 1;
        var sx = side == 0 ? 1f : -1f;
        var n = SideName[side];
        if(f.AttackKind is 0 or 2) {
            // a punch: the shoulder thrown in behind it
            FightTurnAt(body, pose, waist, Vector3.UnitY, -sx * (heavy ? 30 : 12) * deg * (2 * s - 1) * w, touched);
            var thrown = new Vector3(-sx * 0.12f, heavy ? 0.12f : 0.05f, 1f);
            FightAim(body, pose, $"j_ude_a_{n}", $"j_ude_b_{n}", Vector3.Lerp(new Vector3(sx * 0.35f, -0.75f, -0.55f), thrown, s), w, touched);
            FightAim(body, pose, $"j_ude_b_{n}", $"j_te_{n}", Vector3.Lerp(new Vector3(sx * 0.1f, 0.55f, 0.8f), thrown, s), w, touched);
            if(w > 0.5f) FightFist(body, pose, side, touched);
        } else {
            // a kick: the knee brought up, the leg thrown out - the body leaning back off it
            FightTurnAt(body, pose, waist, Vector3.UnitX, -(heavy ? 22 : 10) * deg * w * (0.4f + 0.6f * s), touched);
            var thrown = new Vector3(sx * 0.08f, heavy ? 0.55f : 0f, 1f);
            FightAim(body, pose, $"j_asi_a_{n}", $"j_asi_b_{n}", Vector3.Lerp(new Vector3(sx * 0.12f, -0.25f, 1f), thrown, s), w, touched);
            FightAim(body, pose, $"j_asi_b_{n}", $"j_asi_d_{n}", Vector3.Lerp(new Vector3(0f, -1f, -0.15f), thrown, s), w, touched);
        }
    }

    /// <summary>The whole body on its way to the floor pose (or back up off it): every bone worked out from its parent.</summary>
    private unsafe void FightFall(hkaPose* pose, hkQsTransformf[] starts, int count, FightSide f, double now, HashSet<int> touched) {
        var info = FightSkeletonOf(pose, count);
        var parents = pose->Skeleton->ParentIndices;
        var reference = pose->Skeleton->ReferencePose;
        var which = Math.Clamp(f.DownPose, 0, FightData.Deaths.Length - 1);
        var death = FightData.Deaths[which];
        var via = f.Down && FightData.DeathVia[which] >= 0 ? FightData.Vias[FightData.DeathVia[which]] : null;
        var t = now - f.DownAt;
        // (getting up: everything together, eased)
        var up = f.Down ? 0f : 1 - SmoothStep(Math.Clamp((float)((now - f.UpAt) / FightUpTime), 0f, 1f));
        // (the poses were made on a body whose hips stand about this high: a smaller / bigger skeleton lies lower / higher)
        var size = info.Hara >= 0 ? Math.Clamp(reference[info.Hara].Translation.Y / 0.95f, 0.35f, 1.7f) : 1f;
        if(!float.IsFinite(size)) size = 1;
        var rest = new Quaternion[count];
        var startTurn = new Quaternion[count];
        var startDelta = new Quaternion[count];   // (each bone's turn from its rest, model space - as animated)
        var newDelta = new Quaternion[count];
        var newTurn = new Quaternion[count];
        var newAt = new Vector3[count];
        for(var i = 0; i < count; i++) {
            int parent = parents[i];
            var local = reference[i].Rotation;
            var localTurn = Quaternion.Normalize(new Quaternion(local.X, local.Y, local.Z, local.W));
            var linked = parent >= 0 && parent < i;
            rest[i] = linked ? Quaternion.Normalize(rest[parent] * localTurn) : localTurn;
            var start = starts[i];
            startTurn[i] = Quaternion.Normalize(new Quaternion(start.Rotation.X, start.Rotation.Y, start.Rotation.Z, start.Rotation.W));
            var startAt = ToVector(start.Translation);
            startDelta[i] = Quaternion.Normalize(startTurn[i] * Quaternion.Inverse(rest[i]));
            if(!linked || !float.IsFinite(startTurn[i].W)) {
                newDelta[i] = startDelta[i]; newTurn[i] = startTurn[i]; newAt[i] = startAt;
                continue;
            }
            // its turn against its parent: as animated, and as the floor pose has it
            var from = Quaternion.Normalize(Quaternion.Inverse(startDelta[parent]) * startDelta[i]);
            var at = f.DownMirror ? info.Mirror[i] : info.Data[i];
            var to = at >= 0 && death[at].LengthSquared() > 0.5f ? FightTurn(death[at], f.DownMirror) : info.RestIfMissing[i] ? Quaternion.Identity : from;
            int group = info.Group[i];
            var u = f.Down ? FightFallAmount(t, FightLag[group], FightBounce[group]) : up;
            Quaternion turn;
            if(via != null && at >= 0 && via[at].LengthSquared() > 0.5f) {
                var mid = FightTurn(via[at], f.DownMirror);
                turn = Quaternion.Slerp(Quaternion.Slerp(from, mid, u), Quaternion.Slerp(mid, to, u), u);
            } else turn = Quaternion.Slerp(from, to, u);
            newDelta[i] = Quaternion.Normalize(newDelta[parent] * turn);
            newTurn[i] = Quaternion.Normalize(newDelta[i] * rest[i]);
            // (its place: as far from its parent as it was - the body's own lengths - turned with the parent)
            var off = Vector3.Transform(startAt - ToVector(starts[parent].Translation), Quaternion.Inverse(startTurn[parent]));
            newAt[i] = newAt[parent] + Vector3.Transform(off, newTurn[parent]);
            if(i == info.Hara) {
                var hips = FightData.DeathHips[which] * size;
                if(f.DownMirror) hips.X = -hips.X;
                if(via != null) {
                    var midHips = FightData.ViaHips[FightData.DeathVia[which]] * size;
                    newAt[i] = Vector3.Lerp(Vector3.Lerp(startAt, midHips, u), Vector3.Lerp(midHips, hips, u), u);
                } else newAt[i] = Vector3.Lerp(startAt, hips, u);
            }
            if(!float.IsFinite(newTurn[i].W) || !float.IsFinite(newAt[i].X) || !float.IsFinite(newAt[i].Y) || !float.IsFinite(newAt[i].Z)) {
                newDelta[i] = startDelta[i]; newTurn[i] = startTurn[i]; newAt[i] = startAt;
                continue;
            }
            var bone = BoneAt(pose, i, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            bone->Translation.X = newAt[i].X; bone->Translation.Y = newAt[i].Y; bone->Translation.Z = newAt[i].Z;
            bone->Rotation.X = newTurn[i].X; bone->Rotation.Y = newTurn[i].Y; bone->Rotation.Z = newTurn[i].Z; bone->Rotation.W = newTurn[i].W;
            touched.Add(i);
        }
    }
}
