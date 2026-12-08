using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

namespace GrabbySlappy;

// The leash skins' material, made by the plugin itself (not shipped as a file): the Dawntrail character shader, as the
// gold rings in [Hanzo] Rings and Nails - the metal's shine is the colour table's metalness (real reflections). Each
// skin's colours / roughness / shine can be tuned in the dev window, and the material is made again and put on at once.
public sealed partial class Plugin {
    /// <summary>One skin's look: the metal (colour, roughness, how metal, how bright its shine, a little glow), the leather.</summary>
    public sealed class LeashSkinLook {
        public Vector3 Metal;
        public float MetalRough, Metalness = 1, Shine = 1, Glow;
        public Vector3 Leather;
        public float LeatherRough = 0.65f;

        public LeashSkinLook Copy() => (LeashSkinLook)MemberwiseClone();
    }

    /// <summary>The skins as they come (brighter than the first try: metal with no light of its own read dark).</summary>
    internal static LeashSkinLook DefaultSkinLook(string id) => id switch {
        "steel" => new() { Metal = new(0.80f, 0.81f, 0.84f), MetalRough = 0.22f, Shine = 1.6f, Glow = 0f, Leather = new(0.035f, 0.022f, 0.016f) },
        "silver" => new() { Metal = new(0.98f, 0.98f, 1.00f), MetalRough = 0.12f, Shine = 2.0f, Glow = 0f, Leather = new(0.020f, 0.020f, 0.022f), LeatherRough = 0.55f },
        "gold" => new() { Metal = new(1.00f, 0.66f, 0.18f), MetalRough = 0.18f, Shine = 1.8f, Glow = 0f, Leather = new(0.030f, 0.016f, 0.010f), LeatherRough = 0.6f },
        "rosegold" => new() { Metal = new(1.00f, 0.62f, 0.52f), MetalRough = 0.18f, Shine = 1.8f, Glow = 0f, Leather = new(0.060f, 0.022f, 0.025f), LeatherRough = 0.6f },
        "copper" => new() { Metal = new(0.98f, 0.55f, 0.34f), MetalRough = 0.24f, Shine = 1.6f, Glow = 0f, Leather = new(0.040f, 0.020f, 0.012f) },
        "black" => new() { Metal = new(0.22f, 0.22f, 0.24f), MetalRough = 0.25f, Shine = 1.6f, Glow = 0f, Leather = new(0.018f, 0.018f, 0.020f), LeatherRough = 0.6f },
        _ => new() { Metal = new(0.8f, 0.8f, 0.82f), MetalRough = 0.25f, Shine = 1.5f, Leather = new(0.035f, 0.022f, 0.016f) },
    };

    /// <summary>A skin's look now: as tuned (the settings), or as it comes.</summary>
    internal LeashSkinLook SkinLook(string id) =>
        config.LeashSkinLooks != null && config.LeashSkinLooks.TryGetValue(id, out var tuned) && tuned != null ? tuned : DefaultSkinLook(id);

    private readonly Dictionary<string, int> skinVersions = new();

    /// <summary>The skin's material written out (a new file name each time - the game keeps what it's loaded by name).</summary>
    private string WriteSkinMaterial(string id) {
        var version = skinVersions.TryGetValue(id, out var v) ? v + 1 : 1;
        skinVersions[id] = version;
        var folder = Path.Combine(Interface.GetPluginConfigDirectory(), "leash");
        Directory.CreateDirectory(folder);
        var name = id.Replace('|', '_').Replace('/', '_');
        foreach(var old in Directory.GetFiles(folder, $"skin_{name}_*.mtrl")) try { File.Delete(old); } catch(Exception) { }
        var file = Path.Combine(folder, $"skin_{name}_{version}.mtrl");
        // (the handle a colour of its own: the leather that colour - picked as you see it, the table's is linear)
        var look = SkinLook(SkinPart(id)).Copy();
        if(HandlePart(id) is { } handle) look.Leather = new Vector3(MathF.Pow(handle.X, 2.2f), MathF.Pow(handle.Y, 2.2f), MathF.Pow(handle.Z, 2.2f));
        var phone = TypePart(id) == PhoneType || TypePart(id) == DpsPropType;
        if(phone) look.LeatherRough = 0.38f;   // (a phone case: a little shiny)
        File.WriteAllBytes(file, BuildSkinMaterial(look, phone));
        return file;
    }

    /// <summary>A skin tuned: its material made again and given to its Penumbra collection, its leashes drawn again.</summary>
    internal void RefreshSkin(string skin) {
        // (every look with this skin - each handle colour of it)
        foreach(var key in new List<string>(leashSkinCollections.Keys)) if(SkinPart(key) == skin) RefreshLook(key);
    }

    private unsafe void RefreshLook(string id) {
        if(!leashSkinCollections.TryGetValue(id, out var collection) || SkinPart(id) == LeashSkinClassic) return;
        try {
            var paths = PathsFor(id);
            PenumbraFunc<string, Guid, int, int>("Penumbra.RemoveTemporaryMod.V5", LeashModTag, collection, 99);
            PenumbraFunc<string, Guid, Dictionary<string, string>, string, int, int>("Penumbra.AddTemporaryMod.V5", LeashModTag, collection, paths, string.Empty, 99);
            foreach(var a in leashActors.Values)
                if(a.Skin == id && a.Address != 0)
                    Interface.GetIpcSubscriber<int, int, object>("Penumbra.RedrawObject.V5").InvokeAction(a.ObjectIndex, 0);
        } catch(Exception ex) { Log.Warning($"[leash] skin {id} couldn't be put on again ({ex.Message})"); }
    }

    // ---- the .mtrl: as the gold rings' (shader keys, constants, sampler flags), the leash's own textures, the colour
    // table's pair 0 (rows 0-1) the leather, pair 1 (rows 2-3) the metal
    private static readonly (uint Key, uint Value)[] SkinKeys = { (0xF52CCF05, 0xA7D2FF60), (0xD2777173, 0xF35F5131), (0x40D1481E, 0x337C6BC4) };
    private static readonly (uint Id, float Value)[] SkinConstants = {
        (0x29AC0223, 0.5f), (0xD925FF32, 0.5f), (0xB7FA33E2, 1f), (0xB5545FBB, 1f), (0x641E0F22, 1f), (0xD26FF0AE, 1f),
        (0xD62BF368, 2f), (0xD07A6A65, 0f), (0xAD94E254, 0f), (0x39551220, 0f), (0xB61D7498, 0f), (0x5351646E, 0f), (0x6421DD30, 0f),
    };
    private static readonly (uint Id, uint Flags, byte Texture)[] SkinSamplers = { (0x0C5EC1F1, 0x000F8355, 0), (0x8A4E82B6, 0x000F8015, 1), (0x565F8FD8, 0x000F8355, 2) };

    private static float[] SkinRow(Vector3 diffuse, float roughness, float metalness, float shine, Vector3 glow) {
        var r = new float[] { 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 1, 0.1f, 0.2f, 5, 0, 0.5f, 0, 0, 0, 0, 0, 0, 0, 0, 0.008f, 1, 0, 16, 0, 0, 16 };
        r[0] = diffuse.X; r[1] = diffuse.Y; r[2] = diffuse.Z;
        r[4] = r[5] = r[6] = shine;
        r[8] = glow.X; r[9] = glow.Y; r[10] = glow.Z;
        r[16] = roughness;
        r[18] = metalness;
        return r;
    }

    internal static byte[] BuildSkinMaterial(LeashSkinLook look, bool phone = false) {
        const string tex = "chara/monster/m8146/obj/body/b0001/texture/";
        var textures = new[] { tex + "v01_m8146b0001_n.tex", tex + "v01_m8146b0001_m.tex", tex + "v01_m8146b0001_id.tex" };
        // the strings
        var strings = new MemoryStream();
        var textureOffsets = new List<ushort>();
        void Add(string s) { var b = Encoding.ASCII.GetBytes(s); strings.Write(b); strings.WriteByte(0); }
        foreach(var t in textures) { textureOffsets.Add((ushort)strings.Length); Add(t); }
        var uvOffset = (ushort)strings.Length; Add("map1");
        var colorSetOffset = (ushort)strings.Length; Add("colorSet1");
        var shaderOffset = (ushort)strings.Length; Add("character.shpk");
        while(strings.Length % 4 != 0) strings.WriteByte(0);
        // the colour table: 32 rows of 32 halves (+ an unused dye table)
        var leather = SkinRow(look.Leather, Math.Clamp(look.LeatherRough, 0.02f, 1), 0, 1, Vector3.Zero);
        var metal = SkinRow(look.Metal, Math.Clamp(look.MetalRough, 0.02f, 1), Math.Clamp(look.Metalness, 0, 1), Math.Max(look.Shine, 0), look.Metal * Math.Max(look.Glow, 0));
        // (pair 2, rows 4-5: the dark plastic - the retractable's case and its tape)
        var plastic = SkinRow(new Vector3(0.015f, 0.015f, 0.017f), 0.45f, 0, 1, Vector3.Zero);
        // (pair 3, rows 6-7: the hand loop's lining - tan suede)
        // (the phone: these rows its screen - dark glass, glowing softly)
        var lining = phone ? SkinRow(new Vector3(0.015f, 0.02f, 0.03f), 0.06f, 0, 1.4f, new Vector3(0.10f, 0.14f, 0.22f))
                           : SkinRow(new Vector3(0.30f, 0.16f, 0.065f), 0.85f, 0, 0.6f, Vector3.Zero);
        var table = new MemoryStream();
        var w = new BinaryWriter(table);
        for(var row = 0; row < 32; row++) foreach(var f in row switch { 2 or 3 => metal, 4 or 5 => plastic, 6 or 7 => lining, _ => leather }) w.Write((Half)f);
        w.Write(new byte[128]);
        var dataSet = table.ToArray();
        // the body after the header
        var body = new MemoryStream();
        var b = new BinaryWriter(body);
        foreach(var o in textureOffsets) { b.Write(o); b.Write((ushort)0); }
        b.Write(uvOffset); b.Write((ushort)0);
        b.Write(colorSetOffset); b.Write((ushort)0);
        b.Write(strings.ToArray());
        var additional = new byte[] { 0x3C, 0x05, 0x00, 0x00 };
        b.Write(additional);
        b.Write(dataSet);
        b.Write((ushort)(SkinConstants.Length * 4)); b.Write((ushort)SkinKeys.Length); b.Write((ushort)SkinConstants.Length);
        b.Write((ushort)SkinSamplers.Length); b.Write((ushort)13); b.Write((ushort)0);
        foreach(var (key, value) in SkinKeys) { b.Write(key); b.Write(value); }
        for(var i = 0; i < SkinConstants.Length; i++) { b.Write(SkinConstants[i].Id); b.Write((ushort)(i * 4)); b.Write((ushort)4); }
        foreach(var (id, flags, texture) in SkinSamplers) { b.Write(id); b.Write(flags); b.Write(texture); b.Write((byte)0); b.Write((byte)0); b.Write((byte)0); }
        foreach(var (_, value) in SkinConstants) b.Write(value);
        var bodyBytes = body.ToArray();
        var file = new MemoryStream();
        var h = new BinaryWriter(file);
        h.Write(0x01030000u);
        h.Write((ushort)(16 + bodyBytes.Length));
        h.Write((ushort)dataSet.Length);
        h.Write((ushort)strings.Length);
        h.Write(shaderOffset);
        h.Write((byte)textures.Length); h.Write((byte)1); h.Write((byte)1); h.Write((byte)additional.Length);
        h.Write(bodyBytes);
        return file.ToArray();
    }
}
