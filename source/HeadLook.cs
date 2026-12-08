using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;

namespace GrabbySlappy;

// Holding hands: an NPC whose hand you hold looks at you (a player doesn't - they turn their own head) - the neck takes a little of the turn, the head the rest (as far
// as a head turns: about 70 degrees to the side, 30 up or down), eased in when you take their hand and out when you let go.
public sealed partial class Plugin {
    private sealed class Looker {
        public readonly Body Body;
        public float Weight;
        public Vector2 Angles;          // the turn now (yaw, pitch - radians), eased toward where you are
        public Looker(nint actor) { Body = new Body { Actor = actor }; }
    }
    private readonly Dictionary<nint, Looker> lookers = new();
    private const bool HeadLookOn = false;   // (off for now: the game's own head-turning toward you got in the way - see LookAt)
    private const float LookYaw = 55 * MathF.PI / 180, LookPitch = 20 * MathF.PI / 180, NeckShare = 0.4f;

    /// <summary>Every bone update: whoever your hand holds by the hand looks at you.</summary>
    private unsafe void UpdateHeadLooks() {
        var self = SelfActor();
        var wanted = new HashSet<nint>();
        if(self != null)
            foreach(var h in hands)
                if(h is { Releasing: false, Away: false } && h.Actor != self.Address && ZoneDef.All[h.Zone].Kind == ZoneKind.Hand &&
                   ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)h.Actor)->ObjectKind != FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Pc)
                    wanted.Add(h.Actor);   // (NPCs only: a player turns their own head)
        foreach(var who in wanted) if(!lookers.ContainsKey(who)) lookers[who] = new Looker(who);
        if(lookers.Count == 0) return;
        var dt = Math.Clamp(lastDt, 0, 0.1f);
        List<nint>? done = null;
        foreach(var (who, look) in lookers) {
            var on = wanted.Contains(who);
            look.Weight = Math.Clamp(look.Weight + (on ? dt * 3 : -dt * 2), 0, 1);
            if(!Alive(who)) { (done ??= new()).Add(who); continue; }
            Vector3? myHead = null;
            if(self != null && Pose(self.Address, out _) is var myPose && myPose != null && Root(self.Address, out var mAt, out var mTurn, out var mScale) &&
               Read(myPose, BoneIndex(HandBody(self.Address), myPose, "j_kao"), out var head, out _))
                myHead = mAt + Vector3.Transform(head * mScale, mTurn);
            if(!LookAt(who, look, myHead, dt) || (look.Weight <= 0 && !on)) (done ??= new()).Add(who);
        }
        if(done != null) foreach(var who in done) lookers.Remove(who);
    }

    private bool Alive(nint actor) {
        foreach(var obj in Objects) if(obj.Address == actor) return true;
        foreach(var c in npcClones) if(c.Clone == actor && CloneAlive(c)) return true;
        return false;
    }

    /// <summary>Turns their neck and head toward <paramref name="target"/> (world) by the looker's weight. False: not
    /// posable.</summary>
    private unsafe bool LookAt(nint actor, Looker look, Vector3? target, float dt) {
        var pose = Pose(actor, out _);
        if(pose == null || pose->ModelInSync == 0 || !Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return false;
        var body = look.Body;
        var neck = BoneIndex(body, pose, "j_kubi");
        var head = BoneIndex(body, pose, "j_kao");
        if(neck < 0 || head < 0) return false;
        // as the game posed it (or put back, if it didn't pose it again since our change)
        var tree = Subtree(body, pose, neck);
        var starts = new Dictionary<int, hkQsTransformf>(tree.Length);
        foreach(var index in tree) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) return false;
            starts[index] = StartOf(body, index, *bone);
        }
        // where you are from their head, in their model space: which way the face should point (as yaw round up and
        // pitch - from the body's forward, within what a head does)
        var wantAngles = Vector2.Zero;
        if(target is { } world) {
            var here = Vector3.Transform(world - rootAt, Quaternion.Inverse(rootTurn)) / rootScale;
            var dir = here - ToVector(starts[head].Translation);
            var flat = MathF.Sqrt(dir.X * dir.X + dir.Z * dir.Z);
            if(flat > 0.05f)
                wantAngles = new Vector2(Math.Clamp(MathF.Atan2(dir.X, dir.Z), -LookYaw, LookYaw), Math.Clamp(MathF.Atan2(dir.Y, flat), -LookPitch, LookPitch));
        }
        look.Angles += (wantAngles - look.Angles) * (1 - MathF.Exp(-dt * 6));
        // which way the face points now (the head bone's own X axis is where the face looks) - as the animation (or the
        // game's own head-turning toward you: NPCs do that by themselves) left it: only what's still missing is added
        var headTurn = new Quaternion(starts[head].Rotation.X, starts[head].Rotation.Y, starts[head].Rotation.Z, starts[head].Rotation.W);
        var faceNow = Vector3.Transform(Vector3.UnitX, headTurn);
        var faceFlat = MathF.Sqrt(faceNow.X * faceNow.X + faceNow.Z * faceNow.Z);
        var nowAngles = faceFlat > 0.1f ? new Vector2(MathF.Atan2(faceNow.X, faceNow.Z), MathF.Atan2(faceNow.Y, faceFlat)) : Vector2.Zero;
        var w = look.Weight * look.Weight * (3 - 2 * look.Weight);
        var yaw = WrapPi(look.Angles.X - nowAngles.X) * w;
        var pitch = (look.Angles.Y - nowAngles.Y) * w;
        var qYaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        // (pitch: round the side axis of where the face will point)
        var forward = Vector3.Transform(new Vector3(MathF.Sin(nowAngles.X), 0, MathF.Cos(nowAngles.X)), qYaw);
        var side = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
        var full = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(side, pitch) * qYaw);
        var qNeck = Quaternion.Slerp(Quaternion.Identity, full, NeckShare);
        var qRest = Quaternion.Normalize(full * Quaternion.Inverse(qNeck));
        var result = new Dictionary<int, hkQsTransformf>(starts);
        var neckPivot = ToVector(starts[neck].Translation);
        foreach(var index in tree) result[index] = Moved(result[index], neckPivot, neckPivot, qNeck, 1);
        // (the head turns round where it is once the neck's turned it)
        var headPivot = ToVector(result[head].Translation);
        foreach(var index in Subtree(body, pose, head)) result[index] = Moved(result[index], headPivot, headPivot, qRest, 1);
        foreach(var index in tree) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            *bone = result[index];
            body.Last[index] = new Written { Valid = true, Base = starts[index], Result = result[index] };
        }
        // the face's own skeleton (and any other with a head in it) turned the same: the face is drawn from it, and it
        // doesn't follow the body's head on its own (the hair's does - turning it again changes nothing)
        TurnOtherHeads(actor, neckPivot, qNeck, headPivot, qRest);
        return true;
    }

    /// <summary>In each of the character's other skeletons that has the head bone: it and everything under it turned
    /// as the body's neck and head were.</summary>
    private unsafe void TurnOtherHeads(nint actor, Vector3 neckPivot, Quaternion qNeck, Vector3 headPivot, Quaternion qRest) {
        var draw = ((FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)actor)->GameObject.DrawObject;
        if(draw == null || draw->Object.GetObjectType() != FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase) return;
        var skeleton = ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)draw)->Skeleton;
        if(skeleton == null || skeleton->PartialSkeletons == null) return;
        for(var p = 1; p < skeleton->PartialSkeletonCount; p++) {
            var partial = skeleton->PartialSkeletons[p].GetHavokPose(0);
            if(partial == null || partial->Skeleton == null || partial->ModelInSync == 0) continue;
            var key = (nint)partial;
            if(!headTrees.TryGetValue(key, out var tree)) {
                tree = Array.Empty<int>();
                var bones = partial->Skeleton->Bones;
                var parents = partial->Skeleton->ParentIndices;
                var head = -1;
                var face = false;   // (only the face's skeleton: the hair's follows the head by itself)
                for(var i = 0; i < bones.Length; i++) {
                    var name = bones[i].Name.String ?? string.Empty;
                    if(name == "j_kao") head = i;
                    else if(name.StartsWith("j_f_", StringComparison.Ordinal)) face = true;
                }
                if(head >= 0 && face) {
                    var inside = new bool[bones.Length];
                    var list = new List<int> { head };
                    inside[head] = true;
                    for(var i = head + 1; i < bones.Length; i++) { int parent = parents[i]; if(parent >= 0 && inside[parent]) { inside[i] = true; list.Add(i); } }
                    tree = list.ToArray();
                }
                if(headTrees.Count > 64) headTrees.Clear();
                headTrees[key] = tree;
            }
            foreach(var index in tree) {
                var bone = BoneAt(partial, index, hkaPose.PropagateOrNot.DontPropagate);
                if(bone == null) continue;
                var current = *bone;
                var start = looseWritten.TryGetValue((key, index), out var last) && last.Valid && Same(current, last.Result) ? last.Base : current;
                var turned = Moved(Moved(start, neckPivot, neckPivot, qNeck, 1), headPivot, headPivot, qRest, 1);
                *bone = turned;
                looseWritten[(key, index)] = new Written { Valid = true, Base = start, Result = turned };
            }
        }
    }

    private readonly Dictionary<nint, int[]> headTrees = new();

    private static float WrapPi(float a) {
        // (no loops: a huge number (a pair's bad data) can't be brought in by subtracting turns - it would never end)
        if(!float.IsFinite(a)) return 0;
        return MathF.IEEERemainder(a, 2 * MathF.PI);
    }
}
