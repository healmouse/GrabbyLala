using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Dalamud.Interface;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;

namespace GrabbySlappy;

// Auto pairs: people around you that another sync plugin (Lightless, Snowcloak, PlayerSync / Mare) syncs you with -
// a direct pair or a syncshell, either - are paired with you here too, for as long as you're near each other, if you
// both have "auto-pair" on. Nothing's added to your pairs list: the server matches you (each lists the other) and
// it ends when one of you leaves or turns it off. Hand holding and leashes still ask first (no whitelist for them).
public sealed partial class Plugin {
    // (each sync plugin's "who are you syncing around me" - their characters' addresses; Mare's offshoots all have it)
    private static readonly (string Name, string Gate)[] SyncPlugins = {
        ("Lightless", "LightlessSync.GetHandledAddresses"),
        ("Snowcloak", "Snowcloak.GetHandledAddresses"),
        ("PlayerSync", "MareSynchronos.GetHandledAddresses"),
        ("PlayerSync", "MareSempiterne.GetHandledAddresses"),
        ("PlayerSync", "PlayerSync.GetHandledAddresses"),
    };

    private readonly HashSet<nint> autoHandled = new();          // the characters around you some sync plugin syncs
    private readonly HashSet<string> autoPairUids = new();       // auto pairs now (the server says)
    private readonly List<string> autoFound = new();             // which sync plugins answered
    private readonly Dictionary<string, (nint Address, string Name)> autoNearby = new();   // synced around you: hash -> who
    private DateTime autoAskedAt;
    private string autoSent = string.Empty;

    private volatile HashSet<nint> autoHandledFound = new();     // (asked in the game's update - see below)
    private volatile List<string> autoFoundNow = new();
    private DateTime autoQueriedAt;

    /// <summary>The game's update (its main loop): the sync plugins asked who they sync around you - they only answer
    /// there (PlayerSync gives an empty list anywhere else).</summary>
    // (debug) the bone update should run once a game frame: twice (or none) and the hands, eased per run, could shake
    private int renderFrameAtTick, oddTicks, oddTwice, oddNone;
    private DateTime oddSaidAt;
    private void CheckBoneUpdatesPerFrame() {
        var runs = renderFrame - renderFrameAtTick;
        renderFrameAtTick = renderFrame;
        if(!LoggingOn) return;
        if(runs > 1) { oddTicks++; oddTwice++; } else if(runs == 0) { oddTicks++; oddNone++; }
        if(oddTicks > 0 && (DateTime.UtcNow - oddSaidAt).TotalSeconds > 10) {
            oddSaidAt = DateTime.UtcNow;
            Log.Warning($"[frames] bone update not once a frame in the last 10 s: {oddTwice} frames twice or more, {oddNone} frames none");
            oddTicks = oddTwice = oddNone = 0;
        }
    }

    private void OnFrameworkUpdate(Dalamud.Plugin.Services.IFramework framework) {
        EnsurePhoneMouse();   // (the selfie's right mouse button kept from the game: put on from the window's own thread)
        FightKeysTick();      // (a fight's keys: read, and kept from the game, before it reads them)
        CheckBoneUpdatesPerFrame();
        try {
            if(!config.AutoPair || sync == null || (DateTime.UtcNow - autoQueriedAt).TotalSeconds < 2) return;
            autoQueriedAt = DateTime.UtcNow;
            var found = new HashSet<nint>();
            var names = new List<string>();
            if(!Client.IsGPosing)
                foreach(var (name, gate) in SyncPlugins) {
                    try {
                        var addresses = Interface.GetIpcSubscriber<List<nint>>(gate).InvokeFunc();
                        if(addresses == null) continue;
                        if(!names.Contains(name)) names.Add(name);
                        foreach(var a in addresses) if(a != 0) found.Add(a);
                    } catch(Exception) { }   // (not installed / not ready / an older version without it)
                }
            autoHandledFound = found;
            autoFoundNow = names;
        } catch(Exception ex) { Log.Warning($"[auto] asking the sync plugins failed ({ex.Message})"); }
    }

    /// <summary>Every couple of seconds: who the other sync plugins sync around you - sent to the server (their hashes).</summary>
    private void UpdateAutoPairs() {
        if(sync == null || syncUid.Length == 0) return;
        if((DateTime.UtcNow - autoAskedAt).TotalSeconds < 2) return;
        autoAskedAt = DateTime.UtcNow;
        autoHandled.Clear();
        autoFound.Clear();
        if(config.AutoPair) {
            foreach(var a in autoHandledFound) autoHandled.Add(a);
            autoFound.AddRange(autoFoundNow);
        }
        // their hashes (players only - the same as pairs find each other by)
        var idents = new SortedSet<string>(StringComparer.Ordinal);
        var paused = config.SyncPairs.Where(p => p.Paused && syncPeers.TryGetValue(p.Uid, out var pp) && pp.Ident.Length > 0).Select(p => syncPeers[p.Uid].Ident).ToHashSet();
        foreach(var pref in config.AutoPairPrefs) if(pref.Paused) paused.Add(pref.Ident);   // (auto pairs you paused)
        autoNearby.Clear();
        if(autoHandled.Count > 0)
            foreach(var obj in Objects) {
                if(obj.ObjectKind != ObjectKind.Pc || obj is not IPlayerCharacter pc || !autoHandled.Contains(obj.Address)) continue;
                var ident = CharacterIdent(pc.Name.TextValue, pc.HomeWorld.RowId);
                autoNearby[ident] = (obj.Address, pc.Name.TextValue);
                if(!paused.Contains(ident)) idents.Add(ident);   // (paused: not this way either)
                if(idents.Count >= 100) break;
            }
        var message = "{\"t\":\"auto\",\"idents\":[" + string.Join(',', idents.Select(i => $"\"{i}\"")) + "]}";
        if(message == autoSent) return;
        autoSent = message;
        sync.Send(message);
        Log.Warning($"[auto] {idents.Count} synced through {(autoFound.Count > 0 ? string.Join(" / ", autoFound) : "nothing")} around you - sent");
    }

    private void ReceiveAutoPairs(JsonElement root) {
        autoPairUids.Clear();
        if(root.TryGetProperty("uids", out var uids) && uids.ValueKind == JsonValueKind.Array)
            foreach(var u in uids.EnumerateArray())
                if(u.ValueKind == JsonValueKind.String && u.GetString() is { Length: 10 } uid) {
                    autoPairUids.Add(uid);
                    Peer(uid).Online = true;
                }
        Log.Warning($"[auto] {autoPairUids.Count} auto pair(s) now");
    }

    /// <summary>Only an auto pair (not in your pairs list).</summary>
    private bool AutoOnly(string uid) => autoPairUids.Contains(uid) && !config.SyncPairs.Any(p => p.Uid == uid);

    /// <summary>An auto pair's character counts only if a sync plugin of yours really syncs it right now (not just
    /// anyone saying they're them).</summary>
    private bool AutoCharacterOk(string uid, nint owner) => !AutoOnly(uid) || autoHandled.Contains(owner);

    private void SayAutoOff() {
        autoPairUids.Clear();
        autoSent = string.Empty;
        autoAskedAt = default;
    }

    /// <summary>(Settings, under "Connect to sync":) the toggle, and which sync plugins were found.</summary>
    private bool DrawAutoPairToggle() {
        var changed = false;
        if(ImGui.Checkbox("Auto-pair with sync plugin pairs around you", ref config.AutoPair)) { changed = true; SayAutoOff(); }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip("People around you that Lightless, Snowcloak or PlayerSync syncs you with (a pair or a syncshell)\n" +
                "are paired here too, while you're near each other - if they have this on as well.\n" +
                "Not added to your pairs list. Hand holding and leashes still ask first.");
        if(!config.AutoPair) return changed;
        ImGui.SameLine();
        ImGui.TextDisabled(autoFound.Count > 0 ? $"({string.Join(", ", autoFound.Distinct())})" : "(no sync plugin found)");
        return changed;
    }

    private AutoPairPref? AutoPrefFor(string ident) => ident.Length == 0 ? null : config.AutoPairPrefs.FirstOrDefault(p => p.Ident == ident);

    private AutoPairPref AutoPrefMake(string ident, string name) {
        var pref = AutoPrefFor(ident);
        if(pref == null) { config.AutoPairPrefs.Add(pref = new AutoPairPref { Ident = ident, HandsOk = config.DefHandsOk, LeashOk = config.DefLeashOk, CarryOk = config.DefCarryOk, KissOk = config.DefKissOk, UndressOk = config.DefUndressOk, DpsOk = config.DefDpsOk, TouchOk = config.DefTouchOk }); if(config.AutoPairPrefs.Count > 500) config.AutoPairPrefs.RemoveAt(0); }
        if(name.Length > 0) pref.Name = name;
        return pref;
    }

    /// <summary>An auto pair's own choices (their character's), if they're one - null otherwise.</summary>
    private AutoPairPref? AutoPrefForUid(string uid) =>
        AutoOnly(uid) && syncPeers.TryGetValue(uid, out var peer) ? AutoPrefFor(peer.Ident) : null;

    /// <summary>(The consent prompt's Accept Always, for an auto pair:) their choices, made if need be.</summary>
    private AutoPairPref? AutoPrefMakeForUid(string uid, string name) =>
        AutoOnly(uid) && syncPeers.TryGetValue(uid, out var peer) && peer.Ident.Length > 0 ? AutoPrefMake(peer.Ident, name) : null;

    /// <summary>The auto pairs' rows: who (click: target them), on or paused, their settings, pause / resume.</summary>
    private List<(string Ident, string Name, nint Address, bool Paused)> AutoRows() {
        var rows = new List<(string, string, nint, bool)>();
        var seen = new HashSet<string>();
        foreach(var uid in autoPairUids) {
            if(!AutoOnly(uid) || !syncPeers.TryGetValue(uid, out var peer) || peer.Ident.Length == 0 || !seen.Add(peer.Ident)) continue;
            var at = byIdent.TryGetValue(peer.Ident, out var a) ? a : 0;
            var name = autoNearby.TryGetValue(peer.Ident, out var near) ? near.Name : at != 0 ? NameOf(at) : AutoPrefFor(peer.Ident)?.Name ?? "someone nearby";
            rows.Add((peer.Ident, name, at, false));
        }
        // (paused ones still around - to resume)
        foreach(var pref in config.AutoPairPrefs)
            if(pref.Paused && autoNearby.TryGetValue(pref.Ident, out var near) && seen.Add(pref.Ident)) rows.Add((pref.Ident, near.Name, near.Address, true));
        rows.Sort((x, y) => string.Compare(x.Item2, y.Item2, StringComparison.OrdinalIgnoreCase));
        return rows;
    }

    /// <summary>(Settings, under the pairs:) "Auto-Pairs" - a drop-down list of them, like your pairs.</summary>
    private bool DrawAutoPairs() {
        var changed = false;
        if(!config.AutoPair) return changed;
        var rows = AutoRows();
        ImGui.Spacing();
        if(!ImGui.CollapsingHeader($"Auto-Pairs ({rows.Count(r => !r.Paused)})###autopairs")) return changed;
        if(rows.Count == 0) { ImGui.TextDisabled("Nobody synced with you around who has auto-pair on."); return changed; }
        const int shown = 8;
        var scroll = rows.Count > shown;
        var rowHeight = ImGui.GetFrameHeight() + ImGui.GetStyle().CellPadding.Y * 2;
        var flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit | (scroll ? ImGuiTableFlags.ScrollY : ImGuiTableFlags.None);
        if(!ImGui.BeginTable("##autopairs", 3, flags, new Vector2(layoutWidth > 0 ? layoutWidth : 400, scroll ? rowHeight * shown : 0))) return changed;
        ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthFixed, 200 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthStretch);
        foreach(var (ident, name, address, paused) in rows) {
            ImGui.PushID(ident);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            // their name: click - they're your target
            if(ImGui.Selectable(name, false, ImGuiSelectableFlags.None, new Vector2(0, ImGui.GetFrameHeight())) && address != 0)
                foreach(var obj in Objects) if(obj.Address == address) { Targets.Target = obj; break; }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Target them");
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            if(paused) ImGui.TextColored(new Vector4(1f, 0.75f, 0.35f, 1f), "Paused");
            else ImGui.TextColored(new Vector4(0.5f, 1f, 0.5f, 1f), "Online");
            ImGui.TableNextColumn();
            // (the buttons over at the right: settings, pause / resume)
            var buttons = IconButtonWidth(FontAwesomeIcon.Cog) + IconButtonWidth(FontAwesomeIcon.Pause) + ImGui.GetStyle().ItemSpacing.X;
            var from = ImGui.GetCursorPosX();
            ImGui.SetCursorPosX(MathF.Max(from, from + ImGui.GetContentRegionAvail().X - buttons));
            if(IconButton("settings", FontAwesomeIcon.Cog)) ImGui.OpenPopup("##autosettings");
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Settings for them");
            if(ImGui.BeginPopup("##autosettings")) {
                var pref = AutoPrefMake(ident, name);
                if(ImGui.Checkbox("Hands", ref pref.HandsOk)) changed = true;
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("Walking hand in hand with them without being asked.");
                if(ImGui.Checkbox("Leash", ref pref.LeashOk)) changed = true;
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("They can put you on their leashes without you being asked.");
                if(ImGui.Checkbox("Carry", ref pref.CarryOk)) changed = true;
                if(ImGui.Checkbox("Kiss", ref pref.KissOk)) changed = true;
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("They can pick you up and carry you without you being asked.");
                if(ImGui.Checkbox("Undress", ref pref.UndressOk)) changed = true;
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("They can take your clothes off (their undress key, a hand on you) without you being asked.\nOff: you're asked each time. /slappy redress puts everything back.");
                if(ImGui.Checkbox("DPS", ref pref.DpsOk)) changed = true;
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("They can use DPS with your spots (/slappy pussy, butthole, mouth) without you being asked.\nOff: you're asked each time.");
                if(ImGui.Checkbox("Touch", ref pref.TouchOk)) changed = true;
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("Their grabs and slaps on you. Off: they don't land on you on your screen\n(hand holding and leashes still ask as ever).");
                ImGui.EndPopup();
            }
            ImGui.SameLine();
            if(IconButton("pause", paused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause)) {
                AutoPrefMake(ident, name).Paused = !paused;
                changed = true;
                autoAskedAt = default;   // (the server told straight away)
            }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip(paused ? "Resume: auto-paired again." : "Pause: not auto-paired with them (they see nothing of yours, you nothing of theirs).");
            ImGui.PopID();
        }
        ImGui.EndTable();
        return changed;
    }
}
