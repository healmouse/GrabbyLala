using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace GrabbySlappy;

// Leashing minions: a chain / thin chain / leather / retractable leash put on anywhere on a minion's body - as the nipple
// chain's clamps: Ctrl over a minion in reach while carrying one of those, a dot on its skin under the mouse; click, it's
// clipped on there (hold and drag on it after to move it). The spot is a point of the minion's own model, so it moves
// with whatever bone moves that part of it. The minion isn't walked about - it goes where it goes (yours follows you).
// (Their models aren't people's: read here on their own - the bones and the skin as they are, nothing human about them.)
public sealed partial class Plugin {
    private sealed class CreatureCloud {
        public readonly Dictionary<string, (Vector3 At, Quaternion Turn, Vector3 Scale)> Rest = new();
        public readonly List<string> Bones = new();
        public readonly List<(Vector3 Spot, Vector3 Normal, int[] Bones, float[] Weights)> Points = new();
        public volatile bool Done;
        public string Signature = string.Empty;
        public long CheckedAt;
    }

    private readonly ConcurrentDictionary<nint, CreatureCloud> creatureSkins = new();
    private readonly Dictionary<nint, Body> creatureBodies = new();
    private readonly Dictionary<(nint Actor, Vector3 Spot), (CreatureCloud Cloud, int Point)> creatureSpotCache = new();
    private (nint Actor, Vector3 Spot)? minionPicked;   // (carrying a leash: the spot picked on the minion it's being clipped on)
    private LeashLine? minionDragging;
    private bool minionMouseWas;

    private static unsafe bool IsCompanion(nint actor) =>
        actor != 0 && ((GameObjectStruct*)actor)->ObjectKind == FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Companion;

    /// <summary>This minion is yours (out with you).</summary>
    private static unsafe bool MyMinion(nint self, nint minion) {
        var me = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)self;
        var it = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)minion;
        var id = ((GameObjectStruct*)self)->EntityId;
        return (nint)me->CompanionData.CompanionObject == minion || it->CompanionOwnerId == id || ((GameObjectStruct*)minion)->OwnerId == id;
    }

    private Body CreatureBody(nint actor) {
        if(!creatureBodies.TryGetValue(actor, out var body)) {
            if(creatureBodies.Count > 32) creatureBodies.Clear();
            creatureBodies[actor] = body = new Body { Actor = actor };
        }
        return body;
    }

    /// <summary>A minion's skin read (once, in the background - again if its model changes).</summary>
    private unsafe void RequestCreatureSkin(nint actor) {
        var now = Environment.TickCount64;
        if(creatureSkins.TryGetValue(actor, out var old)) {
            if(!old.Done || now - old.CheckedAt < 1000) return;
            old.CheckedAt = now;
            if(Signature(actor) == old.Signature) return;
            creatureSkins.TryRemove(actor, out _);
        }
        var cloud = new CreatureCloud { Signature = Signature(actor), CheckedAt = now };
        if(!creatureSkins.TryAdd(actor, cloud)) return;
        try {
            var pose = MinionPose(actor, out _);
            var files = ModelFiles(actor);
            if(pose == null || files.Count == 0) { cloud.Done = true; return; }
            var bones = pose->Skeleton->Bones;
            for(var i = 0; i < bones.Length; i++) {
                var name = bones[i].Name.String;
                if(!string.IsNullOrEmpty(name)) cloud.Rest[name] = RestTransform(pose, i);
            }
            Task.Run(() => LoadCreatureSkin(cloud, files));
        } catch(Exception ex) {
            Log.Warning($"[leash] couldn't read a minion's model ({ex.Message})");
            cloud.Done = true;
        }
    }

    private void LoadCreatureSkin(CreatureCloud cloud, List<string> files) {
        try {
            var slots = new Dictionary<string, int>();
            var notes = new List<string>();
            var all = new List<(Vector3 Spot, Vector3 Normal, int[] Bones, float[] Weights)>();
            foreach(var file in files) {
                MdlReader mdl;
                try {
                    var bytes = ReadModelBytes(file);
                    if(bytes == null) continue;
                    mdl = MdlReader.Read(bytes, rigidToo: true);
                } catch(Exception ex) { notes.Add($"{System.IO.Path.GetFileName(file)}: unreadable ({ex.GetType().Name})"); continue; }
                var read = 0;
                var unknownBones = new HashSet<string>();
                foreach(var mesh in mdl.Meshes) {
                    // (eyes and all: anywhere on a minion's a place for it)
                    if(mesh.Bones.Length == 0 && mesh.Vertices.Count > 0) { unknownBones.Add("(no bone table)"); continue; }
                    foreach(var (p, normal, indices, weights) in mesh.Vertices) {
                        read++;
                        var n = Math.Min(indices.Length, weights.Length);
                        var used = new List<int>();
                        var ws = new List<float>();
                        for(var k = 0; k < n; k++) {
                            if(weights[k] <= 0 || indices[k] >= mesh.Bones.Length) continue;
                            var bone = mesh.Bones[indices[k]];
                            if(!cloud.Rest.ContainsKey(bone)) { unknownBones.Add(bone); continue; }
                            if(!slots.TryGetValue(bone, out var slot)) { slot = slots[bone] = cloud.Bones.Count; cloud.Bones.Add(bone); }
                            used.Add(slot);
                            ws.Add(weights[k]);
                        }
                        if(used.Count == 0) continue;
                        var total = 0f;
                        foreach(var w in ws) total += w;
                        for(var k = 0; k < ws.Count; k++) ws[k] /= total;
                        all.Add((p, normal, used.ToArray(), ws.ToArray()));
                    }
                }
                notes.Add($"{System.IO.Path.GetFileName(file)}: {mdl.Meshes.Count} meshes, {read} points{(unknownBones.Count > 0 ? $", bones not in its skeleton: {string.Join(" ", unknownBones)}" : string.Empty)}");
            }
            // thinned out evenly by area: one point per small cube
            var taken = new HashSet<(int, int, int)>();
            const float cube = 0.008f;
            foreach(var v in all)
                if(taken.Add(((int)MathF.Floor(v.Spot.X / cube), (int)MathF.Floor(v.Spot.Y / cube), (int)MathF.Floor(v.Spot.Z / cube))))
                    cloud.Points.Add(v);
            // (nothing of its skin readable: its bones stand in - a spot on each, so a leash still goes on anywhere along it)
            if(cloud.Points.Count == 0)
                foreach(var (name, rest) in cloud.Rest) {
                    if(name.StartsWith("n_", StringComparison.Ordinal) && name != "n_hara") continue;   // (the root / placement ones)
                    if(!slots.TryGetValue(name, out var slot)) { slot = slots[name] = cloud.Bones.Count; cloud.Bones.Add(name); }
                    cloud.Points.Add((rest.At, Vector3.UnitY, new[] { slot }, new[] { 1f }));
                }
            Log.Warning($"[leash] a minion's skin: {cloud.Points.Count} points from {all.Count} ({string.Join("; ", notes)})");
        } catch(Exception ex) {
            Log.Warning($"[leash] reading a minion's skin failed ({ex.Message})");
        } finally {
            cloud.Done = true;
        }
    }

    /// <summary>A minion's skin now (world), every point - or only <paramref name="only"/>.</summary>
    private unsafe bool CreaturePointsNow(nint actor, CreatureCloud cloud, List<(Vector3 World, Vector3 Normal, int Index)> output, int only = -1) {
        output.Clear();
        var pose = MinionPose(actor, out var skeleton);
        if(pose == null || skeleton == null || !cloud.Done) return false;
        var rootAt = (Vector3)skeleton->Transform.Position;
        var rootTurn = skeleton->Transform.Rotation;
        var rootScale = (Vector3)skeleton->Transform.Scale;
        var body = CreatureBody(actor);
        var count = cloud.Bones.Count;
        var ok = new bool[count];
        var spin = new Quaternion[count];
        var curAt = new Vector3[count];
        var curTurn = new Quaternion[count];
        var restAt = new Vector3[count];
        var restUndo = new Quaternion[count];
        var grow = new Vector3[count];
        for(var b = 0; b < count; b++) {
            var name = cloud.Bones[b];
            var index = BoneIndex(body, pose, name);
            if(index < 0 || !cloud.Rest.TryGetValue(name, out var rest) || !PeekModel(pose, index, out var t)) continue;
            ok[b] = true;
            curAt[b] = ToVector(t.Translation);
            curTurn[b] = new Quaternion(t.Rotation.X, t.Rotation.Y, t.Rotation.Z, t.Rotation.W);
            var scale = ToVector(t.Scale);
            grow[b] = new Vector3(scale.X / MathF.Max(rest.Scale.X, 1e-4f), scale.Y / MathF.Max(rest.Scale.Y, 1e-4f), scale.Z / MathF.Max(rest.Scale.Z, 1e-4f));
            restAt[b] = rest.At;
            restUndo[b] = Quaternion.Inverse(rest.Turn);
            spin[b] = Quaternion.Normalize(curTurn[b] * restUndo[b]);
        }
        void One(int i) {
            var (restPos, normal, bones, weights) = cloud.Points[i];
            Vector3 sum = Vector3.Zero, facing = Vector3.Zero;
            var total = 0f;
            for(var k = 0; k < bones.Length; k++) {
                var b = bones[k];
                if(!ok[b]) continue;
                var local = Vector3.Transform(restPos - restAt[b], restUndo[b]);
                sum += (curAt[b] + Vector3.Transform(local * grow[b], curTurn[b])) * weights[k];
                facing += Vector3.Transform(normal, spin[b]) * weights[k];
                total += weights[k];
            }
            if(total <= 0.01f) return;
            var model = sum / total;
            output.Add((rootAt + Vector3.Transform(model * rootScale, rootTurn), SafeNormal(Vector3.Transform(facing, rootTurn), Vector3.UnitY), i));
        }
        if(only >= 0) { if(only < cloud.Points.Count) One(only); }
        else for(var i = 0; i < cloud.Points.Count; i++) One(i);
        return output.Count > 0;
    }

    private readonly List<(Vector3 World, Vector3 Normal, int Index)> creatureScratch = new();

    /// <summary>A leash's spot on a minion (world, a hair out of its skin) and the way out there.</summary>
    private bool MinionSpotNow(nint actor, Vector3 spot, out Vector3 point, out Vector3 outWay, LeashTune? tuned = null) {
        point = outWay = default;
        RequestCreatureSkin(actor);
        if(!creatureSkins.TryGetValue(actor, out var cloud) || !cloud.Done || cloud.Points.Count == 0) return false;
        if(!creatureSpotCache.TryGetValue((actor, spot), out var known) || known.Cloud != cloud) {
            var best = -1;
            var bestDistance = float.MaxValue;
            for(var i = 0; i < cloud.Points.Count; i++) {
                var d = Vector3.DistanceSquared(cloud.Points[i].Spot, spot);
                if(d < bestDistance) { bestDistance = d; best = i; }
            }
            if(creatureSpotCache.Count > 64) creatureSpotCache.Clear();
            creatureSpotCache[(actor, spot)] = known = (cloud, best);
        }
        if(known.Point < 0 || !CreaturePointsNow(actor, cloud, creatureScratch, known.Point)) return false;
        var (world, normal, _) = creatureScratch[0];
        point = world + normal * (tuned ?? MyTune).MinionOut;
        outWay = normal;
        return float.IsFinite(point.X);
    }

    /// <summary>Ctrl over a minion: carrying a chain / leather / retractable leash - one in reach, the dot where it'd
    /// go, a click clips it on there; one already on your leash - click / drag to move it. True: the mouse is this's.</summary>
    private unsafe bool UpdateMinionSpot() {
        var down = (GetAsyncKeyState(0x01) & 0x8000) != 0;
        var pressed = down && !minionMouseWas;
        minionMouseWas = down;
        var lines = new List<LeashLine>();
        foreach(var line in leashLines) if(IsCompanion(line.Actor) && ObjectAlive(line.Actor)) lines.Add(line);
        var carried = leashCarry && ThroatType(TypePart(leashCarrySkin)) && (leashReachTo == 0 || leashReachClipped);
        var io = ImGui.GetIO();
        var ctrl = io.KeyCtrl || (GetAsyncKeyState(0x11) & 0x8000) != 0;
        if(minionDragging != null && (!down || !ctrl || !lines.Contains(minionDragging))) {
            if(lines.Contains(minionDragging) && minionDragging.MinionRest is { } placed && MinionSpotNow(minionDragging.Actor, placed, out var at, out _))
                PlaySound("clip_click", at, 0.6f, 0.75f);
            minionDragging = null;
            return down;
        }
        if((lines.Count == 0 && !carried) || !ctrl || typingNow || Client.IsGPosing || Objects.LocalPlayer is not { } self) return false;
        if(io.WantCaptureMouse && !grabOverlayUp) return false;
        if(!CameraPosition(out var camera)) return false;
        var mouse = ImGui.GetMousePos();
        var who = new List<(nint Actor, LeashLine? Line)>();
        foreach(var line in lines) who.Add((line.Actor, line));
        if(carried && minionDragging == null)
            foreach(var obj in Objects) {
                if(!IsCompanion(obj.Address) || !MyMinion(self.Address, obj.Address) || LeashLineOf(obj.Address) != null) continue;   // (only your own minion)
                if(Horizontal(obj.Position - self.Position).Length() > config.LeashReach + 0.5f) continue;
                who.Add((obj.Address, null));
            }
        var wide = 30 * ImGuiHelpers.GlobalScale;
        (nint Actor, LeashLine? Line, CreatureCloud Cloud, int Index, Vector3 World)? pick = null;
        var nearest = float.MaxValue;
        var candidates = new List<(nint Actor, LeashLine? Line, CreatureCloud Cloud, int Index, Vector3 World, float Depth, float Distance)>();
        foreach(var (actor, line) in who) {
            RequestCreatureSkin(actor);
            if(!creatureSkins.TryGetValue(actor, out var cloud) || !cloud.Done || !CreaturePointsNow(actor, cloud, creatureScratch)) continue;
            foreach(var (world, _, index) in creatureScratch) {
                if(!GameGui.WorldToScreen(world, out var screen)) continue;
                var distance = Vector2.Distance(mouse, screen);
                if(distance >= wide) continue;
                var depth = Vector3.Distance(camera, world);
                nearest = MathF.Min(nearest, depth);
                candidates.Add((actor, line, cloud, index, world, depth, distance));
            }
        }
        var best = float.MaxValue;
        foreach(var c in candidates)
            if(c.Depth <= nearest + 0.03f && c.Distance < best) { best = c.Distance; pick = (c.Actor, c.Line, c.Cloud, c.Index, c.World); }
        if(minionDragging != null && pick is { } other && other.Line != minionDragging) pick = null;
        if(pick is not { } hit) return minionDragging != null;
        var spot = hit.Cloud.Points[hit.Index].Spot;
        if(hit.Line != null) {
            if(pressed) minionDragging = hit.Line;
            if(minionDragging == hit.Line) hit.Line.MinionRest = spot;
        } else if(pressed) {
            minionPicked = (hit.Actor, spot);
            StartLeashReach(hit.Actor);
            if(leashReachTo != hit.Actor) minionPicked = null;
            return true;
        }
        if(GameGui.WorldToScreen(hit.World, out var dot)) {
            var draw = ImGui.GetForegroundDrawList();
            var r = 4.5f * ImGuiHelpers.GlobalScale;
            draw.AddCircleFilled(dot, r, 0xE0FFFFFF);
            draw.AddCircle(dot, r, 0xC0000000, 16, 1.5f);
        }
        return pressed || minionDragging != null;
    }
}
