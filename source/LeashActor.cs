using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using CharacterStruct = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace GrabbySlappy;

// The leash without a minion: the plugin carries the leash's files (LeashFiles/, in the dll) and has Penumbra load them
// for one object only - a leash of its own, made on your screen alone (like the old copies) for each leash that's out:
// the Wind-Up Leviathan's model, which those files turn into the leash. Nobody has to own the minion or have it out, or
// install a mod. Penumbra missing (or saying no): a real Wind-Up Leviathan with the Slappy Leash mod is still used.
public sealed partial class Plugin {
    private sealed class LeashActor {
        public ushort Index;          // (client object index)
        public nint Address;
        public int ObjectIndex;
        public int Stage;             // 0 made, 1 assigned (drawn next), 2 drawn
        public uint Territory;
        public DateTime WantedAt;
        public DateTime DrawnAt;
        public int Retries, LookTries, FileTries;
        public bool FileChecked, Worked;
        public string Skin = LeashSkinClassic;   // (its look: whose Penumbra collection it has)
    }

    // ---- skins: the leash's material, one per skin (the metal: shiny - metalness from the colour table, as gold rings'
    // in [Hanzo] Rings and Nails - on the Dawntrail character shader); each skin its own Penumbra collection
    internal const string LeashSkinClassic = "classic";
    internal static readonly (string Id, string Name, Vector3 Swatch)[] LeashSkins = {
        ("steel", "Steel", new(0.62f, 0.63f, 0.66f)),
        ("silver", "Silver", new(0.95f, 0.95f, 0.97f)),
        ("gold", "Gold", new(0.878f, 0.482f, 0.103f)),
        ("rosegold", "Rose gold", new(0.90f, 0.50f, 0.40f)),
        ("copper", "Copper", new(0.85f, 0.42f, 0.25f)),
        ("black", "Black", new(0.10f, 0.10f, 0.11f)),
        (LeashSkinClassic, "Default", new(0.30f, 0.30f, 0.32f)),
    };
    private const string LeashMaterialPath = "chara/monster/m8146/obj/body/b0001/material/v0001/mt_m8146b0001_a.mtrl";
    private const string LeashModelPath = "chara/monster/m8146/obj/body/b0001/model/m8146b0001.mdl";

    // ---- types: the leash's model (each its own .mdl on the same skeleton - LeashFiles/m8146b0001_<type>.mdl)
    internal const string LeashTypeChain = "chain";
    internal static readonly (string Id, string Name)[] LeashTypes = {
        (LeashTypeChain, "Chain"),
        ("thin", "Thin chain"),
        ("leather", "Leather"),
        ("retract", "Retractable"),
        ("nipple", "Nipple chain"),
        ("plug", "Plug"),
        ("cuffs", "Handcuffs"),
        ("cockring", "Penis ring"),
    };

    internal static string LeashTypeName(string key) {
        var type = TypePart(key);
        foreach(var (id, name) in LeashTypes) if(id == type) return name;
        return type;
    }

    /// <summary>The type part of a look's key ("leather/gold|5a1020" - no type: the chain).</summary>
    internal static string TypePart(string key) => key.IndexOf('/') is var slash and >= 0 ? key[..slash] : LeashTypeChain;
    private readonly Dictionary<string, Guid> leashSkinCollections = new();
    private readonly HashSet<string> leashSkinsFailed = new();

    // A leash's look is a key: its type (left out: the chain), its skin, its handle's colour (left out: the skin's own) -
    // "gold", "gold|5a1020", "leather/gold|5a1020" (sRGB hex)

    /// <summary>The skin part of a look's key.</summary>
    internal static string SkinPart(string key) {
        var slash = key.IndexOf('/');
        var rest = slash >= 0 ? key[(slash + 1)..] : key;
        return rest.IndexOf('|') is var bar and >= 0 ? rest[..bar] : rest;
    }

    /// <summary>The handle colour of a look's key (sRGB, 0..1) - null: the skin's own leather.</summary>
    internal static Vector3? HandlePart(string key) {
        var bar = key.IndexOf('|');
        if(bar < 0 || key.Length - bar - 1 != 6 || !uint.TryParse(key[(bar + 1)..], System.Globalization.NumberStyles.HexNumber, null, out var rgb)) return null;
        return new Vector3((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF) / 255f;
    }

    internal static string LookKey(string skin, Vector3? handle) => LookKey(LeashTypeChain, skin, handle);

    internal static string LookKey(string type, string skin, Vector3? handle) {
        var key = type == LeashTypeChain ? skin : $"{type}/{skin}";
        if(handle is not { } c) return key;
        int R(float v) => (int)MathF.Round(Math.Clamp(v, 0, 1) * 255);
        return $"{key}|{R(c.X):x2}{R(c.Y):x2}{R(c.Z):x2}";
    }

    internal static string LeashSkinName(string id) {
        var skin = SkinPart(id);
        foreach(var (skinId, name, _) in LeashSkins) if(skinId == skin) return name;
        return skin;
    }

    /// <summary>A look's key made sure of: a skin there is (else the classic), its handle colour kept if it reads.</summary>
    private static string KnownSkin(string? id) {
        if(string.IsNullOrEmpty(id)) return LeashSkinClassic;
        var type = KnownType(TypePart(id));
        var skin = SkinPart(id);
        foreach(var (skinId, _, _) in LeashSkins)
            if(skinId == skin) return LookKey(type, skin, skin == LeashSkinClassic ? null : HandlePart(id));
        return LookKey(type, LeashSkinClassic, null);
    }

    private static string KnownType(string? type) {
        foreach(var (id, _) in LeashTypes) if(id == type) return id;
        return LeashTypeChain;
    }

    /// <summary>The look picked now: the type and skin picked last, with the handle colour picked (if any).</summary>
    private string PickedLook() => KnownSkin(LookKey(KnownType(config.LeashType), SkinPart(KnownSkin(config.LeashSkin)), config.LeashHandleColor));

    /// <summary>The files a look's collection gets: the leash's, with its type's model and its skin's material.</summary>
    private Dictionary<string, string> PathsFor(string key) {
        var paths = new Dictionary<string, string>(leashPaths);
        if(SkinPart(key) != LeashSkinClassic) paths[LeashMaterialPath] = WriteSkinMaterial(key);
        var type = TypePart(key);
        if(type != LeashTypeChain) {
            var resource = $"m8146b0001_{type}.mdl";
            var file = Path.Combine(Interface.GetPluginConfigDirectory(), "leash", resource);
            if(!File.Exists(file) || leashTypeWritten.Add(type)) {
                using var stream = typeof(Plugin).Assembly.GetManifestResourceStream($"GrabbySlappy.Leash.{resource}");
                if(stream == null) throw new FileNotFoundException($"{resource} missing from the plugin");
                using var output = File.Create(file);
                stream.CopyTo(output);
            }
            paths[LeashModelPath] = file;
        }
        return paths;
    }

    private readonly HashSet<string> leashTypeWritten = new();   // (this session: the type's model written out)

    /// <summary>Which skin this leash has: yours - the carried one's, or the one on them; a pair's - as they said.</summary>
    private string LeashSkinOf(nint holder, nint leashed) {
        if(PoseLeashLine(holder, leashed) is { } posed) return posed.Skin;   // (GPose: one put between the two there)
        if(SelfActor() is { } me && me.Address == holder)
            return leashed == 0 ? leashCarrySkin : LeashLineOf(leashed)?.Skin ?? PickedLook();
        if(RemoteFor(holder) is { } remote) {
            if(leashed == 0) return remote.CarrySkin;
            foreach(var line in remote.LeashLines) if(line.Actor == leashed) return line.Skin;
        }
        return LeashSkinClassic;
    }

    // by the one holding the leash and the one on it (0: the free one, carried)
    private readonly Dictionary<(nint Holder, nint Leashed), LeashActor> leashActors = new();
    private readonly Dictionary<(nint Holder, nint Leashed), string> leashActorsWanted = new();   // (asked for by the bone update - with its skin)
    private readonly object leashActorsLock = new();
    private Guid leashCollection = Guid.Empty;
    private bool leashFilesReady, leashModAll;
    // the plugin's own leash didn't work: the mod's minion instead - for a while, then it's tried again (it was for the
    // whole session: one slow draw, or Penumbra not up yet at login, and nobody's leash showed again until a reload)
    private DateTime leashFailedUntil;
    private int leashFails;
    private bool LeashOwnFailed {
        get => DateTime.UtcNow < leashFailedUntil;
        set {
            if(!value) { leashFailedUntil = default; leashFails = 0; return; }
            var wait = Math.Min(15 << Math.Min(leashFails, 3), 120);
            leashFails++;
            leashFailedUntil = DateTime.UtcNow.AddSeconds(wait);
            Log.Warning($"[leash] the plugin's own leash is tried again in {wait}s");
        }
    }
    private uint leashModelChara;
    private uint crashTestModelChara;

    /// <summary>The model a leash's stand-in gets: the Wind-Up Leviathan's - or, for the dev's crash test, some other
    /// minion's (nothing of the leash anywhere near it).</summary>
    private uint LeashModelWanted {
        get {
            if(!config.LeashVanillaTest) return leashModelChara;
            if(crashTestModelChara == 0)
                foreach(var row in Data.GetExcelSheet<Lumina.Excel.Sheets.Companion>())
                    if(row.Model.RowId != 0 && row.Model.RowId != leashModelChara && row.RowId > 1) { crashTestModelChara = row.Model.RowId; break; }
            return crashTestModelChara != 0 ? crashTestModelChara : leashModelChara;
        }
    }
    private const string LeashModTag = "SlappyLeash";

    private static readonly (string Resource, string GamePath)[] LeashFileList = {
        ("m8146b0001.mdl", "chara/monster/m8146/obj/body/b0001/model/m8146b0001.mdl"),
        ("skl_m8146b0001.sklb", "chara/monster/m8146/skeleton/base/b0001/skl_m8146b0001.sklb"),
        ("mt_m8146b0001_a.mtrl", "chara/monster/m8146/obj/body/b0001/material/v0001/mt_m8146b0001_a.mtrl"),
        ("v01_m8146b0001_n.tex", "chara/monster/m8146/obj/body/b0001/texture/v01_m8146b0001_n.tex"),
        ("v01_m8146b0001_m.tex", "chara/monster/m8146/obj/body/b0001/texture/v01_m8146b0001_m.tex"),
        ("v01_m8146b0001_id.tex", "chara/monster/m8146/obj/body/b0001/texture/v01_m8146b0001_id.tex"),
    };

    /// <summary>(Bone update) this one needs a leash of their own - made (UI thread) if there isn't one.</summary>
    private void WantLeashActor(nint holder, nint leashed, string skin) {
        lock(leashActorsLock) leashActorsWanted[(holder, leashed)] = skin;
    }

    /// <summary>Your leash hidden right now - before anything lets go of it (putting it away, let go of everything).</summary>
    private unsafe void HideMyLeashNow() {
        if(Objects.LocalPlayer is not { } me) return;
        lock(leashActorsLock)
            if(leashActors.TryGetValue((me.Address, 0), out var a) && a.Stage == 2 && ((GameObjectStruct*)a.Address)->DrawObject is var draw && draw != null)
                draw->IsVisible = false;
    }

    /// <summary>Their own leash object, if it's made and drawn.</summary>
    private nint LeashActorOf(nint holder, nint leashed) {
        lock(leashActorsLock) return leashActors.TryGetValue((holder, leashed), out var a) && a.Stage == 2 ? a.Address : 0;
    }

    /// <summary>Every frame (UI): leashes made for those who need one, and taken away when they don't any more.</summary>
    private unsafe void UpdateLeashActors() {
        List<(nint Holder, nint Leashed)> wanted;
        Dictionary<(nint, nint), string> skins;
        lock(leashActorsLock) { skins = new(leashActorsWanted); wanted = leashActorsWanted.Keys.ToList(); leashActorsWanted.Clear(); }
        var now = DateTime.UtcNow;
        var territory = Client.TerritoryType;
        var com = ClientObjectManager.Instance();
        if(com == null) return;
        foreach(var key in wanted) {
            var skin = skins[key];
            var isPhone = key.Leashed == PhoneSlot || key.Leashed == DpsPropSlot;
            if(isPhone && (leashSkinsFailed.Contains(skin) || leashModAll)) continue;   // (a phone's its own look, or none)
            if(leashSkinsFailed.Contains(skin)) skin = LeashSkinClassic;
            // (its skin changed: a new one in the new skin - this one's taken away)
            if(leashActors.TryGetValue(key, out var have) && have.Skin != skin && !leashModAll) { RemoveLeashActor(key, have); have = null; }
            if(have != null) { have.WantedAt = now; continue; }
            // (the same holder's leash that isn't wanted as it was any more - the carried one just clipped on, or one
            // unclipped back into the hands: the same object carries on, no new one to wait for)
            (nint, nint)? spare = null;
            foreach(var (other, a) in leashActors)
                if(other.Holder == key.Holder && !wanted.Contains(other) && a.Stage == 2 && a.Skin == skin) { spare = other; break; }
            if(spare is { } from) {
                lock(leashActorsLock) { var a = leashActors[from]; leashActors.Remove(from); leashActors[key] = a; a.WantedAt = now; }
                continue;
            }
            if(!ObjectAlive(key.Holder) || BetweenAreas || LeashOwnFailed || !PrepareLeashFiles()) continue;
            if(!leashModAll && !PrepareLeashSkin(skin)) { if(isPhone) continue; skin = LeashSkinClassic; }
            MakeLeashActor(key, now, territory, skin);
        }
        foreach(var (key, a) in leashActors.ToList()) {
            var holder = key.Holder;
            // (no longer needed: gone at once - it used to linger, lying stiff where it was left)
            var gone = (now - a.WantedAt).TotalSeconds > 0.3 || a.Territory != territory || !ObjectAlive(holder) ||
                (key.Leashed != 0 && key.Leashed != PhoneSlot && key.Leashed != DpsPropSlot && !ObjectAlive(key.Leashed));
            var now2 = (nint)com->GetObjectByIndex(a.Index);
            if(now2 == 0) { lock(leashActorsLock) leashActors.Remove(key); continue; }
            a.Address = now2;
            if(gone) { RemoveLeashActor(key, a); continue; }
            var obj = (GameObjectStruct*)a.Address;
            // (nameless and not targetable: it showed the name of the NPC it was copied from - "GATE Keeper")
            Nameless(a.Address);
            if(a.Stage == 0) {
                // the leash's own files, for this object only - then it's drawn
                if(!leashModAll && !config.LeashVanillaTest) {   // (the dev's crash test: left as the plain minion)
                    var collection = leashSkinCollections.TryGetValue(a.Skin, out var skinned) ? skinned : leashCollection;
                    var result = PenumbraFunc<Guid, int, bool, int>("Penumbra.AssignTemporaryCollection.V5", collection, obj->ObjectIndex, true);
                    Log.Warning($"[leash] object {obj->ObjectIndex}: Penumbra collection assigned ({result})");
                    if(result is not 0) LeashFilesForAll();
                }
                a.Stage = 1;
                continue;
            }
            if(a.Stage == 1) {
                // (the look's set again just before it's drawn - the game puts back the copied one's in between: it was
                // drawn as the NPC it was copied from)
                SetLeashLook((CharacterStruct*)a.Address);
                obj->EnableDraw();
                a.Stage = 2;
                a.DrawnAt = now;
                continue;
            }
            // drawn as anything but the leash's model: hidden at once, the look set again, drawn again (a few tries)
            if(a.Stage == 2 && ((CharacterStruct*)a.Address)->ModelContainer.ModelCharaId != (int)LeashModelWanted) {
                obj->DisableDraw();
                if(++a.LookTries > 5) { Log.Warning("[leash] the leash object won't take the leash's model - taken away"); LeashOwnFailed = true; RemoveLeashActor(key, a); continue; }
                Log.Warning($"[leash] object {obj->ObjectIndex} came out with model {((CharacterStruct*)a.Address)->ModelContainer.ModelCharaId} - set again");
                a.Stage = 1;
                continue;
            }
            // drawn with the wrong one's model - a phone where a leash should be, or the other way round: the object took
            // the slot of one taken away just before, and was drawn with its files. Its own files given again, drawn again
            if(a.Stage == 2 && !a.FileChecked && !leashModAll && !config.LeashVanillaTest && (now - a.DrawnAt).TotalSeconds > 0.6 &&
               LeashModelFile(a.Address) is { } file) {
                var expected = TypePart(a.Skin) == LeashTypeChain ? "m8146b0001.mdl" : $"m8146b0001_{TypePart(a.Skin)}.mdl";
                var name = file.Replace('/', '\\');
                var slash = name.LastIndexOf('\\');
                var fileName = slash >= 0 ? name[(slash + 1)..] : name;
                // (judged only when it's Penumbra's file - "|...|C:\...\file.mdl" - and one of ours)
                if(!file.Contains('|') || string.Equals(fileName, expected, StringComparison.OrdinalIgnoreCase) ||
                   !fileName.StartsWith("m8146b0001", StringComparison.OrdinalIgnoreCase)) {
                    a.FileChecked = true;   // (right - or not one of ours to judge: left be)
                } else if(++a.FileTries <= 2) {
                    Log.Warning($"[leash] object {obj->ObjectIndex} drawn as {fileName}, should be {expected} - its files given again, drawn again");
                    var collection = leashSkinCollections.TryGetValue(a.Skin, out var skinned) ? skinned : leashCollection;
                    try {
                        PenumbraFunc<Guid, int, bool, int>("Penumbra.AssignTemporaryCollection.V5", collection, obj->ObjectIndex, true);
                        Interface.GetIpcSubscriber<int, int, object>("Penumbra.RedrawObject.V5").InvokeAction(obj->ObjectIndex, 0);
                    } catch(Exception) { }
                    a.DrawnAt = now;
                    continue;
                } else {
                    // (still the wrong one: made again from scratch - next frame)
                    Log.Warning($"[leash] object {obj->ObjectIndex} still drawn as {fileName} - made again");
                    RemoveLeashActor(key, a);
                    continue;
                }
            }
            if(a.Stage == 2 && !a.Worked && HasLeashBones(a.Address)) { a.Worked = true; leashFails = 0; }   // (working: a later failure waits the least)
            // drawn, but not as the leash (Penumbra didn't give this one object the files): every Wind-Up Leviathan
            // gets them then, and it's drawn again; still not - the real minion with the mod instead
            if(a.Stage == 2 && !config.LeashVanillaTest && (now - a.DrawnAt).TotalSeconds > 2.5 && !HasLeashBones(a.Address)) {
                if(a.Retries == 0 && LeashFilesForAll()) {
                    a.Retries = 1;
                    a.DrawnAt = now;
                    try { Interface.GetIpcSubscriber<int, int, object>("Penumbra.RedrawObject.V5").InvokeAction(obj->ObjectIndex, 0); } catch(Exception) { }
                    Log.Warning($"[leash] object {obj->ObjectIndex} wasn't drawn as the leash - files for every Wind-Up Leviathan, drawn again");
                } else {
                    LeashOwnFailed = true;
                    Log.Warning("[leash] the plugin's own leash didn't work - using a Wind-Up Leviathan with the mod instead");
                    RemoveLeashActor(key, a);
                }
            }
        }
    }

    private const float LeashActorLift = 2.2f;   // (how far above you a leash's stand-in is made)

    private unsafe void MakeLeashActor((nint Holder, nint Leashed) key, DateTime now, uint territory, string skin) {
        var holder = key.Holder;
        var com = ClientObjectManager.Instance();
        var index = com->CreateBattleCharacter();
        if(index == 0xFFFFFFFF) { Log.Warning("[leash] no free object slot for a leash"); return; }
        cloneIndices.Add((ushort)index);
        var made = com->GetObjectByIndex((ushort)index);
        if(made == null) { DeleteCloneIndex((ushort)index); return; }
        // (set up from you - not an NPC nearby: a copy of an NPC kept being that NPC to the game - its chat bubbles
        // came up over the leash. Penumbra's link to you is undone below, and the leash's own files go on it)
        var source = (CharacterStruct*)Objects.LocalPlayer!.Address;
        made->CharacterSetup.CopyFromCharacter(source, CharacterSetupContainer.CopyFlags.Position);
        // (your effects and statuses aren't the leash's: emptied, nothing of yours kept)
        ForgetCopiedEffects((CharacterStruct*)made);
        SetLeashLook((CharacterStruct*)made);
        var obj = (GameObjectStruct*)made;
        Nameless((nint)made);   // (straight away - not your name on it even for a frame: other plugins go by names)
        Unparent(obj->ObjectIndex);
        // (just above you - the leash itself is drawn by its bones, wherever this is)
        var at = ((GameObjectStruct*)holder)->Position;
        obj->SetPosition(at.X, at.Y + LeashActorLift, at.Z);
        lock(leashActorsLock)
            leashActors[key] = new LeashActor { Index = (ushort)index, Address = (nint)made, ObjectIndex = obj->ObjectIndex, Territory = territory, WantedAt = now, Skin = skin };
        Log.Warning($"[leash] leash object made (object {obj->ObjectIndex}, kind {obj->ObjectKind}/{obj->SubKind}, model {leashModelChara}) for {NameOf(holder)}");
    }

    private unsafe void RemoveLeashActor((nint, nint) key, LeashActor a) {
        lock(leashActorsLock) leashActors.Remove(key);
        DeleteCloneIndex(a.Index);
        Log.Warning($"[leash] leash object {a.ObjectIndex} taken away");
    }

    private void RemoveAllLeashActors() {
        foreach(var (key, a) in leashActors.ToList()) RemoveLeashActor(key, a);
        try {
            if(leashCollection != Guid.Empty) PenumbraFunc<Guid, int>("Penumbra.DeleteTemporaryCollection.V5", leashCollection);
            foreach(var collection in leashSkinCollections.Values) PenumbraFunc<Guid, int>("Penumbra.DeleteTemporaryCollection.V5", collection);
            if(leashModAll) PenumbraFunc<string, int, int>("Penumbra.RemoveTemporaryModAll.V5", LeashModTag, 99);
        } catch(Exception) { }
        leashCollection = Guid.Empty;
        leashSkinCollections.Clear();
        leashFilesReady = false;
    }

    /// <summary>A skin's own Penumbra collection: the leash's files, with that skin's material - made once.</summary>
    private bool PrepareLeashSkin(string skin) {
        if(skin == LeashSkinClassic) { leashSkinCollections[skin] = leashCollection; return true; }
        if(leashSkinCollections.Count > 40) return false;   // (a lot of colours made already: the plain skin instead)
        if(leashSkinCollections.ContainsKey(skin)) return true;
        if(leashSkinsFailed.Contains(skin)) return false;
        try {
            var paths = PathsFor(skin);   // (the material made by the plugin: LeashSkins.cs)
            var (made, collection) = PenumbraFunc<string, string, (int, Guid)>("Penumbra.CreateTemporaryCollection.V6", "GrabbySlappy", $"Slappy Leash ({skin})");
            if(made != 0 || collection == Guid.Empty) { leashSkinsFailed.Add(skin); return false; }
            var added = PenumbraFunc<string, Guid, Dictionary<string, string>, string, int, int>("Penumbra.AddTemporaryMod.V5", LeashModTag, collection, paths, string.Empty, 99);
            if(added != 0) { leashSkinsFailed.Add(skin); return false; }
            leashSkinCollections[skin] = collection;
            Log.Warning($"[leash] skin {skin}: Penumbra collection {collection}");
            return true;
        } catch(Exception ex) {
            Log.Warning($"[leash] skin {skin} couldn't be made ({ex.Message})");
            leashSkinsFailed.Add(skin);
            return false;
        }
    }

    /// <summary>What a copy took over from whoever it was copied from - their statuses, their visual effects (the
    /// game's own effect objects: theirs, not to be shared), the effect flags: cleared, nothing freed (it's theirs).
    /// (Copied from you standing in a hot spring's steam, a new leash crashed the game the moment it was updated.)</summary>
    private static unsafe void ForgetCopiedEffects(CharacterStruct* c) {
        // the effect flags (EffectContainer.StatusEffects - one byte)
        ((byte*)&c->Effects)[0x30] = 0;
        // (not the visual effects: VfxContainer's slots are the game's own - wiping them crashed it in VfxContainer.Update)
        // the statuses (StatusManager: _status 0x8..0x3C8, NumValidStatuses 0x3D8)
        var statuses = (byte*)&((FFXIVClientStructs.FFXIV.Client.Game.Character.BattleChara*)c)->StatusManager;
        for(var i = 0x8; i < 0x3C8; i++) statuses[i] = 0;
        statuses[0x3D8] = 0;
    }

    /// <summary>No name over it and no targeting it: the copied NPC's name id and the targetable flag cleared.</summary>
    private static unsafe void Nameless(nint actor) {
        var c = (CharacterStruct*)actor;
        c->NameId = 0;
        c->EventHandlerNameId = 0;
        c->TransformationNameId = 0;
        var obj = (GameObjectStruct*)actor;
        obj->BaseId = 0;      // (nobody's: no NPC's chat bubbles or the like)
        obj->LayoutId = 0;
        obj->TargetableStatus &= ~ObjectTargetableFlags.IsTargetable;
        var name = obj->Name;
        if(name.Length > 0 && name[0] != 0) name.Clear();
    }

    /// <summary>The leash object's look: the Wind-Up Leviathan's model, nothing else (no body, no gear).</summary>
    private unsafe void SetLeashLook(CharacterStruct* c) {
        c->ModelContainer.ModelCharaId = (int)LeashModelWanted;
        c->ModelContainer.ModelSkeletonId = 0;
        c->DrawData.CustomizeData = default;
        // (but a real race kept on it - race, sex, body, height, clan: a hot spring's steam has the game work out the height
        // of everyone in it, and Penumbra's height hook looks the clan up - clan 0 went past its table and crashed the game)
        var look = (byte*)&c->DrawData.CustomizeData;
        look[0] = 1; look[1] = 0; look[2] = 1; look[3] = 50; look[4] = 1;
        for(var slot = 0; slot < 10; slot++) c->DrawData.Equipment((DrawDataContainer.EquipmentSlot)slot) = default;
        for(var slot = 0; slot < 2; slot++) c->DrawData.Weapon((DrawDataContainer.WeaponSlot)slot).ModelId = default;
    }

    /// <summary>The model file a stand-in's drawn with (as Penumbra gave it) - null: not drawn yet.</summary>
    private static unsafe string? LeashModelFile(nint actor) {
        var draw = ((GameObjectStruct*)actor)->DrawObject;
        if(draw == null || draw->Object.GetObjectType() != FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase) return null;
        var characterBase = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)draw;
        if(characterBase->SlotCount <= 0 || characterBase->Models == null) return null;
        var model = characterBase->Models[0];
        if(model == null || model->ModelResourceHandle == null) return null;
        var name = model->ModelResourceHandle->ResourceHandle.FileName.ToString();
        return string.IsNullOrEmpty(name) ? null : name;
    }

    private static unsafe bool HasLeashBones(nint actor) {
        var pose = MinionPose(actor, out _);
        return pose != null && LeashBone(pose, "j_leash_00") >= 0;
    }

    /// <summary>The leash's files written out (from the dll) and given to Penumbra - once.</summary>
    private bool PrepareLeashFiles() {
        if(leashFilesReady) return true;
        try {
            // the model it's drawn with: the Wind-Up Leviathan's (monster 8146, body 1)
            if(leashModelChara == 0) {
                var sheet = Data.GetExcelSheet<Lumina.Excel.Sheets.ModelChara>();
                foreach(var row in sheet)
                    if(row.Type == 3 && row.Model == 8146 && row.Base == 1) { leashModelChara = row.RowId; if(row.Variant == 1) break; }
                if(leashModelChara == 0) { Log.Error("[leash] the Wind-Up Leviathan's model wasn't found"); LeashOwnFailed = true; return false; }
            }
            var folder = Path.Combine(Interface.GetPluginConfigDirectory(), "leash");
            Directory.CreateDirectory(folder);
            var paths = new Dictionary<string, string>();
            foreach(var (resource, gamePath) in LeashFileList) {
                using var stream = typeof(Plugin).Assembly.GetManifestResourceStream($"GrabbySlappy.Leash.{resource}");
                if(stream == null) { Log.Error($"[leash] {resource} missing from the plugin"); LeashOwnFailed = true; return false; }
                var file = Path.Combine(folder, resource);
                using(var output = File.Create(file)) stream.CopyTo(output);
                paths[gamePath] = file;
            }
            leashPaths = paths;
            var (made, collection) = PenumbraFunc<string, string, (int, Guid)>("Penumbra.CreateTemporaryCollection.V6", "GrabbySlappy", "Slappy Leash");
            if(made != 0 || collection == Guid.Empty) {
                Log.Warning($"[leash] Penumbra didn't make a collection ({made}) - the leash goes on every Wind-Up Leviathan instead");
                return leashFilesReady = LeashFilesForAll();
            }
            leashCollection = collection;
            var added = PenumbraFunc<string, Guid, Dictionary<string, string>, string, int, int>("Penumbra.AddTemporaryMod.V5", LeashModTag, collection, paths, string.Empty, 99);
            Log.Warning($"[leash] files ready, Penumbra collection {collection} ({added})");
            leashFilesReady = added == 0;
            if(!leashFilesReady) LeashOwnFailed = true;
            return leashFilesReady;
        } catch(Exception ex) {
            Log.Warning($"[leash] Penumbra isn't there to give the leash its files ({ex.Message}) - a Wind-Up Leviathan with the mod is used instead");
            LeashOwnFailed = true;
            return false;
        }
    }

    private Dictionary<string, string> leashPaths = new();

    /// <summary>(The per-object collection refused:) the files for every Wind-Up Leviathan on your screen.</summary>
    private bool LeashFilesForAll() {
        if(leashModAll) return true;
        try {
            var result = PenumbraFunc<string, Dictionary<string, string>, string, int, int>("Penumbra.AddTemporaryModAll.V5", LeashModTag, leashPaths, string.Empty, 99);
            leashModAll = result == 0;
            Log.Warning($"[leash] files for every Wind-Up Leviathan ({result})");
            return leashModAll;
        } catch(Exception) { LeashOwnFailed = true; return false; }
    }

    private static TRet PenumbraFunc<T1, T2, TRet>(string label, T1 a, T2 b) => Interface.GetIpcSubscriber<T1, T2, TRet>(label).InvokeFunc(a, b);
    private static TRet PenumbraFunc<T1, T2, T3, TRet>(string label, T1 a, T2 b, T3 c) => Interface.GetIpcSubscriber<T1, T2, T3, TRet>(label).InvokeFunc(a, b, c);
    private static TRet PenumbraFunc<T1, T2, T3, T4, TRet>(string label, T1 a, T2 b, T3 c, T4 d) => Interface.GetIpcSubscriber<T1, T2, T3, T4, TRet>(label).InvokeFunc(a, b, c, d);
    private static TRet PenumbraFunc<T1, T2, T3, T4, T5, TRet>(string label, T1 a, T2 b, T3 c, T4 d, T5 e) => Interface.GetIpcSubscriber<T1, T2, T3, T4, T5, TRet>(label).InvokeFunc(a, b, c, d, e);
    private static TRet PenumbraFunc<T1, TRet>(string label, T1 a) => Interface.GetIpcSubscriber<T1, TRet>(label).InvokeFunc(a);
}
