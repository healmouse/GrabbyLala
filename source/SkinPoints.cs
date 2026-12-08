using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using GameCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace GrabbySlappy;

// The skin around the grabbable parts, read from every model the character wears (body, legs, body mods...): the
// vertices that mostly follow a butt / breast / penis bone, kept in that bone's rest pose and moved with it every
// frame. Step one of snapping hands to the body: drawn as dots, so we can see whether they sit on the real skin.
public sealed partial class Plugin {
    private sealed class SkinVertex {
        public Vector3 Rest;          // rest pose position (model space)
        public Vector3 RestNormal;    // the surface's facing there (out of the skin)
        public int[] Bones = null!;   // into SkinCloud.BoneNames
        public float[] Weights = null!;
        public ZoneKind Kind;
        public float T = float.NaN;   // penis: how far along the shaft (0 = base, 1 = last joint; past it: the tip)
        public int Chain = -1;        // penis: which chain (erect / flaccid)
        public string PartBone = string.Empty;   // the part bone it follows most (its side: _l / _r)
        public int Index;                        // its place in its cloud's list
        public TouchArea Area;                   // skin a hand rests on: which of the touch zones it's in (None: not one)
        public int MainBone = -1;                // the patch of skin it's in (into SkinCloud.Patches) - set with them
    }

    /// <summary>The zones a hand just rests on (the skin's other parts can't be grabbed at all).</summary>
    internal enum TouchArea : byte { None, Hair, Throat, Feet, Hips, Back, Legs }

    /// <summary>Which touch zone a skin point is in: by the bone it mostly follows and which way it faces (rest pose:
    /// +Z forward, +X the character's left). Hair: on the head. Throat: the neck, not its back. Feet: the feet and toes.
    /// Hips: the pelvis's sides. Back: the spine's skin facing behind (the waist's back up to between the shoulders).</summary>
    private static TouchArea AreaOf(string bone, Vector3 facing, bool hair) {
        if(hair) return TouchArea.Hair;
        if(bone == "j_kubi" || bone.StartsWith("j_kubi", StringComparison.Ordinal)) return facing.Z > -0.25f ? TouchArea.Throat : TouchArea.None;
        if(bone.StartsWith("j_asi_d", StringComparison.Ordinal) || bone.StartsWith("j_asi_e", StringComparison.Ordinal)) return TouchArea.Feet;
        // (the knees and the lower legs: reached by crouching or kneeling to them - KissLegs.cs)
        if(bone.StartsWith("j_asi_b", StringComparison.Ordinal) || bone.StartsWith("j_asi_c", StringComparison.Ordinal)) return TouchArea.Legs;
        if(bone == "j_kosi" && MathF.Abs(facing.X) > 0.35f) return TouchArea.Hips;
        if(bone.StartsWith("j_sebo", StringComparison.Ordinal) && facing.Z < -0.3f) return TouchArea.Back;
        return TouchArea.None;
    }

    /// <summary>A point of the character's own hand skin: blended over the bones it's weighted to (at a knuckle it
    /// bends with both), each bone's share kept in that bone's own space (rest pose).</summary>
    private sealed class HandPoint {
        public string Top = string.Empty;          // the bone it follows most (which finger / the palm)
        public string[] Bones = Array.Empty<string>();
        public Vector3[] Locals = Array.Empty<Vector3>();
        public float[] Weights = Array.Empty<float>();
        public Vector3 Rest;                       // rest pose position (model space)
    }

    private sealed class SkinCloud {
        public readonly List<string> BoneNames = new();
        public readonly Dictionary<string, (Vector3 At, Quaternion Turn, Vector3 Scale)> Rest = new();   // every skeleton bone
        public readonly List<SkinVertex> Vertices = new();
        // the skin in small patches, each following one bone: where its middle is against that bone (the bone's own
        // space, rest pose) and how far from it its furthest point is - to tell which of the skin is near the mouse
        // without working every point of it out
        public (int Bone, Vector3 Local, float Radius)[]? Patches;
        public int[][] PatchPoints = Array.Empty<int[]>();   // (each patch's skin points: into Vertices)
        public int[] LoosePoints = Array.Empty<int>();       // (the points in no patch: always looked at)
        public int[][] BonePatches = Array.Empty<int[]>();   // (per bone: its patches - none: empty)
        public (Vector3 Local, float Radius)[] BoneBalls = Array.Empty<(Vector3, float)>();   // (per bone: a ball all its patches' skin is in, the bone's own space)
        public readonly Dictionary<string, string> Parents = new();   // bone -> its parent (for the race reshaping)
        public ushort Race;                                             // the skeleton's race code (1801 = Viera woman...)
        public string RaceFrom = string.Empty;
        // the character's own hands: each hand / finger skin point in its bone's own space (rest pose), by side
        public readonly List<HandPoint>[] Hand = { new(), new() };
        public string Note = string.Empty;
        public bool Done;
        public string Signature = string.Empty;   // race + model files it was read from (changes: read again)
        public long CheckedAt;                    // when that was last compared (ms)
        public float[] ChainLength = Array.Empty<float>();   // penis chains' rest lengths
        public readonly float[] PalmDepth = { -1, -1 };
        // bone update: each skin bone's rest-to-now transform, cached for the frame
        public int[] FrameStamp = Array.Empty<int>();
        public Matrix4x4[] FrameMats = Array.Empty<Matrix4x4>(), RestUndo = Array.Empty<Matrix4x4>();
        public bool[] FrameOk = Array.Empty<bool>();
    }

    private readonly ConcurrentDictionary<nint, SkinCloud> skins = new();
    private RaceDeformer? raceDeformer;
    internal bool ShowSkin;
    internal string SkinNote = string.Empty;
    private const int MaxPointsPerPart = 1500;
    private static readonly HashSet<string> TorsoBones = new() {
        "j_kosi", "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_asi_a_l", "j_asi_a_r", "iv_fukubu_phys",
    };

    /// <summary>A bone whose skin a hand can rest on (the body's - not the face, hair, ears, tail or hands).</summary>
    private static bool TouchBone(string bone) {
        if(TorsoBones.Contains(bone)) return true;
        foreach(var no in NotTouch) if(bone.StartsWith(no, StringComparison.Ordinal)) return false;
        return bone.StartsWith("j_", StringComparison.Ordinal) || bone.StartsWith("iv_", StringComparison.Ordinal);
    }

    // the hands (they're the ones touching), the tail and weapons; the head is touchable (face, ears, hair)
    private static readonly string[] NotTouch = {
        "j_sippo", "j_te_", "j_oya", "j_hito", "j_naka", "j_kusu", "j_ko_",
        "iv_hito", "iv_naka", "iv_kusu", "iv_ko_", "iv_oya", "j_buki", "j_kosi_sippo",
    };

    /// <summary>A bone of the head: the face, jaw, ears, hair.</summary>
    private static bool HeadBone(string bone) =>
        bone.StartsWith("j_kao", StringComparison.Ordinal) || bone.StartsWith("j_f_", StringComparison.Ordinal) ||
        bone.StartsWith("j_ago", StringComparison.Ordinal) || bone.StartsWith("j_mimi", StringComparison.Ordinal) ||
        bone.StartsWith("j_zera", StringComparison.Ordinal) || bone.StartsWith("j_kami", StringComparison.Ordinal) ||
        bone.StartsWith("j_ex_h", StringComparison.Ordinal) || bone.StartsWith("j_ex_top", StringComparison.Ordinal);

    /// <summary>The eyes, lashes / brows, the inside of the mouth (the face model's other materials): not skin.</summary>
    private static bool IsEyesOrMouth(string material) {
        var name = System.IO.Path.GetFileName(material).ToLowerInvariant();
        return name.Contains("_iri") || name.Contains("_etc") || name.Contains("eye") || name.Contains("teeth") || name.Contains("tongue");
    }

    internal void ForgetSkins() { skins.Clear(); SkinNote = string.Empty; }

    /// <summary>The bones whose skin we want: the butt, breast and penis parts and what they carry.</summary>
    private static Dictionary<string, ZoneKind> SkinBones() {
        var bones = new Dictionary<string, ZoneKind>();
        foreach(var zone in AllZoneVariants()) {
            // (the thighs: the butt's crease, where a hand cupping it from below lands)
            if(zone.Kind is not (ZoneKind.Butt or ZoneKind.Breasts or ZoneKind.Penis or ZoneKind.Balls or ZoneKind.Thighs or ZoneKind.Ears or ZoneKind.Tail)) continue;
            bones.TryAdd(zone.Bone, zone.Kind);
            foreach(var carried in zone.Carry) bones.TryAdd(carried, zone.Kind);
            if(zone.Chains != null) foreach(var chain in zone.Chains) foreach(var link in chain) bones.TryAdd(link, zone.Kind);
        }
        return bones;
    }

    /// <summary>The race the character is drawn as (its skeleton: 1801 = Viera woman...) - what the game reshapes models
    /// to. From the drawn body itself, not the character's settings (those can say another race: Glamourer, Mare...).</summary>
    private static unsafe ushort DrawnRace(nint actor, out string from) {
        from = "settings";
        var customize = (byte*)&((GameCharacter*)actor)->DrawData.CustomizeData;
        var fromSettings = RaceDeformer.RaceCode(customize[0], customize[1], customize[4]);
        var draw = ((GameCharacter*)actor)->GameObject.DrawObject;
        if(draw == null || draw->Object.GetObjectType() != ObjectType.CharacterBase) return fromSettings;
        var characterBase = (CharacterBase*)draw;
        if(characterBase->GetModelType() != CharacterBase.ModelType.Human) return fromSettings;
        var drawn = ((Human*)characterBase)->RaceSexId;
        if(drawn < 101 || drawn > 1899) return fromSettings;
        from = drawn == fromSettings ? "skeleton" : $"skeleton; settings say {fromSettings:0000}";
        return drawn;
    }

    /// <summary>Every model file the character is drawn with (disk paths for mods, game paths otherwise).</summary>
    private static unsafe List<string> ModelFiles(nint actor) {
        var files = new List<string>();
        var draw = ((GameCharacter*)actor)->GameObject.DrawObject;
        if(draw == null || draw->Object.GetObjectType() != ObjectType.CharacterBase) return files;
        var characterBase = (CharacterBase*)draw;
        for(var i = 0; i < characterBase->SlotCount; i++) {
            var model = characterBase->Models[i];
            if(model == null || model->ModelResourceHandle == null) continue;
            var name = FixPath(model->ModelResourceHandle->ResourceHandle.FileName.ToString());
            var bar = name.LastIndexOf('|');
            if(bar >= 0) name = name[(bar + 1)..];
            if(name.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) && !files.Contains(name)) files.Add(name);
        }
        return files;
    }

    private byte[]? ReadModelBytes(string file) => Path.IsPathRooted(file) ? File.ReadAllBytes(file) : Data.GetFile(file)?.Data;

    /// <summary>A bone's rest transform (model space), from the skeleton's reference pose.</summary>
    private static unsafe (Vector3 At, Quaternion Turn, Vector3 Scale) RestTransform(hkaPose* pose, int index) {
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
        return (at, turn, scale);
    }

    /// <summary>Starts reading a character's skin (once): the skeleton's rest pose here, the models in the background.</summary>
    private unsafe void RequestSkin(nint actor) {
        if(skins.TryGetValue(actor, out var old)) {
            // outfit / race / mods changed since it was read: read it again (checked twice a second)
            var now = Environment.TickCount64;
            if(!old.Done || now - old.CheckedAt < 500) return;
            old.CheckedAt = now;
            if(Signature(actor) == old.Signature) return;
            skins.TryRemove(actor, out _);
        }
        var cloud = new SkinCloud { Signature = Signature(actor), CheckedAt = Environment.TickCount64 };
        if(!skins.TryAdd(actor, cloud)) return;
        try {
            var pose = Pose(actor, out _);
            var files = ModelFiles(actor);
            if(pose != null) {
                var bones = pose->Skeleton->Bones;
                var parents = pose->Skeleton->ParentIndices;
                for(var i = 0; i < bones.Length; i++) {
                    var name = bones[i].Name.String;
                    if(string.IsNullOrEmpty(name)) continue;
                    cloud.Rest[name] = RestTransform(pose, i);
                    if(parents[i] >= 0 && parents[i] < bones.Length && bones[parents[i]].Name.String is { } parent) cloud.Parents[name] = parent;
                }
                // (and the other skeletons' bones: the ears in the face's, the tail in its own)
                AddOtherSkeletons(actor, cloud.Rest, cloud.Parents);
                cloud.Race = DrawnRace(actor, out var raceFrom);
                cloud.RaceFrom = raceFrom;
            }
            if(pose == null || files.Count == 0) {
                cloud.Note = $"Nothing to read: {files.Count} models, skeleton {(pose == null ? "missing" : "ok")}.";
                cloud.Done = true;
                return;
            }
            // what game file each one stands in for (a mod / synced file can be named anything - a hash): its race and slot
            var gamePaths = new Dictionary<string, string>();
            var objectIndex = ((GameCharacter*)actor)->GameObject.ObjectIndex;
            foreach(var file in files) if(Path.IsPathRooted(file)) gamePaths[file] = GamePathOf(file, objectIndex);
            Task.Run(() => LoadSkin(cloud, files, gamePaths));
        } catch(Exception ex) {
            Log.Warning(ex, "Couldn't start reading the skin.");
            cloud.Note = "Couldn't start reading the skin.";
            cloud.Done = true;
        }
    }

    /// <summary>The game path a replaced file stands in for (asked of Penumbra); empty if it doesn't say.</summary>
    private static string GamePathOf(string file, int objectIndex) {
        foreach(var label in new[] { "Penumbra.ReverseResolveGameObjectPath", "Penumbra.ReverseResolveGameObjectPath.V5" }) {
            try {
                var paths = Interface.GetIpcSubscriber<string, int, string[]>(label).InvokeFunc(file, objectIndex);
                foreach(var path in paths)
                    if(path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)) return path;
                if(paths.Length > 0) return paths[0];
                return string.Empty;
            } catch {
                // (that name not there: the other)
            }
        }
        return string.Empty;
    }

    private void LoadSkin(SkinCloud cloud, List<string> files, Dictionary<string, string> gamePaths) {
        // a file's name for its race / slot: the game path it stands in for, if known
        string Known(string file) => gamePaths.TryGetValue(file, out var game) && !string.IsNullOrEmpty(game) ? game : file;
        var parts = SkinBones();
        var report = new List<string>();
        // per part: each file's vertices for it (only the file with the most is kept - the body, not a piercing)
        var found = new Dictionary<ZoneKind, Dictionary<string, List<SkinVertex>>>();   // by part: each mesh's points
        var groupNames = new Dictionary<string, string>();
        var handFound = new[] { new Dictionary<string, List<HandPoint>>(), new Dictionary<string, List<HandPoint>>() };
        var handBones = new Dictionary<string, int>();
        for(var side = 0; side < 2; side++) {
            var sn = side == 0 ? "l" : "r";
            handBones[$"j_te_{sn}"] = side;
            foreach(var f in new[] { "hito", "naka", "kusu", "ko" }) { handBones[$"j_{f}_a_{sn}"] = side; handBones[$"j_{f}_b_{sn}"] = side; handBones[$"iv_{f}_c_{sn}"] = side; }
            handBones[$"j_oya_a_{sn}"] = side; handBones[$"j_oya_b_{sn}"] = side;
        }
        var boneSlot = new Dictionary<string, int>();
        int Slot(string bone) {
            if(boneSlot.TryGetValue(bone, out var slot)) return slot;
            boneSlot[bone] = cloud.BoneNames.Count;
            cloud.BoneNames.Add(bone);
            return cloud.BoneNames.Count - 1;
        }
        try {
            // the race reshaping (once)
            if(raceDeformer == null) {
                try {
                    var pbd = Data.GetFile("chara/xls/boneDeformer/human.pbd")?.Data;
                    if(pbd != null) raceDeformer = new RaceDeformer(pbd);
                } catch(Exception ex) { Log.Warning(ex, "[skin] couldn't read the race deformer"); }
            }
            // a renamed mod file doesn't say its race: assume the one most of the other models are made for
            // (other than the character's own - e.g. Midlander-woman bodies worn by every race)
            var votes = new Dictionary<ushort, int>();
            foreach(var file in files) {
                var race = RaceDeformer.RaceOf(Known(file));
                if(race != 0 && race != cloud.Race) votes[race] = votes.GetValueOrDefault(race) + 1;
            }
            ushort guessRace = cloud.Race;
            var bestVotes = 0;
            foreach(var (race, n) in votes) if(n > bestVotes) { bestVotes = n; guessRace = race; }
            foreach(var file in files) {
                var shortName = Path.GetFileName(file);
                if(Known(file) != file) shortName += $" (as {Path.GetFileName(Known(file))})";
                var named = RaceDeformer.RaceOf(Known(file));
                var modelRace = named != 0 ? named : guessRace;
                var reshape = raceDeformer?.For(cloud.Race, modelRace);
                var reshapeCache = new Dictionary<string, RaceDeformer.Affine>();
                RaceDeformer.Affine ReshapeFor(string bone) {
                    if(reshapeCache.TryGetValue(bone, out var m)) return m;
                    // a bone the reshaping doesn't list uses its nearest parent's
                    string? at = bone;
                    var guard = 0;
                    m = RaceDeformer.Affine.Identity;
                    while(at != null && guard++ < 64) {
                        if(reshape!.TryGetValue(at, out var found)) { m = found; break; }
                        at = cloud.Parents.TryGetValue(at, out var up) ? up : null;
                    }
                    return reshapeCache[bone] = m;
                }
                MdlReader mdl;
                try {
                    var bytes = ReadModelBytes(file);
                    if(bytes == null) { report.Add($"{shortName}: not found ({file})"); continue; }
                    mdl = MdlReader.Read(bytes);
                } catch(Exception ex) {
                    report.Add($"{shortName}: unreadable ({ex.GetType().Name}: {file})");
                    Log.Warning($"[skin] couldn't read {file}: {ex}");
                    continue;
                }
                int vertices = 0, handCount = 0;
                // which slot it is: rings, bracelets, earrings... are worn on the body, they aren't its skin;
                // the hands' skin is in the gloves / hands model (or a body model)
                var slot = SlotOf(Path.GetFileName(Known(file)));
                var handModel = slot is "glv" or "top" or "body";
                var counts = new Dictionary<ZoneKind, int>();
                // (hair: only the hair on the head - to rest a hand on it; eyes, lashes, the inside of the mouth: not skin)
                var skinMeshes = mdl.Meshes.FindAll(m => !IsEyesOrMouth(m.Material));
                for(var meshNo = 0; meshNo < skinMeshes.Count; meshNo++) {
                    var mesh = skinMeshes[meshNo];
                    // each mesh on its own (a model can hold the body and an accessory - a chain, a piercing - side by side)
                    var group = $"{file}#{meshNo}";
                    groupNames[group] = $"{Path.GetFileName(file)} mesh {meshNo}{(mesh.Material.Length > 0 ? $" ({Path.GetFileName(mesh.Material)})" : string.Empty)}";
                    var nails = IsNailMaterial(mesh.Material);
                    var hairMesh = IsHairMaterial(mesh.Material);
                    foreach(var (p, normal, slots, weights) in mesh.Vertices) {
                        vertices++;
                        var n = Math.Min(slots.Length, weights.Length);
                        // the hands: a point that mostly follows one hand / finger bone, kept in that bone's own space
                        var top = -1;
                        for(var k = 0; k < n; k++) if(slots[k] < mesh.Bones.Length && (top < 0 || weights[k] > weights[top])) top = k;
                        if(handModel && top >= 0 && weights[top] >= 0.5f && handBones.TryGetValue(mesh.Bones[slots[top]], out var handSide) &&
                            cloud.Rest.ContainsKey(mesh.Bones[slots[top]])) {
                            // (nails aren't the finger: a long nail would stop the finger short of the skin)
                            if(nails) continue;
                            var hp = HandPointOf(cloud, mesh.Bones, slots, weights, n, mesh.Bones[slots[top]], p, reshape != null ? ReshapeFor : null);
                            if(hp == null || PastFingertip(cloud, hp)) continue;
                            if(!handFound[handSide].TryGetValue(file, out var handList)) handFound[handSide][file] = handList = new();
                            handList.Add(hp);
                            handCount++;
                            continue;
                        }
                        // hair: only on the head, as skin to rest a hand on (pubic hair, fur: nothing)
                        if(hairMesh && (top < 0 || weights[top] < 0.5f || !HeadBone(mesh.Bones[slots[top]]))) continue;
                        // how much this vertex follows each part: its weights on that part's bones
                        ZoneKind? kind = null;
                        var partBone = string.Empty;
                        float best = 0, sum = 0;
                        for(var k = 0; k < n; k++) {
                            if(weights[k] <= 0 || slots[k] >= mesh.Bones.Length) continue;
                            sum += weights[k];
                            if(parts.TryGetValue(mesh.Bones[slots[k]], out var partKind) && weights[k] > best) { best = weights[k]; kind = partKind; partBone = mesh.Bones[slots[k]]; }
                        }
                        // ears / the tail: only what mostly follows them (not the head's or the hips' skin next to them)
                        if(kind is ZoneKind.Ears or ZoneKind.Tail && sum > 0 && best / sum < 0.4f) { kind = null; best = 0; }
                        // the torso (waist, belly, hips, chest): for the arms to stay out of
                        if(kind == null || best < 0.05f) {
                            // the torso (for the arms to stay out of) and the rest of the body's skin (arms, legs, neck...):
                            // by its weights on those bones together (at a joint a point is split between two of them)
                            float torsoWeight = 0, touchWeight = 0, topTouch = 0;
                            var touchBone = string.Empty;
                            for(var k = 0; k < n; k++) {
                                if(weights[k] <= 0 || slots[k] >= mesh.Bones.Length) continue;
                                var bone = mesh.Bones[slots[k]];
                                if(TorsoBones.Contains(bone)) torsoWeight += weights[k];
                                if(TouchBone(bone)) {
                                    touchWeight += weights[k];
                                    if(weights[k] > topTouch) { topTouch = weights[k]; touchBone = bone; }
                                }
                            }
                            if(sum > 0 && torsoWeight / sum >= 0.5f) { kind = ZoneKind.Body; best = 1; }
                            else if(sum > 0 && touchWeight / sum >= 0.5f) { kind = ZoneKind.Skin; best = 1; partBone = touchBone; }
                        }
                        if(kind == null || best < 0.05f || sum <= 0) continue;
                        // keep every bone it's weighted to (the game blends them all)
                        var used = new List<int>();
                        var ws = new List<float>();
                        for(var k = 0; k < n; k++) {
                            if(weights[k] <= 0 || slots[k] >= mesh.Bones.Length) continue;
                            var bone = mesh.Bones[slots[k]];
                            if(!cloud.Rest.ContainsKey(bone)) continue;
                            used.Add(Slot(bone));
                            ws.Add(weights[k]);
                        }
                        if(used.Count == 0) continue;
                        var total = 0f;
                        foreach(var w in ws) total += w;
                        for(var k = 0; k < ws.Count; k++) ws[k] /= total;
                        // made for another race: reshaped onto this skeleton first, per bone by its weights (as the game does)
                        var pos = p;
                        var facing = normal;
                        if(reshape != null) {
                            pos = Vector3.Zero;
                            facing = Vector3.Zero;
                            for(var k = 0; k < used.Count; k++) {
                                var m = ReshapeFor(cloud.BoneNames[used[k]]);
                                pos += m.Apply(p) * ws[k];
                                facing += (m.Apply(normal) - m.Apply(Vector3.Zero)) * ws[k];
                            }
                            facing = facing.LengthSquared() > 1e-8f ? Vector3.Normalize(facing) : Vector3.Zero;
                        }
                        if(!found.TryGetValue(kind.Value, out var byFile)) found[kind.Value] = byFile = new();
                        if(!byFile.TryGetValue(group, out var list)) byFile[group] = list = new();
                        // (skin to rest a hand on: which touch zone it's in - by the bone it follows most)
                        var area = kind is ZoneKind.Body or ZoneKind.Skin && top >= 0
                            ? AreaOf(mesh.Bones[slots[top]], facing.LengthSquared() > 1e-8f ? facing : normal, hairMesh) : TouchArea.None;
                        list.Add(new SkinVertex { Rest = pos, RestNormal = facing, Bones = used.ToArray(), Weights = ws.ToArray(), Kind = kind.Value, PartBone = partBone, Area = area });
                        counts[kind.Value] = counts.GetValueOrDefault(kind.Value) + 1;
                    }
                }
                var parts2 = new List<string>();
                foreach(var (k, c) in counts) parts2.Add($"{k} {c}");
                if(handCount > 0) parts2.Add($"Hands {handCount}");
                report.Add($"{shortName} (v{mdl.Version & 0xFF}, race {modelRace:0000}{(named == 0 ? " (guessed)" : string.Empty)}{(reshape != null ? $" -> {cloud.Race:0000}" : string.Empty)}): {mdl.Meshes.Count} meshes, {vertices} verts{(parts2.Count > 0 ? ", " + string.Join(", ", parts2) : string.Empty)}");
                Log.Information($"[skin] {file}: {report[^1]}");
            }
            var kept = new List<string>();
            for(var side = 0; side < 2; side++) {
                string? bestFile = null;
                foreach(var (file, list) in handFound[side]) if(bestFile == null || list.Count > handFound[side][bestFile].Count) bestFile = file;
                if(bestFile == null) continue;
                var chosen = handFound[side][bestFile];
                // only a real hand: plenty of points, on the palm and on at least three fingers (a cuff or a bit of
                // sleeve weighted to the wrist isn't one)
                var fingersCovered = new HashSet<string>();
                var onPalm = 0;
                foreach(var hp in chosen) {
                    if(hp.Top.StartsWith("j_te_", StringComparison.Ordinal)) onPalm++;
                    else fingersCovered.Add(hp.Top.Split('_')[1]);
                }
                var sideName = side == 0 ? "left" : "right";
                // (gloves are low on points: fewer will do there)
                var glove = SlotOf(Path.GetFileName(Known(bestFile))) == "glv";
                if(chosen.Count < (glove ? 80 : 300) || onPalm < (glove ? 10 : 40) || fingersCovered.Count < 3) {
                    kept.Add($"no {sideName} hand (best: {Path.GetFileName(bestFile)}, {chosen.Count} pts, {onPalm} on the palm, {fingersCovered.Count} fingers - not a hand)");
                    continue;
                }
                var step = Math.Max(1f, chosen.Count / 600f);
                for(var f = 0f; f < chosen.Count; f += step) cloud.Hand[side].Add(chosen[(int)f]);
                kept.Add($"{sideName} hand from {Path.GetFileName(bestFile)}");
            }
            // the thighs come from one model (the one covering them most - stockings, say); what the others have of them
            // is still skin to rest a hand on
            if(found.TryGetValue(ZoneKind.Thighs, out var thighFiles) && thighFiles.Count > 1) {
                string? thighBest = null;
                var thighCover = new Dictionary<string, int>();
                foreach(var (file, list) in thighFiles) { thighCover[file] = Coverage(list); if(thighBest == null || thighCover[file] > thighCover[thighBest]) thighBest = file; }
                if(!found.TryGetValue(ZoneKind.Skin, out var skinFiles)) found[ZoneKind.Skin] = skinFiles = new();
                foreach(var (file, list) in thighFiles) {
                    if(file == thighBest) continue;
                    var moved = new List<SkinVertex>();
                    foreach(var v in list) { v.Kind = ZoneKind.Skin; moved.Add(v); }
                    skinFiles[file + "#thighs"] = moved;
                    groupNames[file + "#thighs"] = groupNames.GetValueOrDefault(file, file) + " (thighs)";
                }
                foreach(var file in new List<string>(thighFiles.Keys)) if(file != thighBest) thighFiles.Remove(file);
            }
            foreach(var (kind, byFile) in found) {
                // the model that covers the most of that part (by area: a detailed chain / piercing has lots of points
                // but covers little - the body covers it all)
                var cover = new Dictionary<string, int>();
                foreach(var (file, list) in byFile) cover[file] = Coverage(list);
                string? bestFile = null;
                foreach(var file in byFile.Keys) if(bestFile == null || cover[file] > cover[bestFile]) bestFile = file;
                var chosen = byFile[bestFile!];
                // the penis can be split over several models (shaft, head, skin...): all of them covering a real piece;
                // the rest of the body's skin is over several (arms in the top / gloves, legs in the trousers...): all of
                // those covering more than a hand's area
                if(kind is ZoneKind.Penis or ZoneKind.Skin or ZoneKind.Body) {
                    var merged = new List<SkinVertex>(chosen);
                    var from = new List<string> { groupNames.GetValueOrDefault(bestFile!, bestFile!) };
                    foreach(var (file, list) in byFile)
                        if(file != bestFile && (kind == ZoneKind.Penis ? cover[file] >= cover[bestFile!] / 4 : cover[file] >= 40)) {
                            merged.AddRange(list);
                            from.Add(groupNames.GetValueOrDefault(file, file));
                        }
                    chosen = merged;
                    bestFile = string.Join(" + ", from);
                }
                // thin out (drawing / searching every vertex isn't needed); the body's skin evenly by area (one point per
                // small cube - a dense mesh in one place mustn't leave another bare)
                if(kind is ZoneKind.Skin or ZoneKind.Body) {
                    var taken = new HashSet<(int, int, int)>();
                    const float cube = 0.012f;
                    foreach(var v in chosen)
                        if(taken.Add(((int)MathF.Floor(v.Rest.X / cube), (int)MathF.Floor(v.Rest.Y / cube), (int)MathF.Floor(v.Rest.Z / cube))))
                            cloud.Vertices.Add(v);
                } else {
                    var step = Math.Max(1f, (float)chosen.Count / MaxPointsPerPart);
                    for(var f = 0f; f < chosen.Count; f += step) cloud.Vertices.Add(chosen[(int)f]);
                }
                kept.Add($"{kind} from {(kind is ZoneKind.Penis or ZoneKind.Skin or ZoneKind.Body ? bestFile : groupNames.GetValueOrDefault(bestFile!, bestFile!))}");
            }
            MeasureAlongShaft(cloud);
            for(var i = 0; i < cloud.Vertices.Count; i++) cloud.Vertices[i].Index = i;
            cloud.Note = $"Drawn as race {cloud.Race:0000} ({cloud.RaceFrom}).\nUsing: {(kept.Count > 0 ? string.Join(", ", kept) : "nothing")}.\n" + string.Join("\n", report);
        } catch(Exception ex) {
            Log.Warning(ex, "Reading the skin failed.");
            cloud.Note = $"Reading the skin failed: {ex.Message}\n" + string.Join("\n", report);
        } finally {
            cloud.Done = true;
        }
    }

    /// <summary>A bone's current transform (model space), as posed now (springs included).</summary>
    private unsafe bool CurrentTransform(nint actor, Body body, string name, out Vector3 at, out Quaternion turn, out Vector3 scale) {
        at = default; turn = Quaternion.Identity; scale = Vector3.One;
        var pose = Pose(actor, out _);
        if(pose == null) return false;
        var index = BoneIndex(body, pose, name);
        // (not in the body's skeleton: the ears' / tail's, in the others)
        if(index < 0 && (!CachedAnyBone(actor, name, out pose, out index) || pose == null)) return false;
        // (just read - not "synced": asking the game to sync the skeleton here, from the UI, can change what the
        // bone update and Customize+ see next)
        if(!PeekModel(pose, index, out var t)) return false;
        at = ToVector(t.Translation);
        turn = new Quaternion(t.Rotation.X, t.Rotation.Y, t.Rotation.Z, t.Rotation.W);
        scale = ToVector(t.Scale);
        return float.IsFinite(at.X) && float.IsFinite(turn.W);
    }

    /// <summary>Where a character's skin points are now (model space): each moved by all its bones, by their weights -
    /// the way the game skins the mesh.</summary>
    private bool SkinNow(nint actor, SkinCloud cloud, List<(Vector3 Model, Vector3 Normal, ZoneKind Kind)> output, ZoneKind? only = null, ZoneKind? also = null,
        List<SkinVertex>? which = null, Func<SkinVertex, bool>? keep = null) {
        output.Clear();
        which?.Clear();
        var body = BodyFor(actor);
        var count = cloud.BoneNames.Count;
        var ok = new bool[count];
        var curAt = new Vector3[count];
        var curTurn = new Quaternion[count];
        var grow = new Vector3[count];
        var restAt = new Vector3[count];
        var restUndo = new Quaternion[count];
        var spin = new Quaternion[count];
        for(var b = 0; b < count; b++) {
            var name = cloud.BoneNames[b];
            if(!cloud.Rest.TryGetValue(name, out var rest) || !CurrentTransform(actor, body, name, out var at, out var turn, out var scale)) continue;
            ok[b] = true;
            curAt[b] = at; curTurn[b] = turn;
            grow[b] = new Vector3(scale.X / MathF.Max(rest.Scale.X, 1e-4f), scale.Y / MathF.Max(rest.Scale.Y, 1e-4f), scale.Z / MathF.Max(rest.Scale.Z, 1e-4f));
            restAt[b] = rest.At; restUndo[b] = Quaternion.Inverse(rest.Turn);
            spin[b] = Quaternion.Normalize(turn * restUndo[b]);
        }
        foreach(var v in cloud.Vertices) {
            if(only != null && v.Kind != only && v.Kind != also) continue;
            if(keep != null && !keep(v)) continue;
            var sum = Vector3.Zero;
            var facing = Vector3.Zero;
            var total = 0f;
            for(var k = 0; k < v.Bones.Length; k++) {
                var b = v.Bones[k];
                if(!ok[b]) continue;
                // rest pose -> that bone's own space -> where the bone is now
                var local = Vector3.Transform(v.Rest - restAt[b], restUndo[b]);
                sum += (curAt[b] + Vector3.Transform(local * grow[b], curTurn[b])) * v.Weights[k];
                facing += Vector3.Transform(v.RestNormal, spin[b]) * v.Weights[k];
                total += v.Weights[k];
            }
            if(total <= 0.01f) continue;
            output.Add((sum / total, facing.LengthSquared() > 1e-8f ? Vector3.Normalize(facing) : Vector3.Zero, v.Kind));
            which?.Add(v);
        }
        return output.Count > 0;
    }

    private readonly List<(Vector3 Model, Vector3 Normal, ZoneKind Kind)> skinScratch = new();

    /// <summary>Test view: the skin points round where your hands hold and where the mouse points, as dots over the game
    /// (only there - all of them, every frame, was a big slowdown).</summary>
    private unsafe void DrawSkin() {
        if(!ShowSkin) return;
        var self = SelfActor();
        if(self == null) return;
        var draw = ImGui.GetForegroundDrawList();
        uint butt = ImGui.GetColorU32(new Vector4(1f, 0.45f, 0.75f, 0.9f)), breasts = ImGui.GetColorU32(new Vector4(0.4f, 0.9f, 1f, 0.9f));
        uint penis = ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.3f, 0.9f)), thighs = ImGui.GetColorU32(new Vector4(0.5f, 1f, 0.5f, 0.6f));
        uint torso = ImGui.GetColorU32(new Vector4(0.8f, 0.8f, 0.8f, 0.35f));
        uint loose = ImGui.GetColorU32(new Vector4(1f, 0.6f, 0.2f, 0.9f));   // ears, tail
        // your hands that hold something (white): where the bone update left their skin (already worked out there)
        var white = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.85f));
        for(var side = 0; side < 2; side++)
            if(handDebug[side] is { Valid: true, DrawnHand: { } drawnHand })
                foreach(var world in drawnHand) if(GameGui.WorldToScreen(world, out var held)) draw.AddCircleFilled(held, 1.4f, white);
        // where to show the skin: round each hand's spot, and round the spot under the mouse - that part's skin
        var focus = new List<(nint Actor, ZoneKind Kind, Vector3 World)>();
        foreach(var hold in hands)
            if(hold is { Releasing: false } && ZoneDef.All[hold.Zone].Kind != ZoneKind.Hand) focus.Add((hold.Actor, ZoneDef.All[hold.Zone].Kind, hold.SurfaceWorld));
        if(lastPick is { } pick && (DateTime.UtcNow - lastPickAt).TotalSeconds < 0.3 && skins.TryGetValue(pick.Actor, out var pickCloud) && pickCloud.Done &&
            pick.Vertex >= 0 && pick.Vertex < pickCloud.Vertices.Count) {
            var pickPose = Pose(pick.Actor, out _);
            if(pickPose != null && Root(pick.Actor, out var pickRoot, out var pickTurn, out var pickScale) &&
                SkinPointNow(BodyFor(pick.Actor), pickPose, pickCloud, pickCloud.Vertices[pick.Vertex], out var pickAt, out _))
                focus.Add((pick.Actor, pick.Kind, pickRoot + Vector3.Transform(pickAt * pickScale, pickTurn)));
        }
        var actors = new List<nint> { self.Address };
        foreach(var f in focus) if(!actors.Contains(f.Actor)) actors.Add(f.Actor);
        foreach(var actor in actors) {
            RequestSkin(actor);
            if(!skins.TryGetValue(actor, out var cloud)) continue;
            var note = cloud.Done ? cloud.Note : "Reading the models...";
            if(actor == self.Address) SkinNote = note;
            else SkinNote += $"\n\nThe character in your hand:\n{note}";
            if(!cloud.Done || !Root(actor, out var rootAt, out var rootTurn, out var rootScale)) continue;
            // this one's spots, in its model space
            var spots = new List<(ZoneKind Kind, Vector3 Model)>();
            var undo = Quaternion.Inverse(rootTurn);
            var size = MathF.Max(rootScale.Y, 0.01f);
            foreach(var f in focus) if(f.Actor == actor) spots.Add((f.Kind, Vector3.Transform(f.World - rootAt, undo) / size));
            if(spots.Count == 0) continue;
            const float Show = 0.25f, RestNear = 0.8f;   // shown this near a spot (as posed now); a first sift by the rest pose (anywhere-on-the-body only)
            bool Keep(SkinVertex v) {
                foreach(var (kind, model) in spots) {
                    if(kind == ZoneKind.Skin || kind == ZoneKind.Body) { if(ZoneDef.Touchable(v.Kind) && Vector3.DistanceSquared(v.Rest, model) < RestNear * RestNear) return true; }
                    else if(v.Kind == kind || (kind == ZoneKind.Butt && v.Kind == ZoneKind.Thighs)) return true;
                }
                return false;
            }
            if(!SkinNow(actor, cloud, skinScratch, keep: Keep)) continue;
            foreach(var (model, _, kind) in skinScratch) {
                var near = false;
                foreach(var spot in spots) if(Vector3.DistanceSquared(model, spot.Model) < Show * Show) { near = true; break; }
                if(!near) continue;
                var world = rootAt + Vector3.Transform(model * rootScale, rootTurn);
                if(GameGui.WorldToScreen(world, out var screen))
                    draw.AddCircleFilled(screen, kind is ZoneKind.Body or ZoneKind.Skin ? 1f : 1.6f, kind switch { ZoneKind.Butt => butt, ZoneKind.Breasts => breasts, ZoneKind.Thighs => thighs, ZoneKind.Body or ZoneKind.Skin => torso, ZoneKind.Ears or ZoneKind.Tail => loose, _ => penis });
            }
        }
    }

    // ---------------------------------------------------------------- contact: the held part's skin, for the hand

    private readonly List<Vector3> contactAt = new(), contactNormal = new();
    private bool contactOn;

    /// <summary>Whether a character's skin for that part has been read (the hand can snap to it).</summary>
    private bool SkinReady(nint actor, ZoneKind kind) {
        if(!skins.TryGetValue(actor, out var cloud) || !cloud.Done) return false;
        foreach(var v in cloud.Vertices) if(v.Kind == kind) return true;
        return false;
    }

    /// <summary>The skin nearest a point: that spot and its facing (averaged over the few nearest, so it's smooth).</summary>
    // the skin round the hand sorted into boxes (as big as the distance past which a point counts as plainly off the
    // skin anyway): the nearest skin to a point is looked for in its box and the ones next to it - a few dozen points,
    // not all of them (asked ~20 times per finger per point, every frame: all of them was most of the plugin's time)
    private readonly Dictionary<long, List<int>> contactGrid = new();
    private readonly List<List<int>> contactGridPool = new();
    private int contactVersion, contactGridVersion = -1;

    private static long GridKey(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);
    private static int Cell(float v) => (int)MathF.Floor(v / SkinTrust);

    private void BuildContactGrid() {
        foreach(var list in contactGrid.Values) { list.Clear(); contactGridPool.Add(list); }
        contactGrid.Clear();
        for(var i = 0; i < contactAt.Count; i++) {
            var at = contactAt[i];
            var key = GridKey(Cell(at.X), Cell(at.Y), Cell(at.Z));
            if(!contactGrid.TryGetValue(key, out var list)) {
                if(contactGridPool.Count > 0) { list = contactGridPool[^1]; contactGridPool.RemoveAt(contactGridPool.Count - 1); }
                else list = new List<int>();
                contactGrid[key] = list;
            }
            list.Add(i);
        }
        contactGridVersion = contactVersion;
    }

    private (Vector3 Point, Vector3 Normal) NearestSkin(Vector3 p) {
        const int K = 5;
        Span<int> best = stackalloc int[K];
        Span<float> bestD = stackalloc float[K];
        for(var k = 0; k < K; k++) { best[k] = -1; bestD[k] = float.MaxValue; }
        if(contactGridVersion != contactVersion) BuildContactGrid();
        int cx = Cell(p.X), cy = Cell(p.Y), cz = Cell(p.Z);
        for(var dx = -1; dx <= 1; dx++)
        for(var dy = -1; dy <= 1; dy++)
        for(var dz = -1; dz <= 1; dz++) {
            if(!contactGrid.TryGetValue(GridKey(cx + dx, cy + dy, cz + dz), out var list)) continue;
            foreach(var i in list) {
                var d = Vector3.DistanceSquared(p, contactAt[i]);
                if(d >= bestD[K - 1]) continue;
                var slot = K - 1;
                while(slot > 0 && bestD[slot - 1] > d) { bestD[slot] = bestD[slot - 1]; best[slot] = best[slot - 1]; slot--; }
                bestD[slot] = d; best[slot] = i;
            }
        }
        // (no skin within a box of it: plainly off the skin - as far as a box, at least)
        if(best[0] < 0) return (p - new Vector3(0, 0, SkinTrust * 1.5f), Vector3.UnitZ);
        var point = Vector3.Zero;
        var normal = Vector3.Zero;
        var n = 0;
        for(var k = 0; k < K && best[k] >= 0; k++) { point += contactAt[best[k]]; normal += contactNormal[best[k]]; n++; }
        return (point / n, normal.LengthSquared() > 1e-8f ? Vector3.Normalize(normal) : contactNormal[best[0]]);
    }

    /// <summary>How far a point is outside the skin (negative: inside it).</summary>
    private float SkinGap(Vector3 p) {
        var (at, normal) = NearestSkin(p);
        var off = p - at;
        // far from all the skin we know (past the patch round the hand): plainly outside - the facing of the patch's
        // edge says nothing about a point that far
        if(off.LengthSquared() > SkinTrust * SkinTrust) return off.Length();
        return Vector3.Dot(off, normal);
    }

    private const float SkinTrust = 0.04f;

    // ---------------------------------------------------------------- your own hand's skin, as posed right now


    /// <summary>Your hand's skin points as the hand is posed right now (mid-posing, from the pose we're writing),
    /// only those on the given bones (null: all). Model space.</summary>
    private unsafe int HandSkin(Body body, hkaPose* pose, nint self, int side, HashSet<int>? onBones, List<Vector3> output) {
        output.Clear();
        if(!skins.TryGetValue(self, out var cloud) || !cloud.Done) return 0;
        foreach(var hp in cloud.Hand[side]) {
            if(onBones != null && !onBones.Contains(BoneIndex(body, pose, hp.Top))) continue;
            if(HandPointNow(body, pose, hp, out var at, out _)) output.Add(at);
        }
        return output.Count;
    }

    /// <summary>As HandSkin - and which bone each point hangs off (its top one), into <paramref name="bones"/>.</summary>
    private unsafe void HandSkinOn(Body body, hkaPose* pose, nint self, int side, HashSet<int> onBones, List<Vector3> output, List<int> bones) {
        output.Clear();
        bones.Clear();
        if(!skins.TryGetValue(self, out var cloud) || !cloud.Done) return;
        foreach(var hp in cloud.Hand[side]) {
            var top = BoneIndex(body, pose, hp.Top);
            if(!onBones.Contains(top)) continue;
            if(!HandPointNow(body, pose, hp, out var at, out _)) continue;
            output.Add(at);
            bones.Add(top);
        }
    }
    private readonly List<int> fingerSkinBones = new();

    private bool HasHandSkin(nint self, int side) => skins.TryGetValue(self, out var cloud) && cloud.Done && cloud.Hand[side].Count > 20;

    /// <summary>Every zone, with the soft-bone belly / thigh variants.</summary>
    private static IEnumerable<ZoneDef> AllZoneVariants() {
        foreach(var zone in ZoneDef.All) yield return zone;
        foreach(var zone in ZoneDef.SoftThighs) yield return zone;
    }

    /// <summary>The penis's real cross-section at a point along it (from the skin near the hand): the ring of skin
    /// points within <paramref name="band"/> of it, their middle and how far they sit from it.</summary>
    private bool ShaftRing(Vector3 at, Vector3 along, float band, out Vector3 centre, out float radius) {
        centre = at; radius = 0;
        var offsets = new List<Vector3>();
        foreach(var q in contactAt) {
            var off = q - at;
            var axial = Vector3.Dot(off, along);
            if(MathF.Abs(axial) > band) continue;
            offsets.Add(off - along * axial);
        }
        if(offsets.Count < 8) return false;
        var mean = Vector3.Zero;
        foreach(var o in offsets) mean += o;
        mean /= offsets.Count;
        var radii = new List<float>(offsets.Count);
        foreach(var o in offsets) radii.Add((o - mean).Length());
        radii.Sort();
        radius = radii[radii.Count / 2];
        centre = at + mean;
        return radius > 0.002f;
    }

    private static readonly System.Text.RegularExpressions.Regex SlotInName = new(@"_([a-z]{3})(?:_[^.]*)?\.mdl$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>The equipment slot a model file is for, from its name (c0201e0436_glv.mdl: "glv"); "body" for a body
    /// model (c0201b0001_top.mdl); empty if the name doesn't say (renamed mod files: treated as body).</summary>
    private static string SlotOf(string fileName) {
        var m = SlotInName.Match(fileName);
        if(!m.Success) return "body";
        var slot = m.Groups[1].Value.ToLowerInvariant();
        // c....b....: the body itself (its _top / _glv / _dwn / _sho are skin, not clothes)
        if(System.Text.RegularExpressions.Regex.IsMatch(fileName, @"c\d{4}b\d{4}", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return slot is "glv" ? "glv" : "body";
        return slot;
    }

    /// <summary>What a character is drawn with: race + model files (the models change with outfits, race, mods).</summary>
    private static unsafe string Signature(nint actor) {
        try {
            return $"{DrawnRace(actor, out _)}|{string.Join("|", ModelFiles(actor))}";
        } catch {
            return string.Empty;
        }
    }

    /// <summary>Each penis skin point: how far along its chain it is (rest pose) - so the shaft's cross-section
    /// anywhere along it is just the points that far along.</summary>
    private static void MeasureAlongShaft(SkinCloud cloud) {
        var zone = Array.Find(ZoneDef.All, z => z.Kind == ZoneKind.Penis);
        if(zone?.Chains == null) return;
        var chains = zone.Chains;
        cloud.ChainLength = new float[chains.Length];
        var rest = new List<Vector3>[chains.Length];
        for(var c = 0; c < chains.Length; c++) {
            rest[c] = new List<Vector3>();
            foreach(var name in chains[c]) {
                if(!cloud.Rest.TryGetValue(name, out var r)) break;
                rest[c].Add(r.At);
            }
            for(var i = 1; i < rest[c].Count; i++) cloud.ChainLength[c] += Vector3.Distance(rest[c][i - 1], rest[c][i]);
        }
        foreach(var v in cloud.Vertices) {
            if(v.Kind != ZoneKind.Penis) continue;
            // its chain: the one its strongest shaft bone is in
            var chain = -1;
            var best = 0f;
            for(var k = 0; k < v.Bones.Length; k++) {
                var name = cloud.BoneNames[v.Bones[k]];
                for(var c = 0; c < chains.Length; c++)
                    if(Array.IndexOf(chains[c], name) >= 0 && v.Weights[k] > best) { best = v.Weights[k]; chain = c; }
            }
            if(chain < 0 || rest[chain].Count < 2 || cloud.ChainLength[chain] <= 0) continue;
            // the nearest spot on the chain's line (before the base / past the last joint: on along the end pieces)
            var points = rest[chain];
            float bestDistance = float.MaxValue, along = 0, done = 0;
            for(var i = 1; i < points.Count; i++) {
                var piece = points[i] - points[i - 1];
                var length = piece.Length();
                if(length < 1e-6f) continue;
                var s = Vector3.Dot(v.Rest - points[i - 1], piece) / (length * length);
                if(i > 1) s = MathF.Max(s, 0);
                if(i < points.Count - 1) s = MathF.Min(s, 1);
                var distance = Vector3.Distance(v.Rest, points[i - 1] + piece * s);
                if(distance < bestDistance) { bestDistance = distance; along = done + s * length; }
                done += length;
            }
            v.Chain = chain;
            v.T = along / cloud.ChainLength[chain];
        }
    }

    // Windows-1252's characters 0x80..0x9F (the rest map to themselves)
    private static readonly char[] Cp1252High = {
        '\u20AC', '\u0081', '\u201A', '\u0192', '\u201E', '\u2026', '\u2020', '\u2021', '\u02C6', '\u2030', '\u0160', '\u2039', '\u0152', '\u008D', '\u017D', '\u008F',
        '\u0090', '\u2018', '\u2019', '\u201C', '\u201D', '\u2022', '\u2013', '\u2014', '\u02DC', '\u2122', '\u0161', '\u203A', '\u0153', '\u009D', '\u017E', '\u0178',
    };

    /// <summary>A file path the game gave as UTF-8 but that came out read as Windows text ("† nails" -> "â€ nails"):
    /// turned back into the real name. Paths that are fine stay as they are.</summary>
    private static string FixPath(string path) {
        var plain = true;
        foreach(var c in path) if(c > 0x7F) { plain = false; break; }
        if(plain) return path;
        var bytes = new byte[path.Length];
        for(var i = 0; i < path.Length; i++) {
            var c = path[i];
            if(c <= 0xFF && (c < 0x80 || c > 0x9F)) { bytes[i] = (byte)c; continue; }
            var high = Array.IndexOf(Cp1252High, c);
            if(high < 0 && c is >= '\u0080' and <= '\u009F') high = c - 0x80;
            if(high < 0) return path;                       // a real non-Western character: it's already right
            bytes[i] = (byte)(0x80 + high);
        }
        try {
            return new System.Text.UTF8Encoding(false, true).GetString(bytes);
        } catch {
            return path;                                    // not UTF-8 after all
        }
    }

    // ---------------------------------------------------------------- picking parts on the body itself

    private readonly List<(Vector3 Model, Vector3 Normal, ZoneKind Kind)> pickScratch = new();
    private readonly List<SkinVertex> pickWhich = new();
    private readonly List<(nint Who, SkinVertex? V, int HandSide, float Depth, float Distance, Vector2 Screen)> pickCandidates = new();
    // (picking: the nearest skin to the camera in each little square of the screen round the mouse - every skin point,
    // pickable or not - so a point hidden behind nearer skin (the far breast / cheek / thigh, the body behind an arm)
    // can't be picked through it)
    private readonly Dictionary<(int, int), float> pickDepths = new();

    /// <summary>Whether a character's skin for that part is known (then it's picked on the body, not by its circle).</summary>
    private bool SkinCovers(nint actor, ZoneKind kind) {
        if(!skins.TryGetValue(actor, out var cloud) || !cloud.Done) return false;
        foreach(var v in cloud.Vertices) if(v.Kind == kind) return true;
        return false;
    }

    /// <summary>The part under the mouse, on the characters' real skin: of the skin points right under the mouse, the
    /// one nearest the camera - the surface you see, not the side facing away (the models' own facings can't be trusted
    /// for that: some meshes have them inside out). Its character, part and side (-1: none, the penis).</summary>
    private const float PickThroughBody = 0.07f;     // (m: this far behind nearer skin - the body's other side: never picked)
    private const float PickHiddenBehind = 0.015f;   // (m: further back than nearer skin there by this - hidden)

    private readonly List<(nint Who, SkinCloud Cloud, Vector3 At, Quaternion Turn, Vector3 Scale, float Front, PickState State)> pickBodies = new();

    private const float PatchSize = 0.09f;   // (m: a patch is the skin following one bone within a cube this big, in that bone's space)

    /// <summary>A character's skin cut into patches (once per skin): each point's patch, each patch's middle and reach.</summary>
    private static void MakePatches(SkinCloud cloud) {
        var count = cloud.BoneNames.Count;
        var index = new Dictionary<(int, int, int, int), int>();
        var sums = new List<Vector3>();
        var members = new List<int>();
        var bones = new List<int>();
        var locals = new Vector3[cloud.Vertices.Count];
        for(var n = 0; n < cloud.Vertices.Count; n++) {
            var v = cloud.Vertices[n];
            v.MainBone = -1;
            var main = 0;
            for(var k = 1; k < v.Weights.Length && k < v.Bones.Length; k++) if(v.Weights[k] > v.Weights[main]) main = k;
            if(v.Bones.Length == 0 || v.Bones[main] < 0 || v.Bones[main] >= count) continue;
            var bone = v.Bones[main];
            if(!cloud.Rest.TryGetValue(cloud.BoneNames[bone], out var rest)) continue;
            var local = Vector3.Transform(v.Rest - rest.At, Quaternion.Inverse(rest.Turn));
            if(!float.IsFinite(local.X + local.Y + local.Z)) continue;
            locals[n] = local;
            var key = (bone, (int)MathF.Floor(local.X / PatchSize), (int)MathF.Floor(local.Y / PatchSize), (int)MathF.Floor(local.Z / PatchSize));
            if(!index.TryGetValue(key, out var patch)) { index[key] = patch = sums.Count; sums.Add(Vector3.Zero); members.Add(0); bones.Add(bone); }
            sums[patch] += local;
            members[patch]++;
            v.MainBone = patch;
        }
        var patches = new (int Bone, Vector3 Local, float Radius)[sums.Count];
        for(var p = 0; p < patches.Length; p++) patches[p] = (bones[p], sums[p] / Math.Max(members[p], 1), 0f);
        for(var n = 0; n < cloud.Vertices.Count; n++) {
            var p = cloud.Vertices[n].MainBone;
            if(p < 0) continue;
            var far = Vector3.Distance(locals[n], patches[p].Local);
            if(far > patches[p].Radius) patches[p].Radius = far;
        }
        // each patch's points; each bone's patches, and a ball round all of that bone's skin
        var points = new List<int>[patches.Length];
        var loose = new List<int>();
        for(var n = 0; n < cloud.Vertices.Count; n++) {
            var p = cloud.Vertices[n].MainBone;
            if(p < 0) loose.Add(n); else (points[p] ??= new List<int>()).Add(n);
        }
        var ofBone = new List<int>[count];
        var middles = new Vector3[count];
        var weights = new int[count];
        for(var p = 0; p < patches.Length; p++) {
            (ofBone[patches[p].Bone] ??= new List<int>()).Add(p);
            middles[patches[p].Bone] += patches[p].Local * members[p];
            weights[patches[p].Bone] += members[p];
        }
        var balls = new (Vector3 Local, float Radius)[count];
        for(var b = 0; b < count; b++) {
            if(weights[b] == 0) continue;
            var middle = middles[b] / weights[b];
            var reach = 0f;
            foreach(var p in ofBone[b]) reach = MathF.Max(reach, Vector3.Distance(patches[p].Local, middle) + patches[p].Radius);
            balls[b] = (middle, reach);
        }
        cloud.PatchPoints = Array.ConvertAll(points, list => list?.ToArray() ?? Array.Empty<int>());
        cloud.LoosePoints = loose.ToArray();
        cloud.BonePatches = Array.ConvertAll(ofBone, list => list?.ToArray() ?? Array.Empty<int>());
        cloud.BoneBalls = balls;
        cloud.Patches = patches;
    }

    /// <summary>One character's bones as they are now, for a pick: each asked for once, when it's first needed.</summary>
    private sealed class PickState {
        public bool[] Near = Array.Empty<bool>();
        public byte[] Known = Array.Empty<byte>();   // (0: not asked yet, 1: found, 2: not found)
        public Vector3[] At = Array.Empty<Vector3>(), Grow = Array.Empty<Vector3>(), RestAt = Array.Empty<Vector3>();
        public Quaternion[] Turn = Array.Empty<Quaternion>(), RestUndo = Array.Empty<Quaternion>();
        public PickState(int bones, int patches) {
            Near = new bool[patches];
            Known = new byte[bones];
            At = new Vector3[bones]; Grow = new Vector3[bones]; RestAt = new Vector3[bones];
            Turn = new Quaternion[bones]; RestUndo = new Quaternion[bones];
        }
    }

    private bool PickBone(nint who, Body body, SkinCloud cloud, PickState state, int bone) {
        if(state.Known[bone] != 0) return state.Known[bone] == 1;
        state.Known[bone] = 2;
        var name = cloud.BoneNames[bone];
        if(!cloud.Rest.TryGetValue(name, out var rest) || !CurrentTransform(who, body, name, out var nowAt, out var nowTurn, out var nowScale)) return false;
        state.Known[bone] = 1;
        state.At[bone] = nowAt; state.Turn[bone] = nowTurn;
        state.Grow[bone] = new Vector3(nowScale.X / MathF.Max(rest.Scale.X, 1e-4f), nowScale.Y / MathF.Max(rest.Scale.Y, 1e-4f), nowScale.Z / MathF.Max(rest.Scale.Z, 1e-4f));
        state.RestAt[bone] = rest.At; state.RestUndo[bone] = Quaternion.Inverse(rest.Turn);
        return true;
    }

    /// <summary>The skin points of the patches near the mouse (and the ones in no patch), where they are now - worked
    /// out as SkinNow does, only those.</summary>
    private bool pickNoHair;

    private bool PickSkin(nint who, SkinCloud cloud, PickState state, List<(Vector3 Model, Vector3 Normal, ZoneKind Kind)> output, List<SkinVertex> which) {
        output.Clear();
        which.Clear();
        var body = BodyFor(who);
        void One(int n) {
            var v = cloud.Vertices[n];
            if(pickNoHair && v.Area == TouchArea.Hair) return;   // (a kiss: the hair isn't there - the skin behind it is what's picked)
            var sum = Vector3.Zero;
            var total = 0f;
            for(var k = 0; k < v.Bones.Length; k++) {
                var b = v.Bones[k];
                if(b < 0 || b >= state.Known.Length || !PickBone(who, body, cloud, state, b)) continue;
                var local = Vector3.Transform(v.Rest - state.RestAt[b], state.RestUndo[b]);
                sum += (state.At[b] + Vector3.Transform(local * state.Grow[b], state.Turn[b])) * v.Weights[k];
                total += v.Weights[k];
            }
            if(total <= 0.01f) return;
            output.Add((sum / total, Vector3.Zero, v.Kind));
            which.Add(v);
        }
        for(var p = 0; p < state.Near.Length; p++) if(state.Near[p]) foreach(var n in cloud.PatchPoints[p]) One(n);
        foreach(var n in cloud.LoosePoints) One(n);
        return output.Count > 0;
    }

    /// <summary>Which patches of a character's skin could be within <paramref name="within"/> pixels of the mouse:
    /// first each bone's ball (all its skin's in it) put on the screen - the mouse nowhere near it: none of its patches;
    /// then each patch's middle of the rest (moved as its bone is now), with a circle as wide as it reaches - and half
    /// again, and a little: the skin's pulled about by the bones beside its own too. What can't be told (a bone not
    /// found, behind the camera) counts as near.</summary>
    /// <returns>How near the camera the nearest of that skin could be (m) - 0 if it can't be told; float.MaxValue if
    /// none of it is near the mouse.</returns>
    private float PickBonesNear(nint who, SkinCloud cloud, Vector3 at, Quaternion turn, Vector3 scale, Vector2 mouse, Vector3 camera, float within, PickState state) {
        var front = float.MaxValue;
        var patches = cloud.Patches!;
        var near = state.Near;
        var body = BodyFor(who);
        var size = MathF.Max(scale.Y, 0.01f);
        // (0: not near, 1: near - how near the camera it could be in "depth", 2: can't be told)
        int Ball(int bone, Vector3 local, float radius, out float depth) {
            depth = 0;
            var grow = state.Grow[bone];
            var world = at + Vector3.Transform((state.At[bone] + Vector3.Transform(local * grow, state.Turn[bone])) * scale, turn);
            if(!GameGui.WorldToScreen(world, out var screen, out _)) return 2;
            var grown = MathF.Max(1f, MathF.Max(MathF.Abs(grow.X), MathF.Max(MathF.Abs(grow.Y), MathF.Abs(grow.Z))));
            var round = (radius * 1.5f * grown + 0.03f) * size;
            var sideways = SafeNormal(Vector3.Cross(SafeNormal(world - camera, Vector3.UnitZ), Vector3.UnitY), Vector3.UnitX);
            if(!GameGui.WorldToScreen(world + sideways * round, out var edge, out _) || !float.IsFinite(screen.X + screen.Y + edge.X + edge.Y)) return 2;
            if(Vector2.Distance(mouse, screen) > Vector2.Distance(screen, edge) + within) return 0;
            depth = MathF.Max(Vector3.Distance(camera, world) - round, 0);
            return 1;
        }
        for(var bone = 0; bone < cloud.BonePatches.Length; bone++) {
            var own = cloud.BonePatches[bone];
            if(own.Length == 0) continue;
            if(!PickBone(who, body, cloud, state, bone)) { front = 0; foreach(var p in own) near[p] = true; continue; }
            var whole = Ball(bone, cloud.BoneBalls[bone].Local, cloud.BoneBalls[bone].Radius, out _);
            if(whole == 0) continue;   // (none of this bone's skin: its patches stay not near)
            foreach(var p in own) {
                var depth = 0f;
                var one = whole == 2 ? 2 : Ball(bone, patches[p].Local, patches[p].Radius, out depth);
                if(one == 0) continue;
                near[p] = true;
                front = one == 2 ? 0 : MathF.Min(front, depth);
            }
        }
        if(cloud.LoosePoints.Length > 0) front = 0;   // (points in no patch: looked at whatever)
        return front;
    }

    private long pickPatchesAll, pickPatchesNear;
    private long pickPointsSeen, pickBodiesSeen, pickCalls;   // (for the timing log: how much a pick looks at)

    private bool MeshPick(Vector2 mouse, Vector3 camera, IEnumerable<nint> actors, out nint actor, out ZoneKind kind, out int side, out int vertex) {
        actor = 0; kind = default; side = -1; vertex = -1;
        pickCalls++;
        // every skin point near the mouse; the front layer is the ones within a few cm of the nearest to the camera
        // (the far side of an arm / thigh / the body is further back than that); of those, the one nearest the mouse
        var wide = Math.Clamp(config.PickDistance, 2f, 200f) * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        pickCandidates.Clear();
        pickDepths.Clear();
        var cell = 7f * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        void Cover(Vector2 screen, float depth) {
            var key = ((int)MathF.Floor(screen.X / cell), (int)MathF.Floor(screen.Y / cell));
            if(!pickDepths.TryGetValue(key, out var was) || depth < was) pickDepths[key] = depth;
        }
        var nearestDepth = float.MaxValue;
        // whose skin could be under the mouse, and how near the camera the nearest of it could be - then looked at
        // nearest first: once one's skin is found there, in front of anything the ones behind could have, those aren't
        // looked at at all (the one in front is the one picked - two close together cost one, not two)
        pickBodies.Clear();
        foreach(var who in actors) {
            RequestSkin(who);
            if(!skins.TryGetValue(who, out var cloud) || !cloud.Done || !Root(who, out var at, out var turn, out var scale)) continue;
            // (nowhere near the mouse: not looked at at all - every one of their skin points worked out and put on the
            // screen, for everyone in reach, was most of what a held grab key cost in a crowd. All of a body's within
            // this far of its hips, whatever its pose; hips or that edge off the screen - a close-up: looked at as ever)
            if(ModelPoint(who, BodyFor(who), "j_kosi", out var hipsModel)) {
                var hips = at + Vector3.Transform(hipsModel * scale, turn);
                var around = 1.7f * MathF.Max(scale.Y, 0.3f);
                var sideways = SafeNormal(Vector3.Cross(SafeNormal(hips - camera, Vector3.UnitZ), Vector3.UnitY), Vector3.UnitX);
                if(GameGui.WorldToScreen(hips, out var hipsScreen) && GameGui.WorldToScreen(hips + sideways * around, out var edgeScreen) &&
                   Vector2.Distance(mouse, hipsScreen) > Vector2.Distance(hipsScreen, edgeScreen) + wide + cell * 2) continue;
            }
            // (and of the one under the mouse, only the skin round the bones that are near it: each bone on the screen
            // with how far its skin reaches from it - the rest of the body's points not worked out at all)
            if(cloud.Patches == null) MakePatches(cloud);
            var state = new PickState(cloud.BoneNames.Count, cloud.Patches!.Length);
            float front;
            using(Time("pick: bones")) front = PickBonesNear(who, cloud, at, turn, scale, mouse, camera, wide + cell * 2, state);
            // (someone else's hands, to hold them: not by their bones' skin - looked at whatever)
            if(HoldsHandsWith(who) && SelfActor() is { } holder && who != holder.Address) front = 0;
            if(front == float.MaxValue) continue;
            pickBodies.Add((who, cloud, at, turn, scale, front, state));
        }
        pickBodies.Sort((a, b) => a.Front.CompareTo(b.Front));
        foreach(var (who, cloud, at, turn, scale, front, state) in pickBodies) {
            // (all this one could have is behind what's found already - by more than the front layer's depth: not it)
            if(front > nearestDepth + 0.05f) break;
            pickBodiesSeen++;
            pickPatchesAll += state.Near.Length;
            foreach(var isNear in state.Near) if(isNear) pickPatchesNear++;
            bool any;
            using(Time("pick: skin")) any = PickSkin(who, cloud, state, pickScratch, pickWhich);
            if(!any) continue;
            pickPointsSeen += pickScratch.Count;
            using var onScreen = Time("pick: on screen");
            for(var i = 0; i < pickScratch.Count; i++) {
                var (model, _, partKind) = pickScratch[i];
                // (put on the screen once: near the mouse or not at all)
                var world = at + Vector3.Transform(model * scale, turn);
                if(!GameGui.WorldToScreen(world, out var screen)) continue;
                var distance = Vector2.Distance(mouse, screen);
                if(distance >= wide + cell * 2) continue;
                var depth = Vector3.Distance(camera, world);
                // (every point near the mouse covers what's behind it - pickable or not)
                Cover(screen, depth);
                // (a kiss: anywhere on the skin - the face, the belly, all of it; a hand: only the parts and the touch zones)
                if(!pickNoHair) {
                    var touch = config.UseHands && ZoneDef.Touchable(partKind);
                    if(!touch && (partKind is ZoneKind.Body or ZoneKind.Skin || !config.ZoneOn(partKind))) continue;
                    // only the zones: skin to rest a hand on only where it's one of the touch zones (hair, throat, feet,
                    // hips); the belly isn't one
                    if(partKind is ZoneKind.Body or ZoneKind.Skin && pickWhich[i].Area == TouchArea.None) continue;
                    if(partKind == ZoneKind.Belly) continue;
                }
                if(distance >= wide) continue;
                nearestDepth = MathF.Min(nearestDepth, depth);
                pickCandidates.Add((who, pickWhich[i], -1, depth, distance, screen));
            }
            // someone else's hands (with hands on: to hold them)
            if(HoldsHandsWith(who) && SelfActor() is { } me && who != me.Address) PickHands(who, cloud, at, turn, scale, mouse, camera, wide, ref nearestDepth);
        }
        // (hands: they cover what's behind them too)
        foreach(var c in pickCandidates) if(c.V == null) Cover(c.Screen, c.Depth);
        // hidden: nearer skin a little in front of it right there (its square or the ones round it) - by more than a
        // finger's thickness, as two sides of a part are
        bool Hidden(Vector2 screen, float depth, float behind = PickHiddenBehind) {
            var kx = (int)MathF.Floor(screen.X / cell);
            var ky = (int)MathF.Floor(screen.Y / cell);
            for(var dx = -1; dx <= 1; dx++)
                for(var dy = -1; dy <= 1; dy++)
                    if(pickDepths.TryGetValue((kx + dx, ky + dy), out var front) && front < depth - behind) return true;
            return false;
        }
        (nint Who, SkinVertex? V, int HandSide)? pick = null;
        var bestDistance = float.MaxValue;
        foreach(var (who, v, handSide, depth, distance, screen) in pickCandidates)
            if(depth <= nearestDepth + 0.035f && distance < bestDistance && !Hidden(screen, depth)) { bestDistance = distance; pick = (who, v, handSide); }
        // (all of them hidden - something just in front of every one: the nearest to the camera, as before - but not one
        // the whole body's in front of: the breasts from behind aren't under the mouse on the back)
        if(pick == null)
            foreach(var (who, v, handSide, depth, distance, screen) in pickCandidates)
                if(depth <= nearestDepth + 0.035f && distance < bestDistance && !Hidden(screen, depth, PickThroughBody)) { bestDistance = distance; pick = (who, v, handSide); }
        if(pick is not { } found) return false;
        actor = found.Who;
        if(found.V == null) { kind = ZoneKind.Hand; side = found.HandSide; return true; }
        kind = found.V.Kind;
        vertex = found.V.Index;
        var bone = found.V.PartBone;
        side = bone.EndsWith("_l", StringComparison.Ordinal) ? 0 : bone.EndsWith("_r", StringComparison.Ordinal) ? 1 : -1;
        return true;
    }

    /// <summary>Picking: someone's hand skin points near the mouse (as candidates, like the body's).</summary>
    private unsafe void PickHands(nint who, SkinCloud cloud, Vector3 at, Quaternion turn, Vector3 scale, Vector2 mouse, Vector3 camera, float wide, ref float nearestDepth) {
        var pose = Pose(who, out _);
        if(pose == null) return;
        var body = BodyFor(who);
        for(var side = 0; side < 2; side++) {
            var list = cloud.Hand[side];
            // no hand points (a glove too rough to read as a hand): its bones stand in - the palm and the fingers
            if(list.Count == 0) {
                var sn = side == 0 ? "l" : "r";
                foreach(var bone in new[] { $"j_te_{sn}", $"j_hito_a_{sn}", $"j_naka_a_{sn}", $"j_kusu_a_{sn}", $"j_ko_a_{sn}", $"j_oya_b_{sn}",
                             $"j_hito_b_{sn}", $"j_naka_b_{sn}", $"j_kusu_b_{sn}", $"j_ko_b_{sn}" }) {
                    if(!Read(pose, BoneIndex(body, pose, bone), out var model, out _)) continue;
                    var world = at + Vector3.Transform(model * scale, turn);
                    if(!GameGui.WorldToScreen(world, out var screen)) continue;
                    var distance = Vector2.Distance(mouse, screen);
                    if(distance >= wide) continue;
                    var depth = Vector3.Distance(camera, world);
                    nearestDepth = MathF.Min(nearestDepth, depth);
                    pickCandidates.Add((who, null, side, depth, distance, screen));
                }
                continue;
            }
            var step = Math.Max(1, list.Count / 120);
            for(var i = 0; i < list.Count; i += step) {
                if(!HandPointNow(body, pose, list[i], out var model, out _)) continue;
                var world = at + Vector3.Transform(model * scale, turn);
                if(!GameGui.WorldToScreen(world, out var screen)) continue;
                var distance = Vector2.Distance(mouse, screen);
                if(distance >= wide) continue;
                var depth = Vector3.Distance(camera, world);
                nearestDepth = MathF.Min(nearestDepth, depth);
                pickCandidates.Add((who, null, side, depth, distance, screen));
            }
        }
    }

    /// <summary>Someone's hand as a target (to hold it): their palm, now.</summary>
    private unsafe bool HandTarget(nint actor, int side, out Target target) {
        target = default;
        if(side < 0) return false;
        var pose = Pose(actor, out _);
        if(pose == null || !Root(actor, out var at, out var turn, out var scale)) return false;
        var body = BodyFor(actor);
        var s = side == 0 ? "l" : "r";
        if(!Read(pose, BoneIndex(body, pose, $"j_te_{s}"), out var wrist, out _) || !Read(pose, BoneIndex(body, pose, $"j_naka_a_{s}"), out var middle, out _)) return false;
        var world = at + Vector3.Transform(Vector3.Lerp(wrist, middle, 0.6f) * scale, turn);
        if(!GameGui.WorldToScreen(world, out var screen)) return false;
        target = new Target(actor, ZoneDef.HandZone(side), world, screen, 10 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale,
            Vector3.UnitZ, Vector3.UnitZ, 1f, turn, scale, Vector3.Zero, Vector3.UnitY);
        return true;
    }

    /// <summary>A spot on a character's skin as a target (the "anywhere on the body" zone): where it is now, its facing.</summary>
    private unsafe bool SkinTarget(nint actor, int vertex, out Target target) {
        target = default;
        if(!skins.TryGetValue(actor, out var cloud) || !cloud.Done || vertex < 0 || vertex >= cloud.Vertices.Count) return false;
        var pose = Pose(actor, out _);
        if(pose == null || !Root(actor, out var at, out var turn, out var scale)) return false;
        if(!SkinPointNow(BodyFor(actor), pose, cloud, cloud.Vertices[vertex], out var model, out var normal)) return false;
        var world = at + Vector3.Transform(model * scale, turn);
        if(!GameGui.WorldToScreen(world, out var screen)) return false;
        var outward = SafeNormal(normal, Vector3.UnitZ);
        target = new Target(actor, ZoneDef.SkinZone, world, screen, 8 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale,
            outward, outward, 1f, turn, scale, Vector3.Zero, Vector3.UnitY);
        return true;
    }

    /// <summary>A nail material (long nails, claws): on the finger, but not its skin.</summary>
    private static bool IsNailMaterial(string material) {
        var name = System.IO.Path.GetFileName(material).ToLowerInvariant();
        return name.Contains("nail") || name.Contains("tsume") || name.Contains("claw");
    }

    /// <summary>A hand skin point, blended over every bone it's weighted to (reshaped for the race first).</summary>
    private static HandPoint? HandPointOf(SkinCloud cloud, string[] meshBones, byte[] slots, float[] weights, int n, string top, Vector3 p,
        Func<string, RaceDeformer.Affine>? reshape) {
        var bones = new List<string>();
        var ws = new List<float>();
        for(var k = 0; k < n; k++) {
            if(weights[k] <= 0 || slots[k] >= meshBones.Length) continue;
            var bone = meshBones[slots[k]];
            if(!cloud.Rest.ContainsKey(bone)) continue;
            var at = bones.IndexOf(bone);
            if(at >= 0) { ws[at] += weights[k]; continue; }
            bones.Add(bone);
            ws.Add(weights[k]);
        }
        if(bones.Count == 0) return null;
        var total = 0f;
        foreach(var w in ws) total += w;
        var pos = Vector3.Zero;
        for(var k = 0; k < bones.Count; k++) {
            ws[k] /= total;
            pos += (reshape != null ? reshape(bones[k]).Apply(p) : p) * ws[k];
        }
        var locals = new Vector3[bones.Count];
        for(var k = 0; k < bones.Count; k++) {
            var rest = cloud.Rest[bones[k]];
            locals[k] = Vector3.Transform(pos - rest.At, Quaternion.Inverse(rest.Turn));
        }
        return new HandPoint { Top = top, Bones = bones.ToArray(), Locals = locals, Weights = ws.ToArray(), Rest = pos };
    }

    /// <summary>A point past the end of the finger (a long nail sticking out, even in the skin's own material).</summary>
    private static bool PastFingertip(SkinCloud cloud, HandPoint hp) {
        if(!hp.Top.StartsWith("iv_", StringComparison.Ordinal)) return false;    // (only the tip bones: iv_hito_c_l...)
        var parts = hp.Top.Split('_');
        if(parts.Length < 4) return false;
        var middle = $"j_{parts[1]}_b_{parts[3]}";
        if(!cloud.Rest.TryGetValue(hp.Top, out var tip) || !cloud.Rest.TryGetValue(middle, out var mid)) return false;
        var bone = tip.At - mid.At;
        var length = bone.Length();
        if(length < 1e-4f) return false;
        // the last bit of the finger is about as long as the middle one: anything well past that is nail
        return Vector3.Dot(hp.Rest - tip.At, bone / length) > length * 0.95f;
    }

    /// <summary>A hand point where it is with the bones as they are (model space).</summary>
    private static unsafe bool HandPointNow(Body body, hkaPose* pose, HandPoint hp, out Vector3 at, out int topIndex, float grow = 1) {
        at = Vector3.Zero; topIndex = -1;
        var total = 0f;
        for(var k = 0; k < hp.Bones.Length; k++) {
            var index = BoneIndex(body, pose, hp.Bones[k]);
            if(!Read(pose, index, out var boneAt, out var turn)) continue;
            if(hp.Bones[k] == hp.Top) topIndex = index;
            at += (boneAt + Vector3.Transform(hp.Locals[k] * grow, turn)) * hp.Weights[k];
            total += hp.Weights[k];
        }
        if(total < 1e-4f) return false;
        at /= total;
        return true;
    }

    /// <summary>A hair material (pubic hair, fur...): it moves with the body's bones, but it isn't skin.</summary>
    private static bool IsHairMaterial(string material) {
        var name = System.IO.Path.GetFileName(material).ToLowerInvariant();
        return name.Contains("hair") || name.Contains("_hir") || name.Contains("hir_") || name.Contains("pube") || name.Contains("fur");
    }

    /// <summary>How much of a part a model's points cover: the 1.5 cm cubes they touch (rest pose).</summary>
    private static int Coverage(List<SkinVertex> points) {
        var cubes = new HashSet<(int, int, int)>();
        foreach(var v in points)
            cubes.Add(((int)MathF.Floor(v.Rest.X / CoverCube), (int)MathF.Floor(v.Rest.Y / CoverCube), (int)MathF.Floor(v.Rest.Z / CoverCube)));
        return cubes.Count;
    }

    private const float CoverCube = 0.015f;
}
