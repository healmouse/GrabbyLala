using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using GameCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace GrabbySlappy;

// Expressions from the phone: the game's own face poses (its "facial/pose/..." animations - what the expression emotes
// play, as VFXEditor lists them), played straight on the character's face slot, here - no emote sent to the game. Held
// while chosen (played again if something else takes the face). Pairs are sent which one; their plugin plays it on you.
public sealed partial class Plugin {
    private const int FaceSlot = 2;   // (the timeline sequencer's facial slot)
    private List<(ushort Id, string Name)>? faces;
    private Dictionary<ushort, int>? faceIndex;
    private int faceAt = -1;
    private ushort neutralFace;      // (the game's own straight face: what a pucker's taken off with, if clearing the slot doesn't)
    private readonly Dictionary<nint, int> faceResets = new();   // (a straight face put on to take a pucker off: frames till it's let go of itself)
    private ushort kissFace;         // (the pucker: the face pose the game's own kissing emote plays - worn while kissing, Kiss.cs; 0: not found)
    internal ushort myFace;          // (0: none held)
    private int myFacePlays;         // (+1 each "again" - pairs play it again too)
    private sealed class FaceHold { public ushort Id; public int Plays; public ushort Seen = ushort.MaxValue; }
    private readonly Dictionary<nint, FaceHold> faceHolds = new();

    /// <summary>The game's face poses: each "facial/pose/..." animation, named after the emote that plays it if one
    /// does (an expression's name first), else after its own key.</summary>
    private List<(ushort Id, string Name)> Faces() {
        if(faces != null) return faces;
        var list = new List<(ushort, string)>();
        var index = new Dictionary<ushort, int>();
        try {
            var named = new Dictionary<uint, (string Name, bool Expression)>();
            foreach(var emote in Data.GetExcelSheet<Lumina.Excel.Sheets.Emote>()) {
                var name = emote.Name.ExtractText();
                if(name.Length == 0) continue;
                var expression = emote.EmoteCategory.RowId == 3;
                var pucker = name.Equals("Pucker Up", StringComparison.OrdinalIgnoreCase) || (emote.TextCommand.ValueNullable is { } said &&
                    (said.Command.ExtractText().Equals("/puckerup", StringComparison.OrdinalIgnoreCase) || said.Alias.ExtractText().Equals("/puckerup", StringComparison.OrdinalIgnoreCase)));
                var straight = name.Equals("Straight Face", StringComparison.OrdinalIgnoreCase) || (emote.TextCommand.ValueNullable is { } plain &&
                    (plain.Command.ExtractText().Equals("/straightface", StringComparison.OrdinalIgnoreCase) || plain.Alias.ExtractText().Equals("/straightface", StringComparison.OrdinalIgnoreCase)));
                foreach(var t in emote.ActionTimeline) {
                    if(t.RowId == 0 || t.ValueNullable is not { } row || !row.Key.ExtractText().StartsWith("facial/pose/", StringComparison.Ordinal)) continue;
                    if(pucker && t.RowId <= ushort.MaxValue) kissFace = (ushort)t.RowId;
                    if(straight && t.RowId <= ushort.MaxValue) neutralFace = (ushort)t.RowId;
                    if(!named.TryGetValue(t.RowId, out var had) || (expression && !had.Expression)) named[t.RowId] = (name, expression);
                }
            }
            foreach(var row in Data.GetExcelSheet<Lumina.Excel.Sheets.ActionTimeline>()) {
                var key = row.Key.ExtractText();
                if(!key.StartsWith("facial/pose/", StringComparison.Ordinal) || row.RowId == 0 || row.RowId > ushort.MaxValue) continue;
                if(key.Contains("eyecxl", StringComparison.OrdinalIgnoreCase)) continue;   // (the eyes-only overlays: nothing on their own)
                var name = named.TryGetValue(row.RowId, out var n) ? n.Name : Pretty(key["facial/pose/".Length..]);
                if(NoFace.Contains(name)) continue;
                index[(ushort)row.RowId] = list.Count;
                list.Add(((ushort)row.RowId, name));
            }
        } catch(Exception e) {
            Log.Warning($"[phone] couldn't read the face poses: {e.Message}");
        }
        Log.Debug($"[phone] {list.Count} face poses");
        faces = list;
        faceIndex = index;
        return list;
    }

    // (ones that do nothing played on their own)
    private static readonly HashSet<string> NoFace = new(StringComparer.OrdinalIgnoreCase) { "Distress" };

    private static string Pretty(string key) {
        var words = key.Replace('_', ' ').Trim();
        return words.Length == 0 ? key : char.ToUpperInvariant(words[0]) + words[1..];
    }

    private bool IsFace(ushort id) { Faces(); return faceIndex != null && faceIndex.ContainsKey(id); }

    private void StepFace(int step) {
        var list = Faces();
        if(list.Count == 0) return;
        faceAt = faceAt < 0 ? (step >= 0 ? 0 : list.Count - 1) : ((faceAt + step) % list.Count + list.Count) % list.Count;
        myFace = list[faceAt].Id;
        myFacePlays++;
    }

    private void StopFace() {
        if(myFace == 0) return;
        myFace = 0;
    }

    /// <summary>Added to your state: the face pose you're holding (and how many times it's been started).</summary>
    private string FaceState() => myFace == 0 || !phoneUp ? string.Empty : $",\"fx\":[{myFace},{myFacePlays}]";

    private void ReceiveFace(RemotePlayer remote, System.Text.Json.JsonElement d) {
        remote.Face = 0;
        if(!d.TryGetProperty("fx", out var a) || a.ValueKind != System.Text.Json.JsonValueKind.Array || a.GetArrayLength() < 2) return;
        if(!a[0].TryGetInt32(out var id) || id <= 0 || id > ushort.MaxValue || !IsFace((ushort)id)) return;   // (only a face pose - nothing else played on them)
        remote.Face = (ushort)id;
        remote.FacePlays = a[1].TryGetInt32(out var plays) ? plays : 0;
    }

    /// <summary>Every frame (the game's thread): the face poses held - yours and pairs'. Played again if the face was
    /// taken over since (an emote, talking); let go of: the face put back to the game.</summary>
    private unsafe void ApplyFaces() {
        var wanted = new Dictionary<nint, (ushort Id, int Plays)>();
        if(SelfActor() is { } self && phoneUp && myFace != 0) wanted[self.Address] = (myFace, myFacePlays);
        foreach(var remote in remotes.Values)
            if(remote.Owner != 0 && remote.PhoneUp && remote.Face != 0 && ObjectAlive(remote.Owner)) wanted[remote.Owner] = (remote.Face, remote.FacePlays);
        // (kissing: puckered up - unless a face of their own is held)
        if(kissFace != 0)
            foreach(var k in kissNow) {
                if(!wanted.ContainsKey(k.Kisser) && ObjectAlive(k.Kisser)) wanted[k.Kisser] = (kissFace, 0);
                // (mouth to mouth: the one who's kissed puckers up too)
                if(k.Vertex == KissLipsVertex && !wanted.ContainsKey(k.Target) && ObjectAlive(k.Target)) wanted[k.Target] = (kissFace, 0);
            }
        foreach(var who in new List<nint>(faceHolds.Keys)) {
            if(wanted.ContainsKey(who)) continue;
            // (let go: the face slot cleared - the game's own face back)
            if(ObjectAlive(who) && ((GameObjectStruct*)who)->ObjectKind == FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Pc) {
                var seq = &((GameCharacter*)who)->Timeline.TimelineSequencer;
                var hold = faceHolds[who];
                // (still ours on the face - not taken over since: the face slot stopped, the game's own face back)
                var now = seq->TimelineIds[FaceSlot];
                if(hold.Id == kissFace && kissFace != 0) {
                    // the pucker: off, wherever it's got to - every slot that shows it stopped, the face's own too; then
                    // the game's straight face put on over it for a moment (what takes an expression off, by hand)
                    var ids = seq->TimelineIds;
                    if(LoggingOn) {
                        var shown = new System.Text.StringBuilder();
                        for(var s = 0; s < ids.Length; s++) shown.Append(s == 0 ? string.Empty : ",").Append(ids[s]);
                        Log.Warning($"[kiss] pucker off: face pose {hold.Id} (seen as {hold.Seen}), straight face {neutralFace}; slots {shown}");
                    }
                    for(var s = 0; s < ids.Length; s++) if(ids[s] != 0 && (ids[s] == hold.Id || ids[s] == hold.Seen)) seq->SetSlotTimeline((uint)s, 0);
                    seq->SetSlotTimeline(FaceSlot, 0);
                    if(neutralFace != 0) { seq->PlayTimeline(neutralFace, null); faceResets[who] = 30; }
                }
                else if(now == hold.Seen || now == hold.Id || hold.Seen == ushort.MaxValue) seq->SetSlotTimeline(FaceSlot, 0);
            }
            faceHolds.Remove(who);
        }
        // (straight faces put on to take a pucker off: let go of after half a second - the game's own face back)
        if(faceResets.Count > 0)
            foreach(var who in new List<nint>(faceResets.Keys)) {
                if(wanted.ContainsKey(who) || !ObjectAlive(who)) { faceResets.Remove(who); continue; }
                var left = faceResets[who] - 1;
                if(left > 0) { faceResets[who] = left; continue; }
                faceResets.Remove(who);
                if(((GameObjectStruct*)who)->ObjectKind != FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Pc) continue;
                var seq = &((GameCharacter*)who)->Timeline.TimelineSequencer;
                var ids = seq->TimelineIds;
                for(var s = 0; s < ids.Length; s++) if(ids[s] != 0 && ids[s] == neutralFace) seq->SetSlotTimeline((uint)s, 0);
                seq->SetSlotTimeline(FaceSlot, 0);
            }
        foreach(var (who, (id, plays)) in wanted) {
            if(((GameObjectStruct*)who)->ObjectKind != FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Pc) continue;
            var seq = &((GameCharacter*)who)->Timeline.TimelineSequencer;
            if(!faceHolds.TryGetValue(who, out var hold)) faceHolds[who] = hold = new FaceHold { Id = 0, Plays = plays - 1 };
            var now = seq->TimelineIds[FaceSlot];
            if(hold.Id != id || hold.Plays != plays || (hold.Seen != ushort.MaxValue && now != hold.Seen)) {
                seq->PlayTimeline(id, null);
                hold.Id = id;
                hold.Plays = plays;
                hold.Seen = ushort.MaxValue;   // (what the slot shows for it: seen next frame)
            } else if(hold.Seen == ushort.MaxValue) hold.Seen = now;
        }
    }

    /// <summary>The expressions' bar: a small one above the signs' - back / the one held (again) / next / off.</summary>
    private void DrawExpressionBar(Vector2 below, float rowWidth) {
        var list = Faces();
        if(list.Count == 0) return;
        var scale = ImGuiHelpers.GlobalScale;
        var height = 30 * scale;
        var width = MathF.Min(rowWidth, 320 * scale);
        ImGui.SetNextWindowPos(new Vector2(below.X + (rowWidth - width) / 2, below.Y - height - 6 * scale), ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(width, height), ImGuiCond.Always);
        ImGui.SetNextWindowBgAlpha(0.35f);
        var flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing |
                    ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoNav;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 15 * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 10 * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(6 * scale, 4 * scale));
        if(ImGui.Begin("##slappyexpressions", flags)) {
            var h = ImGui.GetContentRegionAvail().Y;
            var small = new Vector2(h * 1.4f, h);
            var gap = ImGui.GetStyle().ItemSpacing.X;
            if(ImGui.Button("<##expback", small)) StepFace(-1);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The face before.");
            ImGui.SameLine();
            var middle = ImGui.GetContentRegionAvail().X - small.X * 2 - gap * 2;
            var held = myFace != 0 && faceIndex != null && faceIndex.TryGetValue(myFace, out var at) ? $"{list[at].Name}  ({at + 1}/{list.Count})" : $"Faces ({list.Count})";
            if(ImGui.Button(held + "##expnow", new Vector2(middle, h))) {
                if(myFace == 0) StepFace(faceAt < 0 ? 1 : 0); else myFacePlays++;
            }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip(myFace == 0 ? "Your face poses - click to start." : "Held while chosen. Click: again from the start.");
            ImGui.SameLine();
            if(ImGui.Button(">##expnext", small)) StepFace(1);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The next face.");
            ImGui.SameLine();
            ImGui.BeginDisabled(myFace == 0);
            if(ImGui.Button("x##expoff", small)) StopFace();
            ImGui.EndDisabled();
            if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("Let go - your own face back.");
        }
        ImGui.End();
        ImGui.PopStyleVar(3);
    }
}
