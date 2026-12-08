using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using GameCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace GrabbySlappy;

// How thick the penis really is: read from the character's own models (the body mod Penumbra gives them) - the
// vertices weighted to the shaft bones, and how far they sit from the shaft's middle line. Done once per character
// (in the background); the hand's tube uses it, grown live with the bones' scale (Customize+, height).
public sealed partial class Plugin {
    private readonly ConcurrentDictionary<nint, float> measuredRadius = new();   // by character: radius, model units
    private readonly ConcurrentDictionary<nint, byte> measuring = new();
    internal string measureNote = string.Empty;

    /// <summary>The measured radius for that character, if it has been measured (0 = not yet / nothing found).</summary>
    private float MeasuredRadius(nint actor) => measuredRadius.TryGetValue(actor, out var r) ? r : 0;

    internal void ForgetMeasurements() { measuredRadius.Clear(); measureNote = string.Empty; }

    /// <summary>Starts measuring a character's penis (once). Collects what's needed here, reads the models in the background.</summary>
    private readonly ConcurrentDictionary<nint, string> measuredFrom = new();   // what it was measured from (changes: again)

    private unsafe void RequestMeasure(nint actor) {
        var signature = Signature(actor);
        if(measuredRadius.ContainsKey(actor) && measuredFrom.TryGetValue(actor, out var was) && was != signature) measuredRadius.TryRemove(actor, out _);
        if(measuredRadius.ContainsKey(actor) || !measuring.TryAdd(actor, 0)) return;
        measuredFrom[actor] = signature;
        try {
            var draw = ((GameCharacter*)actor)->GameObject.DrawObject;
            if(draw == null || draw->Object.GetObjectType() != ObjectType.CharacterBase) { measuring.TryRemove(actor, out _); return; }
            var characterBase = (CharacterBase*)draw;
            var files = new List<string>();
            for(var i = 0; i < characterBase->SlotCount; i++) {
                var model = characterBase->Models[i];
                if(model == null || model->ModelResourceHandle == null) continue;
                var name = FixPath(model->ModelResourceHandle->ResourceHandle.FileName.ToString());
                var bar = name.LastIndexOf('|');
                if(bar >= 0) name = name[(bar + 1)..];
                if(name.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)) files.Add(name);
            }
            // the shaft bones' rest positions (the models are in the rest pose)
            var pose = Pose(actor, out _);
            var chains = new List<(string[] Names, Vector3[] Points)>();
            if(pose != null) {
                var zone = Array.Find(ZoneDef.All, z => z.Kind == ZoneKind.Penis);
                foreach(var chain in zone?.Chains ?? Array.Empty<string[]>()) {
                    var points = new List<Vector3>();
                    var names = new List<string>();
                    foreach(var bone in chain) {
                        var index = FindBone(pose, bone);
                        if(index < 0) break;
                        points.Add(RestPosition(pose, index));
                        names.Add(bone);
                    }
                    if(points.Count >= 2) chains.Add((names.ToArray(), points.ToArray()));
                }
            }
            if(files.Count == 0 || chains.Count == 0) { measuring.TryRemove(actor, out _); return; }
            Task.Run(() => Measure(actor, files, chains));
        } catch(Exception ex) {
            Log.Warning(ex, "Couldn't start measuring.");
            measuring.TryRemove(actor, out _);
        }
    }

    private static unsafe int FindBone(hkaPose* pose, string name) {
        var bones = pose->Skeleton->Bones;
        for(var i = 0; i < bones.Length; i++) if(bones[i].Name.String == name) return i;
        return -1;
    }

    /// <summary>A bone's position in the skeleton's rest pose (model space), from its parents' rest transforms.</summary>
    private static unsafe Vector3 RestPosition(hkaPose* pose, int index) {
        var parents = pose->Skeleton->ParentIndices;
        var reference = pose->Skeleton->ReferencePose;
        var chain = new List<int>();
        for(var i = index; i >= 0; i = parents[i]) chain.Add(i);
        var at = Vector3.Zero;
        var turn = Quaternion.Identity;
        var scale = Vector3.One;
        for(var k = chain.Count - 1; k >= 0; k--) {
            var local = reference[chain[k]];
            at += Vector3.Transform(ToVector(local.Translation) * scale, turn);
            turn = Quaternion.Normalize(turn * new Quaternion(local.Rotation.X, local.Rotation.Y, local.Rotation.Z, local.Rotation.W));
            scale *= ToVector(local.Scale);
        }
        return at;
    }

    private void Measure(nint actor, List<string> files, List<(string[] Names, Vector3[] Points)> chains) {
        try {
            var distances = new List<float>();
            var groups = new Dictionary<string, List<Vector3>>();
            int loaded = 0, withBones = 0, meshesUsing = 0, vertexCount = 0;
            var seenShaftNames = new HashSet<string>();
            string firstProblem = string.Empty;
            var shaft = new Dictionary<string, (Vector3 From, Vector3 To)>();
            foreach(var (names, points) in chains)
                for(var i = 0; i < names.Length; i++) {
                    // each bone's piece of the shaft: to the next bone (the last one: on as far again)
                    var to = i + 1 < points.Length ? points[i + 1] : points[i] + (points[i] - points[i - 1]);
                    shaft[names[i]] = (points[i], to);
                }
            foreach(var file in files) {
                MdlReader mdl;
                try {
                    var bytes = Path.IsPathRooted(file) ? File.ReadAllBytes(file) : Data.GetFile(file)?.Data;
                    if(bytes == null) {
                        Log.Warning($"[measure] couldn't find {file}");
                        if(firstProblem.Length == 0) firstProblem = $"not found: {file}";
                        continue;
                    }
                    mdl = MdlReader.Read(bytes);
                } catch(Exception ex) {
                    Log.Warning($"[measure] couldn't read {file}: {ex.GetType().Name}: {ex.Message}");
                    if(firstProblem.Length == 0) firstProblem = $"{Path.GetFileName(file)}: {ex.GetType().Name}: {ex.Message}";
                    continue;
                }
                loaded++;
                var hasShaft = false;
                foreach(var boneName in mdl.AllBones) if(shaft.ContainsKey(boneName)) { hasShaft = true; seenShaftNames.Add(boneName); }
                if(hasShaft) withBones++;
                Log.Information($"[measure] {file}: v{mdl.Version:X}, {mdl.AllBones.Length} bones, shaft bones: {hasShaft}, meshes {mdl.Meshes.Count}");
                if(!hasShaft) continue;
                foreach(var mesh in mdl.Meshes) {
                    var uses = false;
                    foreach(var bone in mesh.Bones) if(shaft.ContainsKey(bone)) { uses = true; break; }
                    if(!uses) continue;
                    meshesUsing++;
                    foreach(var (p, _, slots, weights) in mesh.Vertices) {
                        vertexCount++;
                        // the bone this vertex mostly follows
                        var best = 0;
                        var count = Math.Min(slots.Length, weights.Length);
                        for(var k = 1; k < count; k++) if(weights[k] > weights[best]) best = k;
                        if(weights[best] < 0.5f) continue;
                        var boneSlot = slots[best];
                        if(boneSlot >= mesh.Bones.Length || !shaft.TryGetValue(mesh.Bones[boneSlot], out var piece)) continue;
                        var boneKey = mesh.Bones[boneSlot];
                        if(!groups.TryGetValue(boneKey, out var group)) groups[boneKey] = group = new List<Vector3>();
                        group.Add(p);
                    }
                }
            }
            // each bone's points: how far they sit from their own middle line (along the bone) - so a model that sits a bit
            // off the skeleton (other race, body mod) still measures right
            foreach(var (boneKey, group) in groups) {
                if(group.Count < 8) continue;
                var piece = shaft[boneKey];
                var along = piece.To - piece.From;
                if(along.LengthSquared() < 1e-10f) continue;
                along = Vector3.Normalize(along);
                var middle = Vector3.Zero;
                foreach(var q in group) middle += q;
                middle /= group.Count;
                foreach(var q in group) {
                    var d = q - middle;
                    distances.Add((d - along * Vector3.Dot(d, along)).Length());
                }
            }
            Log.Information($"[measure] files {files.Count}, loaded {loaded}, with shaft bones {withBones} ({string.Join(",", seenShaftNames)}), meshes using them {meshesUsing}, their vertices {vertexCount}, on the shaft {distances.Count}");
            if(distances.Count < 20) {
                measureNote = $"No penis found: {files.Count} models, {loaded} read, {withBones} with shaft bones, {meshesUsing} meshes on them, {distances.Count} points - using the thickness setting." + (firstProblem.Length > 0 ? $"\nFirst problem: {firstProblem}" : string.Empty);
                measuredRadius[actor] = 0;
                return;
            }
            distances.Sort();
            // the shaft's surface: most of its points sit about this far out (the middle of them; the head flares wider)
            var radius = distances[distances.Count / 2];
            if(radius < 0.004f || radius > 0.05f) {
                measureNote = $"Measured {radius * 200:0.0} cm thick, which can't be right - using the thickness setting.";
                Log.Information($"[measure] unlikely radius {radius:0.000}");
                measuredRadius[actor] = 0;
                return;
            }
            measuredRadius[actor] = radius;
            measureNote = $"Measured from the model: {radius * 200:0.0} cm thick ({distances.Count} points).";
            Log.Information($"Penis measured for {actor:X}: radius {radius:0.000} from {distances.Count} vertices.");
        } catch(Exception ex) {
            Log.Warning(ex, "Measuring the penis failed.");
            measuredRadius[actor] = 0;
            measureNote = "Couldn't read the model - using the thickness setting.";
        } finally {
            measuring.TryRemove(actor, out _);
        }
    }

    private static float DistanceToPiece(Vector3 point, Vector3 from, Vector3 to) {
        var line = to - from;
        var t = line.LengthSquared() > 1e-10f ? Math.Clamp(Vector3.Dot(point - from, line) / line.LengthSquared(), 0, 1) : 0;
        return Vector3.Distance(point, from + line * t);
    }
}
