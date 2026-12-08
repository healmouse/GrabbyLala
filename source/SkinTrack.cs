using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;

namespace GrabbySlappy;

// Following the real mesh, exactly, in the same frame:
//  - where every skin point is right now: its bones as posed this frame (springs, the hand's bend...), times what
//    Customize+ & co did to each bone after us (measured last frame: the bone as we left it vs as it's drawn);
//  - the penis: every skin point knows how far along the shaft it is (from the rest pose), so the cross-section at
//    the hand is simply the points that far along - their middle, direction and thickness, as they are now;
//  - breasts / butt: the hand sticks to the skin points it landed on (they move, it moves with them - no jumping);
//  - the palm: its skin's depth below the palm bones is measured once from your hand's mesh.
public sealed partial class Plugin {
    private int renderFrame;

    // ---------------------------------------------------------------- what Customize+ & co do after us

    private static Matrix4x4 ToMatrix(Vector3 at, Quaternion turn, Vector3 scale) =>
        Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(turn) * Matrix4x4.CreateTranslation(at);

    /// <summary>Bone update (end): the bones as we leave them, to compare with how they're drawn.</summary>
    private unsafe void RecordPre(nint actor) {
        var pose = Pose(actor, out _);
        if(pose == null) return;
        var model = pose->GetSyncedPoseModelSpace();
        if(model == null) return;
        var pre = new Matrix4x4[model->Length];
        for(var i = 0; i < pre.Length; i++) {
            var t = (*model)[i];
            pre[i] = ToMatrix(ToVector(t.Translation), new Quaternion(t.Rotation.X, t.Rotation.Y, t.Rotation.Z, t.Rotation.W), ToVector(t.Scale));
        }
        var body = BodyFor(actor);
        body.PreSkeleton = (nint)pose->Skeleton;
        body.Pre = pre;
    }

    private const float LocalDeltaEase = 0.25f;   // (each frame's measure of Customize+'s turns: this much of the new one)

    /// <summary>UI thread: each bone's change from how we left it to how it's drawn (Customize+ scaling and the like).</summary>
    private unsafe void UpdateDelta(nint actor) {
        var body = BodyFor(actor);
        var pre = body.Pre;
        var pose = Pose(actor, out _);
        if(pre == null || pose == null || body.PreSkeleton != (nint)pose->Skeleton) { body.Delta = null; return; }
        var model = pose->GetSyncedPoseModelSpace();
        if(model == null || model->Length != pre.Length) { body.Delta = null; return; }
        // (the bones exactly as drawn: next frame, a bone still just so wasn't posed again by the game)
        var drawnRaw = new hkQsTransformf[model->Length];
        for(var i = 0; i < drawnRaw.Length; i++) drawnRaw[i] = (*model)[i];
        body.Drawn = drawnRaw;
        if(handBodies.TryGetValue(actor, out var handBody)) handBody.Drawn = drawnRaw;
        var delta = new Matrix4x4[pre.Length];
        var posts = new Matrix4x4[pre.Length];
        for(var i = 0; i < pre.Length; i++) {
            var t = (*model)[i];
            var post = ToMatrix(ToVector(t.Translation), new Quaternion(t.Rotation.X, t.Rotation.Y, t.Rotation.Z, t.Rotation.W), ToVector(t.Scale));
            posts[i] = post;
            delta[i] = Matrix4x4.Invert(pre[i], out var undo) ? undo * post : Matrix4x4.Identity;
            if(!float.IsFinite(delta[i].M11) || !float.IsFinite(delta[i].M41)) delta[i] = Matrix4x4.Identity;
        }
        // per bone, against its parent: what Customize+ does to the bone itself (a rotation on the upper arm, say) -
        // the same whatever the pose, unlike the change in model space (which carries everything above it)
        var parents = pose->Skeleton->ParentIndices;
        var local = new Matrix4x4[pre.Length];
        for(var i = 0; i < pre.Length; i++) {
            local[i] = Matrix4x4.Identity;
            int parent = i < parents.Length ? parents[i] : -1;
            if(parent < 0 || parent >= pre.Length) continue;
            // (turns and shifts only: Customize+'s sizes don't carry to a bone's children - unless propagated, and then
            // they show up as moved children - so with sizes left in, a child against a stretched parent comes out skewed)
            if(!Matrix4x4.Invert(Rigid(pre[parent]), out var preParentUndo) || !Matrix4x4.Invert(Rigid(posts[parent]), out var postParentUndo)) continue;
            var localPre = Rigid(pre[i]) * preParentUndo;
            var localPost = Rigid(posts[i]) * postParentUndo;
            if(!Matrix4x4.Invert(localPre, out var localPreUndo)) continue;
            var d = localPost * localPreUndo;
            if(float.IsFinite(d.M11) && float.IsFinite(d.M41)) local[i] = d;
        }
        // (eased too: undoing Customize+ by what was measured, and measuring what that gives, went back and forth every
        // frame - each frame's undo set the next frame's measure off the other way. Every posed finger shook a little)
        var oldLocal = body.LocalDelta;
        if(oldLocal != null && oldLocal.Length == local.Length)
            for(var i = 0; i < local.Length; i++) local[i] = Matrix4x4.Lerp(oldLocal[i], local[i], LocalDeltaEase);
        body.LocalDelta = local;
        body.Post = posts;
        // eased a little (it's measured on last frame's pose: no jitter from frame to frame)
        var old = body.Delta;
        if(old != null && old.Length == delta.Length)
            for(var i = 0; i < delta.Length; i++) delta[i] = Matrix4x4.Lerp(old[i], delta[i], 0.5f);
        body.Delta = delta;
    }

    /// <summary>Cancels Customize+'s turns on an arm (each bone's own, carried down the chain) - only its turns: its
    /// sizes and shifts stay (a bigger arm / hand stays bigger, as in your profile). Each bone under
    /// <paramref name="root"/> is set so that, once Customize+ is applied on top, it's drawn turned just as posed.
    /// The hand as wanted (before this) comes back in <paramref name="wantedHand"/>, to measure where it's drawn.
    /// False if Customize+'s changes aren't measured yet.</summary>
    private unsafe bool CancelAfterUs(Body record, Body body, hkaPose* pose, int root, int handRoot, out Matrix4x4 wantedHand, bool fingers = true) {
        wantedHand = Matrix4x4.Identity;
        var local = record.LocalDelta;
        if(local == null || root < 0) return false;
        var parents = pose->Skeleton->ParentIndices;
        var tree = Subtree(body, pose, root);
        var wanted = new Dictionary<int, Matrix4x4>(tree.Length);
        foreach(var index in tree) {
            if(index >= local.Length) return false;
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) return false;
            wanted[index] = ToMatrix(ToVector(bone->Translation), new Quaternion(bone->Rotation.X, bone->Rotation.Y, bone->Rotation.Z, bone->Rotation.W), ToVector(bone->Scale));
        }
        if(handRoot >= 0 && wanted.TryGetValue(handRoot, out var hand)) wantedHand = hand;
        // Customize+ works on the bones as we leave them: its turns (and shifts) on a bone, carried down to its children;
        // its sizes on each bone itself. Measured per bone against its parent (turns and shifts only), it's
        //   drawn (against its parent as drawn) = (its change) x (ours against our parent)
        // and we want each bone drawn turned / placed just as posed against its posed parent - so it's set to
        //   (its change undone) x (as posed) x (posed parent undone) x (parent as we set it)
        // with its size left as posed (Customize+ then puts its own sizes on top: they stay)
        // (fingers: their own turns from Customize+ left be, unless asked - they're carried with the hand either way.
        // Holding a leash / a phone, the hand needs to be where it's posed - the fingers don't, and undoing it there
        // shook them)
        var fingerBones = !fingers && handRoot >= 0 ? new HashSet<int>(Subtree(body, pose, handRoot)) : null;
        fingerBones?.Remove(handRoot);
        var written = new Dictionary<int, Matrix4x4>(tree.Length);
        var sets = new List<(int Index, Vector3 At, Quaternion Turn, Vector3 Scale)>(tree.Length);
        foreach(var index in tree) {
            int parent = parents[index];
            Matrix4x4 parentWanted, parentSet;
            if(wanted.TryGetValue(parent, out var pw)) { parentWanted = Rigid(pw); parentSet = written[parent]; }
            else {
                var p = BoneAt(pose, parent, hkaPose.PropagateOrNot.DontPropagate);
                if(p == null) return false;
                parentSet = parentWanted = ToMatrix(ToVector(p->Translation), Quaternion.Normalize(new Quaternion(p->Rotation.X, p->Rotation.Y, p->Rotation.Z, p->Rotation.W)), Vector3.One);
            }
            var own = fingerBones != null && fingerBones.Contains(index) ? Matrix4x4.Identity : local[index];
            if(!Matrix4x4.Invert(own, out var undo) || !Matrix4x4.Invert(parentWanted, out var parentUndo)) return false;
            var set = undo * Rigid(wanted[index]) * parentUndo * parentSet;
            var turn = RigidTurn(set);
            var at = set.Translation;
            if(!float.IsFinite(at.X) || !float.IsFinite(turn.W)) return false;
            written[index] = ToMatrix(at, turn, Vector3.One);
            var w = wanted[index];
            var size = new Vector3(new Vector3(w.M11, w.M12, w.M13).Length(), new Vector3(w.M21, w.M22, w.M23).Length(), new Vector3(w.M31, w.M32, w.M33).Length());
            sets.Add((index, at, turn, size));
        }
        foreach(var (index, at, turn, scale) in sets) {
            var target = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(target == null) continue;
            target->Translation.X = at.X; target->Translation.Y = at.Y; target->Translation.Z = at.Z;
            target->Rotation.X = turn.X; target->Rotation.Y = turn.Y; target->Rotation.Z = turn.Z; target->Rotation.W = turn.W;
            target->Scale.X = scale.X; target->Scale.Y = scale.Y; target->Scale.Z = scale.Z;
        }
        return true;
    }

    /// <summary>A bone's turn and place only (its size taken out).</summary>
    private static Matrix4x4 Rigid(Matrix4x4 m) => ToMatrix(m.Translation, RigidTurn(m), Vector3.One);

    private static Quaternion RigidTurn(Matrix4x4 m) {
        var x = SafeNormal(new Vector3(m.M11, m.M12, m.M13), Vector3.UnitX);
        var y = SafeNormal(new Vector3(m.M21, m.M22, m.M23), Vector3.UnitY);
        var z = SafeNormal(new Vector3(m.M31, m.M32, m.M33), Vector3.UnitZ);
        var r = new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(r));
    }

    /// <summary>Where a bone was drawn last frame (after Customize+ & co), model space; false if not measured.</summary>
    private static bool DrawnNow(Body record, int index, out Matrix4x4 drawn) {
        drawn = Matrix4x4.Identity;
        var posts = record.Post;
        if(posts == null || index < 0 || index >= posts.Length) return false;
        drawn = posts[index];
        return true;
    }

    private static bool Close(Matrix4x4 a, Matrix4x4 b) {
        const float e = 1e-3f;
        return MathF.Abs(a.M11 - b.M11) < e && MathF.Abs(a.M12 - b.M12) < e && MathF.Abs(a.M13 - b.M13) < e &&
               MathF.Abs(a.M21 - b.M21) < e && MathF.Abs(a.M22 - b.M22) < e && MathF.Abs(a.M23 - b.M23) < e &&
               MathF.Abs(a.M31 - b.M31) < e && MathF.Abs(a.M32 - b.M32) < e && MathF.Abs(a.M33 - b.M33) < e;
    }

    private static Matrix4x4 DeltaOf(Body body, int index) {
        var delta = body.Delta;
        return delta != null && index >= 0 && index < delta.Length ? delta[index] : Matrix4x4.Identity;
    }

    // ---------------------------------------------------------------- skin points right now (bone update)

    /// <summary>A skin bone's rest-to-drawn-now transform (cached per frame).</summary>
    private unsafe bool SkinBoneNow(Body body, hkaPose* pose, SkinCloud cloud, int slot, out Matrix4x4 m) {
        m = Matrix4x4.Identity;
        if(cloud.FrameStamp.Length != cloud.BoneNames.Count) {
            cloud.FrameStamp = new int[cloud.BoneNames.Count];
            cloud.FrameMats = new Matrix4x4[cloud.BoneNames.Count];
            cloud.FrameOk = new bool[cloud.BoneNames.Count];
            cloud.RestUndo = new Matrix4x4[cloud.BoneNames.Count];
            for(var b = 0; b < cloud.BoneNames.Count; b++) {
                cloud.FrameStamp[b] = -1;
                cloud.RestUndo[b] = cloud.Rest.TryGetValue(cloud.BoneNames[b], out var rest) &&
                    Matrix4x4.Invert(ToMatrix(rest.At, rest.Turn, rest.Scale), out var undo) ? undo : Matrix4x4.Identity;
            }
        }
        if(cloud.FrameStamp[slot] == renderFrame) { m = cloud.FrameMats[slot]; return cloud.FrameOk[slot]; }
        cloud.FrameStamp[slot] = renderFrame;
        cloud.FrameOk[slot] = false;
        var index = BoneIndex(body, pose, cloud.BoneNames[slot]);
        var inBody = index >= 0;
        var bonePose = pose;
        // (not in the body's skeleton: the ears' / tail's, in the others)
        if(!inBody && (!CachedAnyBone(body.Actor, cloud.BoneNames[slot], out bonePose, out index) || bonePose == null)) return false;
        // (only read when in sync - this is asked from the UI too, see Read)
        hkQsTransformf boneNow;
        if(bonePose->ModelInSync == 0 || !PeekModel(bonePose, index, out boneNow)) {
            var bone = BoneAt(bonePose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) return false;
            boneNow = *bone;
        }
        var now = ToMatrix(ToVector(boneNow.Translation), new Quaternion(boneNow.Rotation.X, boneNow.Rotation.Y, boneNow.Rotation.Z, boneNow.Rotation.W), ToVector(boneNow.Scale));
        m = cloud.RestUndo[slot] * now * (inBody ? DeltaOf(body, index) : Matrix4x4.Identity);
        cloud.FrameMats[slot] = m;
        cloud.FrameOk[slot] = true;
        return true;
    }

    /// <summary>Where a skin point is drawn right now, and its facing (its character's model space).</summary>
    private unsafe bool SkinPointNow(Body body, hkaPose* pose, SkinCloud cloud, SkinVertex v, out Vector3 at, out Vector3 normal) {
        at = default; normal = default;
        var sum = Vector3.Zero;
        var facing = Vector3.Zero;
        var total = 0f;
        for(var k = 0; k < v.Bones.Length; k++) {
            if(!SkinBoneNow(body, pose, cloud, v.Bones[k], out var m)) continue;
            sum += Vector3.Transform(v.Rest, m) * v.Weights[k];
            facing += Vector3.TransformNormal(v.RestNormal, m) * v.Weights[k];
            total += v.Weights[k];
        }
        if(total < 0.01f) return false;
        at = sum / total;
        normal = facing.LengthSquared() > 1e-10f ? Vector3.Normalize(facing) : Vector3.Zero;
        return true;
    }

    // ---------------------------------------------------------------- the penis's cross-section at the hand

    /// <summary>The shaft where the hand is, from the skin points that far along it (as drawn now, its character's
    /// model space): the middle, which way it runs, and how thick it is there.</summary>
    private unsafe bool PenisRing(HandHold hold, SkinCloud cloud, out Vector3 centre, out Vector3 axis, out float radius) {
        centre = axis = default; radius = 0;
        var chain = hold.ChainIndex;
        if(chain < 0 || chain >= cloud.ChainLength.Length || cloud.ChainLength[chain] <= 0) return false;
        var pose = Pose(hold.Actor, out _);
        if(pose == null) return false;
        var body = BodyFor(hold.Actor);
        // each point counts by how near it is to that spot along the shaft (fading out over the band) - so sliding along
        // it, points fade in and out instead of popping: no jumps
        var band = 0.02f / cloud.ChainLength[chain];
        bool Ring(float t, out Vector3 middle, List<(Vector3 At, float Weight)>? keep) {
            middle = Vector3.Zero;
            var total = 0f;
            var n = 0;
            foreach(var v in cloud.Vertices) {
                if(v.Chain != chain) continue;
                var near = 1 - MathF.Abs(v.T - t) / band;
                if(near <= 0) continue;
                if(!SkinPointNow(body, pose, cloud, v, out var at, out _)) continue;
                var w = near * near;
                middle += at * w;
                total += w;
                keep?.Add((at, w));
                n++;
            }
            if(n < 6 || total <= 0) return false;
            middle /= total;
            return true;
        }
        ringScratch.Clear();
        var t0 = hold.GripT;
        if(!Ring(t0, out centre, ringScratch)) return false;
        // its direction: from a bit before to a bit after (the shaft can be bent)
        var (back, ahead) = (Math.Max(t0 - 0.08f, 0.02f), t0 + 0.08f);
        if(Ring(back, out var behind, null) && Ring(ahead, out var before, null) && Vector3.DistanceSquared(behind, before) > 1e-8f)
            axis = Vector3.Normalize(before - behind);
        else if(Ring(back, out behind, null) && Vector3.DistanceSquared(behind, centre) > 1e-8f) axis = Vector3.Normalize(centre - behind);
        else return false;
        float sum = 0, weights = 0;
        foreach(var (p, w) in ringScratch) {
            var off = p - centre;
            sum += (off - axis * Vector3.Dot(off, axis)).Length() * w;
            weights += w;
        }
        radius = sum / weights;
        return radius > 0.002f;
    }

    private readonly List<(Vector3 At, float Weight)> ringScratch = new();
    private const float LocalReach = 0.06f;   // the skin round a point that tells its outside

    // ---------------------------------------------------------------- breasts / butt: stuck to the skin it landed on

    /// <summary>Picks the skin points the hand lands on (the dozen nearest the grip's spot) and the skin around them
    /// (for the fingers). Spots in the target's model space.</summary>
    private unsafe bool AnchorHand(HandHold hold, SkinCloud cloud, ZoneKind kind, Vector3 spot) {
        if(handsCheapNow) return false;   // (a pair's hand some way off: on its spot, not stuck to the skin's own points)
        using var timing = Time("hands: landing on skin");
        var pose = Pose(hold.Actor, out _);
        if(pose == null) return false;
        var body = BodyFor(hold.Actor);
        var also = kind == ZoneKind.Butt ? ZoneKind.Thighs : kind;
        var touch = kind == ZoneKind.Skin;   // resting anywhere: any touchable skin, near the spot
        var points = new List<(int Index, Vector3 At, Vector3 Normal)>();
        var middle = Vector3.Zero;
        for(var i = 0; i < cloud.Vertices.Count; i++) {
            var v = cloud.Vertices[i];
            if(touch ? !ZoneDef.Touchable(v.Kind) : v.Kind != kind && v.Kind != also) continue;
            // (on your own body: not the touching arm's own skin - it's right by the hand, but not what it rests on)
            if(touch && hold.OwnBody && ArmSide(v.PartBone) == hold.Side) continue;
            if(!SkinPointNow(body, pose, cloud, v, out var at, out var normal) || normal == Vector3.Zero) continue;
            if(touch && Vector3.DistanceSquared(at, spot) > 0.35f * 0.35f) continue;
            points.Add((i, at, normal));
            middle += at;
        }
        if(points.Count < 12) return false;
        middle /= points.Count;
        points.Sort((a, b) => Vector3.DistanceSquared(a.At, spot).CompareTo(Vector3.DistanceSquared(b.At, spot)));
        // the deadzone: not on the part's very edge (the skin round a point there is all to one side - which way is
        // out can't be told, the palm would flip) - the hand lands on the nearest skin a little way in from it
        bool Edge(Vector3 at, Vector3 normal) {
            var around = Vector3.Zero;
            var count = 0;
            foreach(var q in points) {
                if(Vector3.DistanceSquared(q.At, at) > LocalReach * LocalReach) continue;
                around += q.At;
                count++;
            }
            if(count < 6) return true;
            var off = around / count - at;
            var n = SafeNormal(normal, Vector3.UnitZ);
            off -= n * Vector3.Dot(off, n);   // (along the skin only - a bulge's own curve doesn't count)
            return off.Length() > LocalReach * 0.3f;
        }
        // (nearest first: the first 12 off the edge are all that's used - checked in order, stopping there, not every
        // point against every other: that was millions of checks each time a hand landed - every frame, dragging one)
        var inner = points;
        if(!touch) {
            var found = new List<(int Index, Vector3 At, Vector3 Normal)>(12);
            foreach(var p in points) {
                if(Edge(p.At, p.Normal)) continue;
                found.Add(p);
                if(found.Count >= 12) break;
            }
            if(found.Count >= 12) inner = found;
        }
        var anchor = new int[12];
        var anchorAt = Vector3.Zero;
        var anchorFacing = Vector3.Zero;
        for(var k = 0; k < anchor.Length; k++) { anchor[k] = inner[k].Index; anchorAt += inner[k].At; anchorFacing += inner[k].Normal; }
        anchorAt /= anchor.Length;
        // the skin round it, for the fingers to touch
        var near = new List<int>();
        var reach = 0.16f * 0.16f;
        foreach(var p in points) if(Vector3.DistanceSquared(p.At, anchorAt) < reach) near.Add(p.Index);
        if(near.Count > 450) {
            var step = near.Count / 450f;
            var thin = new List<int>();
            for(var f = 0f; f < near.Count; f += step) thin.Add(near[(int)f]);
            near = thin;
        }
        // each point's outside, from its own neighbourhood: a breast / cheek / shaft bulges, so the outside is away from
        // the middle of the skin round it (one guess for the whole part goes wrong on its far sides)
        var byIndex = new Dictionary<int, (Vector3 At, Vector3 Normal)>();
        foreach(var p in points) byIndex[p.Index] = (p.At, p.Normal);
        // (a breast / cheek: away from its own bone inside it, where that's clear - right to its edges)
        var boneAt = new Dictionary<string, Vector3?>();
        Vector3? BoneOf(int index) {
            var name = cloud.Vertices[index].PartBone;
            if(touch || string.IsNullOrEmpty(name)) return null;
            if(boneAt.TryGetValue(name, out var known)) return known;
            Vector3? found = Read(pose, BoneIndex(body, pose, name), out var b, out _) ? b : null;
            boneAt[name] = found;
            return found;
        }
        float SignOf(int index) {
            var (at, normal) = byIndex[index];
            if(BoneOf(index) is { } inside) {
                var away = at - inside;
                if(away.LengthSquared() > 1e-8f && normal.LengthSquared() > 1e-8f) {
                    var lean = Vector3.Dot(Vector3.Normalize(normal), Vector3.Normalize(away));
                    if(MathF.Abs(lean) > 0.25f) return lean < 0 ? -1 : 1;
                }
            }
            var around = Vector3.Zero;
            var count = 0;
            foreach(var q in points) {
                if(Vector3.DistanceSquared(q.At, at) > LocalReach * LocalReach) continue;
                around += q.At;
                count++;
            }
            if(count < 4) return Vector3.Dot(normal, at - middle) < 0 ? -1 : 1;
            return Vector3.Dot(normal, at - around / count) < 0 ? -1 : 1;
        }
        hold.Anchor = anchor;
        hold.AnchorSign = Array.ConvertAll(anchor, SignOf);
        hold.Near = near.ToArray();
        hold.NearSign = Array.ConvertAll(hold.Near, SignOf);
        hold.AnchorCloud = cloud;
        return true;
    }

    /// <summary>The anchored skin as drawn now (target's model space): its spot and facing; and the skin round it
    /// into contactAt / contactNormal (the hand's model space, through <paramref name="toMine"/>).</summary>
    private unsafe bool AnchorNow(HandHold hold, Func<Vector3, Vector3> toMine, Func<Vector3, Vector3> turnToMine,
        out Vector3 spot, out Vector3 facing) {
        using var timing = Time("hands: skin under hand");
        spot = facing = default;
        var cloud = hold.AnchorCloud;
        if(cloud == null || hold.Anchor == null || hold.Near == null) return false;
        var pose = Pose(hold.Actor, out _);
        if(pose == null) return false;
        var body = BodyFor(hold.Actor);
        var n = 0;
        for(var k = 0; k < hold.Anchor.Length; k++) {
            if(!SkinPointNow(body, pose, cloud, cloud.Vertices[hold.Anchor[k]], out var at, out var normal)) continue;
            spot += at; facing += normal * (hold.AnchorSign?[k] ?? 1); n++;
        }
        if(n == 0) return false;
        spot /= n;
        facing = facing.LengthSquared() > 1e-10f ? Vector3.Normalize(facing) : Vector3.UnitZ;
        contactAt.Clear();
        contactNormal.Clear();
        for(var k = 0; k < hold.Near.Length; k++) {
            if(!SkinPointNow(body, pose, cloud, cloud.Vertices[hold.Near[k]], out var at, out var normal) || normal == Vector3.Zero) continue;
            contactAt.Add(toMine(at));
            contactNormal.Add(SafeNormal(turnToMine(normal * (hold.NearSign?[k] ?? 1)), Vector3.UnitZ));
        }
        contactVersion++;   // (the grid for finding the nearest of them is made again when next asked)
        return contactAt.Count >= 8;
    }

    // ---------------------------------------------------------------- your palm's skin

    /// <summary>How far your palm's skin sits out from the palm's middle (between the wrist and the middle knuckle),
    /// along the palm's facing - from your hand's mesh (rest pose). 0 if unknown.</summary>
    private float PalmDepth(nint self, int side) {
        if(!skins.TryGetValue(self, out var cloud) || !cloud.Done) return 0;
        if(cloud.PalmDepth[side] >= 0) return cloud.PalmDepth[side];
        var s = SideName[side];
        if(!cloud.Rest.TryGetValue($"j_te_{s}", out var wrist) || !cloud.Rest.TryGetValue($"j_naka_a_{s}", out var middle) ||
            !cloud.Rest.TryGetValue($"j_hito_a_{s}", out var index) || !cloud.Rest.TryGetValue($"j_ko_a_{s}", out var little)) {
            cloud.PalmDepth[side] = 0;
            return 0;
        }
        var centre = Vector3.Lerp(wrist.At, middle.At, 0.6f);
        var normal = SafeNormal(Vector3.Cross(middle.At - wrist.At, index.At - little.At) * (side == 0 ? 1 : -1), Vector3.UnitZ);
        if(config.FlipPalm) normal = -normal;
        var depths = new List<float>();
        foreach(var hp in cloud.Hand[side]) {
            if(hp.Top != $"j_te_{s}") continue;
            var at = hp.Rest;
            var off = at - centre;
            // the palm's own skin: on its side, close to the middle (not the thumb's ball or the wrist)
            if(Vector3.Dot(off, normal) <= 0 || (off - normal * Vector3.Dot(off, normal)).Length() > 0.035f) continue;
            depths.Add(Vector3.Dot(off, normal));
        }
        if(depths.Count < 5) { cloud.PalmDepth[side] = 0; return 0; }
        depths.Sort();
        cloud.PalmDepth[side] = depths[(int)(depths.Count * 0.8f)];
        return cloud.PalmDepth[side];
    }

    // ---------------------------------------------------------------- your torso, for your arm to stay out of

    private readonly List<Vector3> torsoAt = new(), torsoNormal = new();

    /// <summary>Your torso's skin as drawn now (model space; facings out of the body). False if not known.</summary>
    private unsafe bool BuildTorso(nint self) {
        torsoAt.Clear();
        torsoNormal.Clear();
        if(!skins.TryGetValue(self, out var cloud) || !cloud.Done) return false;
        var pose = Pose(self, out _);
        if(pose == null) return false;
        var body = BodyFor(self);
        var middle = Vector3.Zero;
        foreach(var v in cloud.Vertices) {
            if(v.Kind is not (ZoneKind.Body or ZoneKind.Breasts)) continue;   // (the breasts too: an arm across the chest goes over them)
            if(!SkinPointNow(body, pose, cloud, v, out var at, out var normal) || normal == Vector3.Zero) continue;
            torsoAt.Add(at);
            torsoNormal.Add(normal);
            middle += at;
        }
        if(torsoAt.Count < 30) return false;
        middle /= torsoAt.Count;
        var outward = 0;
        for(var i = 0; i < torsoAt.Count; i++) outward += Vector3.Dot(torsoNormal[i], torsoAt[i] - middle) >= 0 ? 1 : -1;
        if(outward < 0) for(var i = 0; i < torsoNormal.Count; i++) torsoNormal[i] = -torsoNormal[i];
        return true;
    }

    /// <summary>Someone else's torso (and breasts) added - in your model space - for your arm to go round, not
    /// through (a hug, a hand on their back or their breasts from behind). Every other point: enough to tell skin from
    /// inside, at half the cost.</summary>
    private unsafe void AddTorsoOf(nint other, Vector3 myAt, Quaternion myTurn, Vector3 myScale) {
        if(!skins.TryGetValue(other, out var cloud) || !cloud.Done || !Root(other, out var theirAt, out var theirTurn, out var theirScale)) return;
        var pose = Pose(other, out _);
        if(pose == null) return;
        var body = BodyFor(other);
        var toMine = Quaternion.Inverse(myTurn);
        var turn = Quaternion.Normalize(toMine * theirTurn);
        var from = torsoAt.Count;
        var middle = Vector3.Zero;
        var n = 0;
        foreach(var v in cloud.Vertices) {
            if(v.Kind is not (ZoneKind.Body or ZoneKind.Breasts) || (n++ & 1) == 1) continue;
            if(!SkinPointNow(body, pose, cloud, v, out var at, out var normal) || normal == Vector3.Zero) continue;
            var world = theirAt + Vector3.Transform(at * theirScale, theirTurn);
            var mine = Vector3.Transform(world - myAt, toMine) / myScale;
            torsoAt.Add(mine);
            torsoNormal.Add(SafeNormal(Vector3.Transform(normal, turn), Vector3.UnitZ));
            middle += mine;
        }
        var added = torsoAt.Count - from;
        if(added < 30) { torsoAt.RemoveRange(from, added); torsoNormal.RemoveRange(from, added); return; }
        middle /= added;
        var outward = 0;
        for(var i = from; i < torsoAt.Count; i++) outward += Vector3.Dot(torsoNormal[i], torsoAt[i] - middle) >= 0 ? 1 : -1;
        if(outward < 0) for(var i = from; i < torsoNormal.Count; i++) torsoNormal[i] = -torsoNormal[i];
    }

    /// <summary>How far a point is outside your torso's skin (negative: inside).</summary>
    private float TorsoGap(Vector3 p) {
        var best = -1;
        var bestD = float.MaxValue;
        for(var i = 0; i < torsoAt.Count; i++) {
            var d = Vector3.DistanceSquared(p, torsoAt[i]);
            if(d < bestD) { bestD = d; best = i; }
        }
        return best < 0 ? float.MaxValue : Vector3.Dot(p - torsoAt[best], torsoNormal[best]);
    }

    /// <summary>The elbow direction (round the shoulder-to-wrist line) nearest the wanted one whose upper arm and
    /// forearm stay out of your torso.</summary>
    /// <summary><paramref name="wide"/>: any hold but the penis grip - turned up to 90 degrees from the wanted elbow
    /// (round someone you hug), a firmer price on turning, and the forearm's last bit at the wrist not counted (it lies on
    /// what the hand holds).</summary>
    private Vector3 ClearPole(Vector3 shoulder, Vector3 reached, float upperLength, float foreLength, Vector3 dir, float d, Vector3 wanted, Vector3 last, bool wide = false) {
        if(torsoAt.Count == 0) return wanted;
        var cos = Math.Clamp((upperLength * upperLength + d * d - foreLength * foreLength) / (2 * upperLength * d), -1, 1);
        var sin = MathF.Sqrt(1 - cos * cos);
        float Sunk(Vector3 pole) {
            var elbow = shoulder + dir * upperLength * cos + pole * upperLength * sin;
            var sunk = 0f;
            // (the upper arm's first third is always at the shoulder: not counted)
            float upperR = ArmRadius * config.ArmClearance, foreR = ForearmRadius * config.ArmClearance;
            float Into(Vector3 p, float radius) {
                // the shoulder / armpit: the arm always touches the body there - not counted
                if(Vector3.DistanceSquared(p, shoulder) < ShoulderZone * ShoulderZone) return 0;
                // a light touch is fine; only really sinking in counts
                return MathF.Max(0, radius - TorsoGap(p) - TouchAllowed);
            }
            for(var k = 1; k <= 4; k++) sunk += Into(Vector3.Lerp(shoulder, elbow, 0.25f + k * 0.1875f), upperR);
            for(var k = 0; k <= (wide ? 4 : 5); k++) sunk += Into(Vector3.Lerp(elbow, reached, k / 6f), foreR);
            return sunk;
        }
        var best = wanted;
        var bestCost = float.MaxValue;
        foreach(var degrees in wide ? WidePoleTries : PoleTries) {
            var pole = Vector3.Transform(wanted, Quaternion.CreateFromAxisAngle(dir, degrees * MathF.PI / 180));
            // clear first; then the nearest to the wanted
            // (and sticking with last frame's choice when two are about as good - no hopping between them)
            var stay = last == Vector3.Zero ? 0 : (1 - Vector3.Dot(SafeNormal(last - dir * Vector3.Dot(last, dir), pole), pole)) * 0.02f;
            var cost = Sunk(pole) * 100 + MathF.Abs(degrees) * (wide ? 0.004f : 0.0005f) + stay;
            if(cost < bestCost) { bestCost = cost; best = pole; }
        }
        return best;
    }

    private static readonly float[] PoleTries = { 0, 10, -10, 20, -20, 30, -30, 45, -45, 60, -60, 75, -75 };   // never far from the elbow you set
    private static readonly float[] WidePoleTries = { 0, 15, -15, 30, -30, 45, -45, 60, -60, 75, -75, 90, -90 };
    private const float ShoulderZone = 0.12f, TouchAllowed = 0.01f;
    private const float ArmRadius = 0.04f, ForearmRadius = 0.032f;   // model units
}
