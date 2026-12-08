using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using GameCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace GrabbySlappy;

// Ears and tails: their bones aren't in the body's own skeleton but in the extra ones the game attaches (the face's
// skeleton holds the ears, the tail its own) - so they're looked up in all of them. Pulled, the chain bends toward the
// pull, shared along its links (the tip turns the most), and everything hanging off it goes along.
public sealed partial class Plugin {
    private readonly Dictionary<(nint Pose, int Index), Written> looseWritten = new();
    private readonly HashSet<string> looseSaid = new();
    private readonly List<Vector3> looseLine = new();   // (scratch: an ear / tail as a line)

    /// <summary>A bone by name in any of the character's skeletons (the body's, the face's, the hair's, the tail's...).</summary>
    private static unsafe bool FindAnyBone(nint actor, string name, out hkaPose* pose, out int index) {
        pose = null; index = -1;
        var draw = ((GameCharacter*)actor)->GameObject.DrawObject;
        if(draw == null || draw->Object.GetObjectType() != ObjectType.CharacterBase) return false;
        var characterBase = (CharacterBase*)draw;
        if(characterBase->GetModelType() != CharacterBase.ModelType.Human) return false;
        var skeleton = characterBase->Skeleton;
        if(skeleton == null || skeleton->PartialSkeletons == null) return false;
        for(var p = 0; p < skeleton->PartialSkeletonCount; p++) {
            var partial = skeleton->PartialSkeletons[p].GetHavokPose(0);
            if(partial == null || partial->Skeleton == null || partial->Skeleton->Bones.Length > 4096) continue;
            var bones = partial->Skeleton->Bones;
            for(var i = 0; i < bones.Length; i++)
                if(string.Equals(bones[i].Name.String, name, StringComparison.Ordinal)) { pose = partial; index = i; return true; }
        }
        return false;
    }

    // a bone of the other skeletons, found by name once (looked for again only if its skeleton's gone - a redraw)
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(nint Actor, string Name), (nint Pose, int Index)> anyBoneCache = new();   // (asked from the bone update too)
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(nint Actor, string Name), long> anyBoneMissing = new();

    /// <summary>Like <see cref="FindAnyBone"/>, remembered (it's asked every frame by the skin points).</summary>
    private unsafe bool CachedAnyBone(nint actor, string name, out hkaPose* pose, out int index) {
        pose = null; index = -1;
        if(anyBoneCache.TryGetValue((actor, name), out var known) && known.Pose != 0 && StillPartial(actor, known.Pose)) {
            pose = (hkaPose*)known.Pose;
            index = known.Index;
            return index >= 0;
        }
        // (not found: not looked for again for a couple of seconds)
        if(anyBoneMissing.TryGetValue((actor, name), out var missedAt) && Environment.TickCount64 - missedAt < 2000) return false;
        var found = FindAnyBone(actor, name, out pose, out index);
        if(found) { anyBoneCache[(actor, name)] = ((nint)pose, index); anyBoneMissing.TryRemove((actor, name), out _); }
        else { anyBoneCache.TryRemove((actor, name), out _); anyBoneMissing[(actor, name)] = Environment.TickCount64; }
        return found;
    }

    /// <summary>Whether that's still one of the character's skeletons' poses.</summary>
    private static unsafe bool StillPartial(nint actor, nint pose) {
        var draw = ((GameCharacter*)actor)->GameObject.DrawObject;
        if(draw == null || draw->Object.GetObjectType() != ObjectType.CharacterBase) return false;
        var skeleton = ((CharacterBase*)draw)->Skeleton;
        if(skeleton == null || skeleton->PartialSkeletons == null) return false;
        for(var p = 0; p < skeleton->PartialSkeletonCount; p++)
            if((nint)skeleton->PartialSkeletons[p].GetHavokPose(0) == pose) return true;
        return false;
    }

    /// <summary>The bones of the character's other skeletons (face, hair, tail...) that the body's doesn't have, with
    /// their rest transforms (model space): each from the nearest bone above it the body's skeleton does have.</summary>
    private static unsafe void AddOtherSkeletons(nint actor, Dictionary<string, (Vector3 At, Quaternion Turn, Vector3 Scale)> rest, Dictionary<string, string> parentsOut) {
        var draw = ((GameCharacter*)actor)->GameObject.DrawObject;
        if(draw == null || draw->Object.GetObjectType() != ObjectType.CharacterBase) return;
        var characterBase = (CharacterBase*)draw;
        if(characterBase->GetModelType() != CharacterBase.ModelType.Human) return;
        var skeleton = characterBase->Skeleton;
        if(skeleton == null || skeleton->PartialSkeletons == null) return;
        var known = new Dictionary<string, (Vector3 At, Quaternion Turn, Vector3 Scale)>(rest);   // (the body's)
        for(var p = 1; p < skeleton->PartialSkeletonCount; p++) {
            var partial = skeleton->PartialSkeletons[p].GetHavokPose(0);
            if(partial == null || partial->Skeleton == null) continue;
            var bones = partial->Skeleton->Bones;
            var parents = partial->Skeleton->ParentIndices;
            var reference = partial->Skeleton->ReferencePose;
            if(bones.Length > 4096) continue;
            var names = new string[bones.Length];
            for(var i = 0; i < bones.Length; i++) names[i] = bones[i].Name.String ?? string.Empty;
            for(var i = 0; i < bones.Length; i++) {
                var name = names[i];
                if(string.IsNullOrEmpty(name) || rest.ContainsKey(name)) continue;
                if(parents[i] >= 0 && parents[i] < bones.Length) parentsOut[name] = names[parents[i]];
                // up to a bone the body has (or this skeleton's root), then down again by the rest pose
                var chain = new List<int>();
                (Vector3 At, Quaternion Turn, Vector3 Scale) from = (Vector3.Zero, Quaternion.Identity, Vector3.One);
                for(var b = i; b >= 0 && b < bones.Length; b = parents[b]) {
                    if(b != i && known.TryGetValue(names[b], out var anchor)) { from = anchor; break; }
                    chain.Add(b);
                }
                var (at, turn, scale) = from;
                for(var k = chain.Count - 1; k >= 0; k--) {
                    var local = reference[chain[k]];
                    at += Vector3.Transform(ToVector(local.Translation) * scale, turn);
                    turn = Quaternion.Normalize(turn * new Quaternion(local.Rotation.X, local.Rotation.Y, local.Rotation.Z, local.Rotation.W));
                    scale *= ToVector(local.Scale);
                }
                rest[name] = (at, turn, scale);
            }
        }
    }

    /// <summary>Where a bone of any of the character's skeletons is (model space).</summary>
    private static unsafe bool AnyModelPoint(nint actor, string name, out Vector3 at) {
        at = default;
        if(!FindAnyBone(actor, name, out var pose, out var index) || !PeekModel(pose, index, out var bone)) return false;
        at = new Vector3(bone.Translation.X, bone.Translation.Y, bone.Translation.Z);
        return float.IsFinite(at.X);
    }

    /// <summary>An ear / tail as a line (model space), base to tip: through its links' joints and on past the last one
    /// to about where the tip is (an ear with a single bone: up and out from it, as ears go).</summary>
    private static unsafe bool LooseLine(nint actor, ZoneDef zone, List<Vector3> points) {
        points.Clear();
        if(!LooseChain(actor, zone, out var pose, out var links, out _)) return false;
        foreach(var link in links) {
            if(!PeekModel(pose, link, out var bone)) break;   // (only read: this runs from the UI)
            var at = new Vector3(bone.Translation.X, bone.Translation.Y, bone.Translation.Z);
            if(!float.IsFinite(at.X)) break;
            points.Add(at);
        }
        if(points.Count == 0) return false;
        if(points.Count == 1) {
            var side = MathF.Sign(points[0].X);
            points.Add(points[0] + SafeNormal(Vector3.UnitY * 0.85f + Vector3.UnitX * side * 0.5f, Vector3.UnitY) * 0.07f);
        } else points.Add(points[^1] + (points[^1] - points[^2]) * 0.6f);
        return true;
    }

    /// <summary>The point that far along a line (0 base .. 1 tip) and which way the line runs there.</summary>
    private static bool AlongLine(List<Vector3> points, float t, out Vector3 at, out Vector3 dir, out float total) {
        at = dir = default;
        total = 0;
        for(var i = 1; i < points.Count; i++) total += Vector3.Distance(points[i - 1], points[i]);
        if(points.Count < 2 || total < 1e-5f) return false;
        var want = total * Math.Clamp(t, 0, 1);
        for(var i = 1; i < points.Count; i++) {
            var piece = Vector3.Distance(points[i - 1], points[i]);
            if(want > piece && i < points.Count - 1) { want -= piece; continue; }
            dir = SafeNormal(points[i] - points[i - 1], Vector3.UnitY);
            at = points[i - 1] + dir * MathF.Min(want, piece);
            return true;
        }
        return false;
    }

    /// <summary>The spot on an ear / the tail nearest a point (world) - where a hand reaching from there takes it -
    /// as how far along it (kept off the very base and tip) and where that is (world).</summary>
    private bool LooseNearest(nint actor, ZoneDef zone, Vector3 fromWorld, out float t, out Vector3 atWorld) {
        t = 0.5f; atWorld = default;
        var line = new List<Vector3>();
        if(!LooseLine(actor, zone, line) || !Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return false;
        var best = float.MaxValue;
        for(var k = 0; k <= 20; k++) {
            var along = 0.15f + 0.75f * k / 20;
            if(!AlongLine(line, along, out var at, out _, out _)) return false;
            var world = rootAt + Vector3.Transform(at * rootScale, rootTurn);
            var d = Vector3.DistanceSquared(world, fromWorld);
            if(d < best) { best = d; t = along; atWorld = world; }
        }
        return true;
    }

    /// <summary>The spot that far along an ear / the tail (world), and its whole length (world).</summary>
    private bool LoosePointWorld(nint actor, ZoneDef zone, float t, out Vector3 atWorld, out float length) {
        atWorld = default; length = 0;
        var line = new List<Vector3>();
        if(!LooseLine(actor, zone, line) || !AlongLine(line, t, out var at, out _, out var total) ||
            !Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return false;
        atWorld = rootAt + Vector3.Transform(at * rootScale, rootTurn);
        length = total * rootScale.Y;
        return true;
    }

    /// <summary>A hand on an ear / the tail (UI thread): where it holds it (that far along it, as it's drawn now -
    /// bent and swinging) and which way it runs there.</summary>
    private void LooseGripFromPose(HandHold hold) {
        hold.Loose = false;
        var zone = ZoneDef.All[hold.Zone];
        var line = new List<Vector3>();
        if(!LooseLine(hold.Actor, zone, line) || !AlongLine(line, hold.GripT, out var at, out var dir, out var total) ||
            !Root(hold.Actor, out var rootAt, out var rootTurn, out var rootScale)) return;
        hold.GripPointWorld = rootAt + Vector3.Transform(at * rootScale, rootTurn);
        hold.ShaftDirWorld = SafeNormal(Vector3.Transform(dir, rootTurn), Vector3.UnitY);
        hold.ShaftLength = total * rootScale.Y;
        hold.Loose = true;
    }

    /// <summary>The first of a zone's chains this character has (its links, in whichever skeleton holds them).</summary>
    private static unsafe bool LooseChain(nint actor, ZoneDef zone, out hkaPose* pose, out List<int> links, out string[]? names) {
        pose = null; links = new List<int>(); names = null;
        if(zone.Chains == null) return false;
        foreach(var chain in zone.Chains) {
            if(!FindAnyBone(actor, chain[0], out var p, out var root)) continue;
            links.Add(root);
            var bones = p->Skeleton->Bones;
            for(var i = 1; i < chain.Length; i++) {
                var found = -1;
                for(var b = 0; b < bones.Length; b++)
                    if(string.Equals(bones[b].Name.String, chain[i], StringComparison.Ordinal)) { found = b; break; }
                if(found < 0) break;
                links.Add(found);
            }
            pose = p;
            names = chain;
            return true;
        }
        return false;
    }

    // Each link of a tail / ear swings on its own: it has weight (it keeps going the way it went), a joint spring that
    // pulls it toward its share of the bend (stiff at the base, loose toward the tip), and drag. A link's spring pushes
    // its parent back the other way, so a swing at the base runs down the tail as a wave and the tip whips after it.
    private sealed class LooseSim {
        public Vector3[] Angle = Array.Empty<Vector3>();   // each link's turn so far from the base (model space, axis * angle)
        public Vector3[] Speed = Array.Empty<Vector3>();
        public Vector3 Reach;   // held in a hand: the extra bend that brings the held spot to meet the hand (axis * angle)
        public Dictionary<int, hkQsTransformf>? PinLocal;   // held: its bones as they were against their parents (see Pin)
        public float PinWeight;
    }
    private readonly Dictionary<(nint Actor, string Zone), LooseSim> looseSims = new();
    // dragged with the mouse: the spot taken (how far along) and where it's dragged to (the part's model space)
    private readonly Dictionary<(nint Actor, string Zone), (float Along, Vector3 To)> looseDrag = new();

    /// <summary>How a part swings: joint stiffness at the base (Hz), how much looser the tip is (0..1), damping, drag.</summary>
    private static (float Hz, float TipLoose, float Damping, float Drag) LooseFeel(ZoneKind kind) => kind == ZoneKind.Tail
        ? (2.6f, 0.75f, 0.16f, 0.6f)     // a tail: soft, the tip trailing a long way behind
        : (4.2f, 0.45f, 0.22f, 0.8f);    // an ear: springier, it flicks

    /// <summary>Moves a part's links on by <paramref name="dt"/>: each pulled toward its share of the bend.</summary>
    private static bool StepLoose(LooseSim sim, Vector3 bend, ZoneKind kind, float maxAngle, float dt) {
        var n = sim.Angle.Length;
        var (hz, tipLoose, damping, drag) = LooseFeel(kind);
        var steps = Math.Clamp((int)MathF.Ceiling(dt / (1f / 240)), 1, 16);
        var h = dt / steps;
        Span<float> k = stackalloc float[n];
        Span<float> c = stackalloc float[n];
        for(var i = 0; i < n; i++) {
            var w = 2 * MathF.PI * hz * (1 - tipLoose * (n > 1 ? i / (float)(n - 1) : 0));
            k[i] = w * w;
            c[i] = 2 * damping * w;
        }
        Span<Vector3> force = stackalloc Vector3[n];
        for(var step = 0; step < steps; step++) {
            for(var i = 0; i < n; i++) force[i] = -drag * sim.Speed[i];
            for(var i = 0; i < n; i++) {
                // the joint between link i and the one before it (the base: the body)
                var parentAngle = i > 0 ? sim.Angle[i - 1] : Vector3.Zero;
                var parentSpeed = i > 0 ? sim.Speed[i - 1] : Vector3.Zero;
                var want = bend / n;   // (each joint's share of the whole bend)
                var torque = -k[i] * (sim.Angle[i] - parentAngle - want) - c[i] * (sim.Speed[i] - parentSpeed);
                force[i] += torque;
                if(i > 0) force[i - 1] -= torque * 0.5f;   // (pushes the link before back - half: it's held by its own joint too)
            }
            for(var i = 0; i < n; i++) {
                sim.Speed[i] += force[i] * h;
                sim.Angle[i] += sim.Speed[i] * h;
            }
        }
        // nothing flies off: each joint at most a little past its share of the limit, the tip at most well past it
        var jointMax = maxAngle * 1.5f / n;
        for(var i = 0; i < n; i++) {
            var parentAngle = i > 0 ? sim.Angle[i - 1] : Vector3.Zero;
            var joint = sim.Angle[i] - parentAngle;
            var len = joint.Length();
            if(len > jointMax) sim.Angle[i] = parentAngle + joint * (jointMax / len);
        }
        var still = true;
        for(var i = 0; i < n; i++)
            if(sim.Angle[i].LengthSquared() > 1e-6f || sim.Speed[i].LengthSquared() > 1e-4f) { still = false; break; }
        return still;
    }

    /// <summary>Your hand holding an ear / the tail: it bends to meet the hand, like a hand being held - the held spot
    /// is brought toward your shoulder until it's comfortably within your arm's reach. (Worked out on the part as the
    /// game posed it, bent by the whole wanted bend at once; nudged a bit every frame until it lands right.) Let go,
    /// it eases back (and swings).</summary>
    private unsafe void UpdateReach(nint actor, BoneSpring driver, LooseSim sim, List<int> links,
        Dictionary<int, hkQsTransformf> starts, hkaPose* pose, float maxAngle, float dt) {
        var zone = Array.IndexOf(ZoneDef.All, driver.Zone);
        var hold = zone >= 0 ? HandOn(actor, zone) : null;
        if(hold is { Weight: <= 0 }) hold = null;
        var key = (actor, driver.Zone.Name);
        // (a drag that's over: no hand keeping it, and the mouse let go)
        if(looseDrag.ContainsKey(key) && hold == null && !(press is { } p && p.Target.Actor == actor && p.Target.Zone == zone)) looseDrag.Remove(key);
        var dragged = looseDrag.TryGetValue(key, out var drag);
        if((hold == null && !dragged) || !Root(actor, out var tAt, out var tTurn, out var tScale)) {
            sim.Reach *= MathF.Exp(-dt * 6);
            if(sim.Reach.LengthSquared() < 1e-6f) sim.Reach = Vector3.Zero;
            return;
        }
        // your arm (holding it): its shoulder and reach, in the part's model space
        var toPart = Quaternion.Inverse(tTurn);
        Vector3 shoulderHere = default;
        var comfortable = 0f;
        if(hold != null && SelfActor() is { } self && Root(self.Address, out var mAt, out var mTurn, out var mScale)) {
            var handBody = HandBody(self.Address);
            var s = SideName[hold.Side];
            if(ModelPoint(self.Address, handBody, $"j_ude_a_{s}", out var shoulder) && ModelPoint(self.Address, handBody, $"j_ude_b_{s}", out var elbow) &&
                ModelPoint(self.Address, handBody, $"j_te_{s}", out var wrist)) {
                var shoulderWorld = mAt + Vector3.Transform(shoulder * mScale, mTurn);
                shoulderHere = Vector3.Transform(shoulderWorld - tAt, toPart) / tScale;
                comfortable = (Vector3.Distance(shoulder, elbow) + Vector3.Distance(elbow, wrist)) * mScale.Y * 0.8f / MathF.Max(tScale.Y, 0.01f);
            }
        }
        var along = dragged ? drag.Along : hold!.GripT;
        // its line unbent (as the game posed it)
        var line = new List<Vector3>();
        foreach(var link in links) line.Add(ToVector(starts[link].Translation));
        if(line.Count == 1) {
            var side = MathF.Sign(line[0].X);
            line.Add(line[0] + SafeNormal(Vector3.UnitY * 0.85f + Vector3.UnitX * side * 0.5f, Vector3.UnitY) * 0.07f);
        } else line.Add(line[^1] + (line[^1] - line[^2]) * 0.6f);
        var pivot = line[0];
        if(!AlongLine(line, along, out var restSpot, out _, out _)) return;
        // where the spot should be: where the mouse drags it (else as it is) - and held in a hand, if that's too far from
        // you, toward you to a comfortable reach
        var wanted = dragged ? drag.To : restSpot;
        if(comfortable > 0) {
            var fromShoulder = wanted - shoulderHere;
            if(fromShoulder.Length() > comfortable) wanted = shoulderHere + SafeNormal(fromShoulder, Vector3.UnitZ) * comfortable;
        }
        // where the whole bend puts it now (pulls on top included), and the turn round the base still missing
        var bend = BoneSpring.SoftLimit(driver.Turn + sim.Reach, maxAngle);
        var bent = BentLine(line, bend);
        if(!AlongLine(bent, along, out var spotNow, out _, out _)) return;
        var missing = FromTo(spotNow - pivot, wanted - pivot);
        var angle = 2 * MathF.Acos(Math.Clamp(missing.W, -1, 1));
        if(angle > MathF.PI) angle -= 2 * MathF.PI;
        var axis = new Vector3(missing.X, missing.Y, missing.Z);
        if(axis.LengthSquared() < 1e-12f || !float.IsFinite(angle)) return;
        var step = Math.Clamp(dt * (dragged ? 14 : 8), 0, 1) * (hold?.Weight ?? 1);
        sim.Reach = BoneSpring.Limit(sim.Reach + Vector3.Normalize(axis) * angle * step, maxAngle * 1.2f);
    }

    /// <summary>A line bent by a whole bend shared evenly between its joints (each turning what comes after it).</summary>
    private static List<Vector3> BentLine(List<Vector3> line, Vector3 bend) {
        var points = new List<Vector3>(line);
        var joints = points.Count - 1;
        if(joints < 1) return points;
        var turn = BoneSpring.RotationOf(bend / joints);
        for(var i = 0; i < joints; i++)
            for(var j = i + 1; j < points.Count; j++) points[j] = points[i] + Vector3.Transform(points[j] - points[i], turn);
        return points;
    }

    /// <summary>Ears / tail: the chain bent by the zone's spring - each link swinging on its own (see the sim), turned
    /// round its own joint, carrying everything after it. False once it has settled (put back as it was).</summary>
    private unsafe bool BendLooseChain(nint actor, BoneSpring driver, float dt) {
        var key = (actor, driver.Zone.Name);
        if(!LooseChain(actor, driver.Zone, out var pose, out var links, out var names) || links.Count == 0) {
            if(looseSaid.Add($"{driver.Zone.Name}?")) Log.Warning($"[zones] {driver.Zone.Name}: none of its bones are in this character's skeletons");
            looseSims.Remove(key);
            return false;
        }
        if(looseSaid.Add($"{driver.Zone.Name}:{string.Join(",", names!)}"))
            Log.Warning($"[zones] {driver.Zone.Name}: bending {string.Join(" > ", names![..links.Count])}");
        var parents = pose->Skeleton->ParentIndices;
        var count = pose->Skeleton->Bones.Length;
        // everything hanging off the chain's root (in bone order: parents come before their children)
        var under = new List<int>();
        var inside = new bool[count];
        inside[links[0]] = true;
        under.Add(links[0]);
        for(var b = links[0] + 1; b < count; b++) {
            int parent = parents[b];
            if(parent >= 0 && parent < count && inside[parent]) { inside[b] = true; under.Add(b); }
        }
        bool Below(int bone, int link) {
            for(var b = bone; b >= 0 && b < count; b = parents[b]) if(b == link) return true;
            return false;
        }
        // where each starts: as the game posed it (or, if it hasn't since our last change, what it was before that)
        var result = new Dictionary<int, hkQsTransformf>(under.Count);
        var starts = new Dictionary<int, hkQsTransformf>(under.Count);
        foreach(var b in under) {
            var bone = BoneAt(pose, b, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) return false;
            var current = *bone;
            var start = looseWritten.TryGetValue(((nint)pose, b), out var last) && last.Valid && Same(current, last.Result) ? last.Base : current;
            starts[b] = start;
            result[b] = start;
        }
        // the links' swing
        if(!looseSims.TryGetValue(key, out var sim) || sim.Angle.Length != links.Count) {
            sim = new LooseSim { Angle = new Vector3[links.Count], Speed = new Vector3[links.Count] };
            looseSims[key] = sim;
        }
        // held: its own animation (a tail's sway) stops - it stays as it was when taken, still moving with the body
        var poseAddr = (nint)pose;
        var pinned = Pin(under, starts, b => b >= 0 && b < count ? parents[b] : -1, p => {
            if(p < 0 || p >= count) return null;
            var pb = BoneAt(((hkaPose*)poseAddr), p, hkaPose.PropagateOrNot.DontPropagate);
            return pb == null ? null : *pb;
        }, driver.Held, dt, ref sim.PinLocal, ref sim.PinWeight);
        foreach(var b in under) result[b] = pinned[b];
        var maxAngle = driver.Zone.MaxAngle * MathF.PI / 180;
        UpdateReach(actor, driver, sim, links, pinned, pose, maxAngle, dt);
        var bend = BoneSpring.SoftLimit(driver.Turn + sim.Reach, maxAngle);
        var still = StepLoose(sim, bend, driver.Zone.Kind, maxAngle, dt);
        var settled = !driver.Held && driver.Resting && still && sim.Reach.LengthSquared() < 1e-6f && sim.PinWeight <= 0;
        if(!settled) {
            for(var i = 0; i < links.Count; i++) {
                var joint = sim.Angle[i] - (i > 0 ? sim.Angle[i - 1] : Vector3.Zero);
                var turn = BoneSpring.RotationOf(joint);
                if(turn == Quaternion.Identity) continue;
                var link = links[i];
                var pivot = ToVector(result[link].Translation);
                foreach(var b in under) if(Below(b, link)) result[b] = Moved(result[b], pivot, pivot, turn, 1);
            }
        }
        foreach(var b in under) {
            var bone = BoneAt(pose, b, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            var written = settled ? starts[b] : result[b];
            *bone = written;
            if(settled) looseWritten.Remove(((nint)pose, b));
            else looseWritten[((nint)pose, b)] = new Written { Valid = true, Base = starts[b], Result = written };
        }
        if(settled) looseSims.Remove(key);
        return !settled;
    }
}
