using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace GrabbySlappy;

// Undressing: with a hand on someone (or yourself), the undress key takes off what's worn where the hand placed last
// is - head, top, gloves, legs or shoes - by setting that slot to "nothing" in Glamourer.
//   - yourself: at once, on your own character.
//   - a pair: they're asked ("... wants to take off your top" - always / once / no); on yes THEIR game does it, to their
//     own character - so it's their Glamourer, their choice, and whoever syncs with them sees it as they do.
//   - anyone else (NPCs, players who aren't pairs): nothing.
// What was worn is remembered the first time, and "/slappy redress" puts it all back.
public sealed partial class Plugin {
    // (Glamourer's slots: head 3, body 4, hands 5, legs 7, feet 8)
    private static readonly (int Slot, string Name)[] UndressSlots = { (3, "headwear"), (4, "top"), (5, "gloves"), (7, "legwear"), (8, "shoes") };
    private static string UndressName(int slot) { foreach(var s in UndressSlots) if(s.Slot == slot) return s.Name; return "clothes"; }
    private static bool UndressSlotKnown(int slot) { foreach(var s in UndressSlots) if(s.Slot == slot) return true; return false; }

    private const int UndressRedress = 99;    // (sent in the slot's place: not a piece off - everything back on)
    private bool undressKeyWas;
    private int undressCount;                 // (sent: a new one is a new ask)
    private string undressTo = string.Empty;  // whose (their character's hash)
    private int undressSlot;
    private string? dressedState;             // what you wore before the first piece came off (Glamourer's own text of it)

    private readonly HashSet<string> undressOnce = new();
    private readonly Dictionary<string, DateTime> undressDenied = new();
    private (string Uid, int Slot)? undressAsking;

    /// <summary>Every frame: the undress key.</summary>
    private void UpdateUndressKey() {
        var down = config.UndressKey != 0 && CapturingKey == 0 && ComboDown(config.UndressKey);
        var pressed = down && !undressKeyWas;
        undressKeyWas = down;
        if(!pressed || !config.Enabled || Client.IsPvP || Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat]) return;
        if(Objects.LocalPlayer is not { } self) return;
        // the hand placed last
        HandHold? last = null;
        foreach(var h in hands) if(h is { Releasing: false, Test: false } && (last == null || h.PlacedAt > last.PlacedAt)) last = h;
        if(last == null) { Chat.Print("[Slappy & Grabby] put a hand where the clothes should come off first."); return; }
        var who = PairOfCopy(last.Actor) is var real and not 0 ? real : last.Actor;
        if(!UndressSlotOf(last, out var slot)) return;
        if(who == self.Address) { TakeOff(slot, "you"); return; }
        if(RemoteFor(who) is not { } pair || IdentOf(who) is not { Length: > 0 } ident) {
            Chat.Print("[Slappy & Grabby] only yourself and your pairs can be undressed.");
            return;
        }
        undressCount++;
        undressTo = ident;
        undressSlot = slot;
        Chat.Print($"[Slappy & Grabby] asked {NameOf(who)} to take off their {UndressName(slot)}.");
        Log.Warning($"[undress] asked pair {pair.Uid}: {UndressName(slot)}");
    }

    /// <summary>/slappy dress target (and the settings' button): your target - a pair - is asked to get dressed again
    /// (what they wore before the first piece came off); it's their game that does it. Yourself: at once.</summary>
    private void RedressTargetCommand() {
        if(Objects.LocalPlayer is not { } self) return;
        if(Targets.Target is not { } target) { Chat.Print("[Slappy & Grabby] target the pair to dress again first."); return; }
        var who = PairOfCopy(target.Address) is var real and not 0 ? real : target.Address;
        if(who == self.Address) { RedressCommand(); return; }
        if(RemoteFor(who) is not { } pair || IdentOf(who) is not { Length: > 0 } ident) {
            Chat.Print("[Slappy & Grabby] only yourself and your pairs can be dressed again.");
            return;
        }
        undressCount++;
        undressTo = ident;
        undressSlot = UndressRedress;
        Chat.Print($"[Slappy & Grabby] asked {NameOf(who)} to get dressed again.");
        Log.Warning($"[undress] asked pair {pair.Uid}: redress");
    }

    /// <summary>Which piece a hand is on: by where on their body it rests (their own bones' heights).</summary>
    private unsafe bool UndressSlotOf(HandHold hold, out int slot) {
        slot = 4;
        var kind = ZoneDef.All[hold.Zone].Kind;
        if(kind == ZoneKind.Hand) { slot = 5; return true; }
        if(kind == ZoneKind.Breasts) { slot = 4; return true; }
        if(kind is ZoneKind.Butt or ZoneKind.Thighs or ZoneKind.Penis or ZoneKind.Balls) { slot = 7; return true; }
        if(!ObjectAlive(hold.Actor) || !Root(hold.Actor, out var at, out var turn, out var scale)) return false;
        var body = BodyFor(hold.Actor);
        var size = MathF.Max(scale.Y, 0.01f);
        var spot = Vector3.Transform(hold.SurfaceWorld - at, Quaternion.Inverse(turn)) / size;
        if(!float.IsFinite(spot.X) || !float.IsFinite(spot.Y) || !float.IsFinite(spot.Z)) return false;
        if(!ModelPoint(hold.Actor, body, "j_kubi", out var neck) || !ModelPoint(hold.Actor, body, "j_kosi", out var pelvis)) return false;
        // a hand / wrist: gloves
        foreach(var bone in new[] { "j_te_l", "j_te_r" })
            if(ModelPoint(hold.Actor, body, bone, out var wrist) && Vector3.Distance(wrist, spot) < 0.13f) { slot = 5; return true; }
        if(spot.Y > neck.Y + 0.03f) { slot = 3; return true; }
        var shin = ModelPoint(hold.Actor, body, "j_asi_c_l", out var calf) ? calf.Y : pelvis.Y * 0.3f;
        if(spot.Y < shin) { slot = 8; return true; }
        if(spot.Y < pelvis.Y + 0.02f) { slot = 7; return true; }
        slot = 4;
        return true;
    }

    // ---------------------------------------------------------------- Glamourer (your own character only)

    /// <summary>That piece off your own character (what you wore remembered first, for /slappy redress).</summary>
    private void TakeOff(int slot, string by) {
        if(!UndressSlotKnown(slot) || Objects.LocalPlayer is not { } self) return;
        try {
            var index = (int)self.ObjectIndex;
            if(dressedState == null) {
                var (code, state) = Interface.GetIpcSubscriber<int, uint, (int, string?)>("Glamourer.GetStateBase64").InvokeFunc(index, 0u);
                if(code == 0 && !string.IsNullOrEmpty(state)) dressedState = state;
            }
            // every slot set to come off with this area (as it comes: the piece itself): to what it's set to become -
            // nothing (item 0, no dye) unless picked. ("once": a manual change, as if you'd picked it in Glamourer yourself)
            var setItem = Interface.GetIpcSubscriber<int, byte, ulong, IReadOnlyList<byte>, uint, ulong, int>("Glamourer.SetItem.V3");
            var result = 0;
            var any = false;
            foreach(var (row, _) in UndressRows) {
                if(UndressGoesWith(config, row) != slot) continue;
                any = true;
                config.UndressAs.TryGetValue(row, out var worn);
                int code;
                if(row == UndressFacewear)   // (Glamourer's "bonus item": glasses and the like - slot 1)
                    code = Interface.GetIpcSubscriber<int, byte, ulong, uint, ulong, int>("Glamourer.SetBonusItem").InvokeFunc(index, 1, worn?.Item ?? 0UL, 0u, 1UL);
                else if(worn is { Item: > 0 })
                    code = setItem.InvokeFunc(index, (byte)row, worn.Item, new List<byte> { worn.Dye1, worn.Dye2 }, 0u, 1UL);
                else code = setItem.InvokeFunc(index, (byte)row, 0UL, new List<byte> { 0, 0 }, 0u, 1UL);
                if(code != 0 && (result == 0 || row == slot)) result = code;
            }
            if(!any) { Chat.Print($"[Slappy & Grabby] nothing is set to come off with your {UndressName(slot)} (the cog's Undress tab)."); return; }
            if(result == 0) Chat.Print($"[Slappy & Grabby] your {UndressName(slot)} came off ({by}) - /slappy redress puts everything back.");
            else Chat.Print($"[Slappy & Grabby] Glamourer couldn't take your {UndressName(slot)} off (code {result}).");
            Log.Warning($"[undress] {UndressName(slot)} off ({by}): Glamourer {result}");
        } catch(Exception ex) {
            Chat.Print("[Slappy & Grabby] undressing needs Glamourer - it isn't there (or is too old).");
            Log.Warning($"[undress] Glamourer: {ex.Message}");
        }
    }

    /// <summary>/slappy redress: what you wore before the first piece came off, back on.</summary>
    private void RedressCommand() {
        if(Objects.LocalPlayer is not { } self) return;
        if(dressedState == null) { Chat.Print("[Slappy & Grabby] nothing was taken off - nothing to put back."); return; }
        try {
            // (flags: once + equipment only - your looks aren't touched)
            var result = Interface.GetIpcSubscriber<object, int, uint, ulong, int>("Glamourer.ApplyState").InvokeFunc(dressedState, (int)self.ObjectIndex, 0u, 0x01UL | 0x02UL);
            if(result == 0) { dressedState = null; Chat.Print("[Slappy & Grabby] dressed again."); }
            else Chat.Print($"[Slappy & Grabby] Glamourer couldn't put it back (code {result}) - its own revert does.");
        } catch(Exception ex) {
            Chat.Print("[Slappy & Grabby] redressing needs Glamourer - it isn't there.");
            Log.Warning($"[undress] Glamourer: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- sync

    private string UndressState() =>
        undressCount > 0 && undressTo.Length > 0 ? $",\"ud\":[{undressCount},\"{undressTo}\",{undressSlot}]" : string.Empty;

    /// <summary>(A pair's state:) their ask to undress - a new one, for you, with their hand on you: you're asked.</summary>
    private void ReceiveUndress(RemotePlayer remote, JsonElement d) {
        var count = 0;
        var to = string.Empty;
        var slot = 0;
        if(d.TryGetProperty("ud", out var ud) && ud.ValueKind == JsonValueKind.Array && ud.GetArrayLength() == 3 &&
           ud[0].ValueKind == JsonValueKind.Number && ud[0].TryGetInt32(out var c) && ud[1].ValueKind == JsonValueKind.String &&
           ud[2].ValueKind == JsonValueKind.Number && ud[2].TryGetInt32(out var s)) {
            count = c; to = ud[1].GetString() ?? string.Empty; slot = s;
        }
        var isNew = remote.UndressCount >= 0 && count > remote.UndressCount;
        remote.UndressCount = count;   // (the first heard: only remembered - what was asked before you met isn't asked now)
        if(!isNew || !(UndressSlotKnown(slot) || slot == UndressRedress) || to.Length == 0 || to != MyIdent()) return;
        if(slot == UndressRedress && dressedState == null) return;   // (nothing was taken off)
        if(!config.Enabled || SelfLalafell || Client.IsPvP) return;
        if((DateTime.UtcNow - remote.UndressAskedAt).TotalSeconds < 1) return;   // (not a stream of them)
        remote.UndressAskedAt = DateTime.UtcNow;
        remote.UndressWanted = slot;
    }

    /// <summary>Every frame: a pair's ask waiting - answered by their tick / "once", or the prompt.</summary>
    private void UpdateUndressConsent() {
        if(Objects.LocalPlayer is not { } self) { undressAsking = null; return; }
        var now = DateTime.UtcNow;
        foreach(var remote in remotes.Values) {
            if(remote.UndressWanted == 0) continue;
            // (over: they went, their hand's off you, or it's been a while)
            var handOnMe = remote.UndressWanted == UndressRedress;   // (dressing again: no hand needed)
            foreach(var h in remote.Hands) if(h is { Releasing: false } && h.Actor == self.Address) handOnMe = true;
            if(remote.Owner == 0 || !handOnMe || (now - remote.UndressAskedAt).TotalSeconds > 30) {
                if(undressAsking is { } was && was.Uid == remote.Uid) undressAsking = null;
                remote.UndressWanted = 0;
                continue;
            }
            if(undressDenied.TryGetValue(remote.Uid, out var until) && until > now) { remote.UndressWanted = 0; continue; }
            if(UndressWhitelisted(remote.Uid) || undressOnce.Remove(remote.Uid)) {
                var slot = remote.UndressWanted;
                remote.UndressWanted = 0;
                if(undressAsking is { } done && done.Uid == remote.Uid) undressAsking = null;
                if(slot == UndressRedress) RedressCommand();
                else TakeOff(slot, NameOf(remote.Owner));
                continue;
            }
            undressAsking ??= (remote.Uid, remote.UndressWanted);
        }
        if(undressAsking is { } asking && (!remotes.TryGetValue(asking.Uid, out var asker) || asker.UndressWanted == 0)) undressAsking = null;
        // (one question at a time: hands, the leash, then this)
        if(undressAsking != null && handsAsking.Length == 0 && leashAsking.Length == 0) DrawUndressPrompt();
    }

    private bool UndressWhitelisted(string uid) {
        foreach(var p in config.SyncPairs) if(p.Uid == uid) return p.UndressOk;
        return AutoPrefForUid(uid)?.UndressOk ?? config.DefUndressOk;
    }

    private void DrawUndressPrompt() {
        if(undressAsking is not { } asking || !remotes.TryGetValue(asking.Uid, out var remote) || remote.Owner == 0) return;
        var name = NameOf(remote.Owner);
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.Pos + viewport.Size / 2, ImGuiCond.Always, new Vector2(0.5f, 0.5f));
        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse;
        if(!ImGui.Begin("##undressprompt", flags)) { ImGui.End(); return; }
        ImGui.TextColored(new Vector4(1f, 0.6f, 0.85f, 1f), name);
        ImGui.SameLine(0, 4);
        ImGui.TextUnformatted(asking.Slot == UndressRedress ? "wants to put your clothes back on (what you wore before they came off)."
            : $"wants to take off your {UndressName(asking.Slot)} (Glamourer - /slappy redress puts it back).");
        ImGui.Spacing();
        var width = 120 * ImGuiHelpers.GlobalScale;
        var row = width * 3 + ImGui.GetStyle().ItemSpacing.X * 2;
        var free = ImGui.GetContentRegionAvail().X - row;
        if(free > 0) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + free / 2);
        if(ImGui.Button("Accept Always", new Vector2(width, 0))) {
            if(config.SyncPairs.FirstOrDefault(p => p.Uid == asking.Uid) is { } pair) pair.UndressOk = true;
            else if(AutoPrefMakeForUid(asking.Uid, name) is { } auto) auto.UndressOk = true;
            else undressOnce.Add(asking.Uid);
            Save();
            Log.Warning($"[undress] {name}: accepted always");
            undressAsking = null;
        }
        ImGui.SameLine();
        if(ImGui.Button("Accept Once", new Vector2(width, 0))) {
            undressOnce.Add(asking.Uid);
            Log.Warning($"[undress] {name}: accepted once");
            undressAsking = null;
        }
        ImGui.SameLine();
        if(ImGui.Button("Deny", new Vector2(width, 0))) {
            undressDenied[asking.Uid] = DateTime.UtcNow.AddSeconds(15);
            remote.UndressWanted = 0;
            Log.Warning($"[undress] {name}: denied");
            undressAsking = null;
        }
        ImGui.End();
    }
}
