using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;

namespace GrabbySlappy;

/// <summary>Someone you added by their sync code.</summary>
[Serializable]
/// <summary>Your choices for one auto pair (by their character - kept for next time you meet).</summary>
public sealed class AutoPairPref {
    public string Ident = string.Empty;  // their character's hash
    public string Name = string.Empty;   // (as last seen - for the list)
    public bool Paused;                  // not auto-paired with them
    public bool HandsOk;                 // whitelisted for walking hand in hand (no asking) - like a pair's
    public bool LeashOk;                 // whitelisted to put you on their leashes (no asking) - like a pair's
    public bool KissOk;                  // whitelisted to kiss you (no asking)
    public bool CarryOk;                 // whitelisted to pick you up and carry you (no asking)
    public bool TouchOk = true;          // their grabs and slaps on you are shown (off: not - their hand holding / leash asks as ever)
    public bool UndressOk;               // they can take your clothes off (the undress key) without you being asked
    public bool DpsOk;                   // DPS with you (their /slappy pussy | butthole | mouth) without you being asked
}

/// <summary>One of your characters' sync: its own secret (its own code) and its own pairs.</summary>
[Serializable]
public sealed class CharacterSync {
    public string Key = string.Empty;
    public List<SyncPair> Pairs = new();
}

/// <summary>A character's sync code as first seen - and when last.</summary>
[Serializable]
public sealed class CodePin {
    public string Uid = string.Empty;
    public DateTime Seen;
}

public sealed class SyncPair {
    public string Uid = string.Empty;
    public string Note = string.Empty;
    public bool HandsOk;                 // whitelisted for walking hand in hand (your yes - they still give theirs)
    public bool LeashOk;
    public bool KissOk;                  // whitelisted to kiss you (no asking)
    public bool CarryOk;                 // whitelisted to pick you up and carry you (no asking)
    public bool TouchOk = true;          // their grabs and slaps on you are shown (off: not)
    public bool UndressOk;               // they can take your clothes off (the undress key) without you being asked
    public bool DpsOk;                   // DPS with you (their /slappy pussy | butthole | mouth) without you being asked
    public bool Paused;                  // paused: not paired for now (the server isn't told about them) - kept in the list                 // whitelisted to put you on their leashes (yours only - not both ways)
}

/// <summary>
/// Sync: a connection to the relay server. Players who add each other's sync code are paired; the server tells each
/// one when the other is connected and where (only to pairs), and passes on what each one's hands hold (RemoteHands.cs).
/// </summary>
public sealed partial class Plugin {
    internal const string DefaultSyncServer = "wss://sync.slappygrabby.top/ws";

    private SyncClient? sync;
    private string syncUid = string.Empty;                       // ours, from the server
    private string syncProblem = string.Empty;
    private readonly Dictionary<string, PeerInfo> syncPeers = new();
    private string lastHere = string.Empty;
    private DateTime hereAt, hereSentAt, identsAt;
    private readonly HashSet<string> badStateSaid = new();

    private sealed class PeerInfo {
        public bool Online;
        public string Ident = string.Empty, Zone = string.Empty;
    }

    /// <summary>Every frame (UI thread): connect / disconnect as the setting says, handle what the server sent.</summary>
    private void UpdateSync() {
        if(!config.SyncEnabled) {
            if(sync != null) StopSync();
            return;
        }
        // (the code is the character's: none logged in - not connected; another one - their own code and pairs)
        var character = LocalCharacterId();
        if(character == 0) { if(sync != null) StopSync(); return; }
        if(SwitchSyncCharacter(character) && sync != null) StopSync();
        if(sync == null) {
            if(string.IsNullOrEmpty(config.SyncKey)) { config.SyncKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)); Save(); }
            sync = new SyncClient();
            sync.Start(string.IsNullOrWhiteSpace(config.SyncServer) ? DefaultSyncServer : config.SyncServer.Trim(), config.SyncKey);
        }
        // who's who around you (synced pairs found among the players here) - always, not only once their hands come
        if((DateTime.UtcNow - identsAt).TotalSeconds > 0.25) { identsAt = DateTime.UtcNow; RefreshIdents(); }
        var handled = 0;
        while(handled++ < 200 && sync.Inbox.TryDequeue(out var message)) HandleSync(message);
        UpdateAutoPairs();
        UpdateRemotes();
        SendHands();
        // where we are: now and then, and whenever it changes
        // (and again every 30 s unchanged: the server takes zone / character changes only so often - one it didn't take
        // goes in then. Not while loading: you're still who / where you were)
        if(syncUid.Length > 0 && Objects.LocalPlayer != null && (DateTime.UtcNow - hereAt).TotalSeconds > 1) {
            hereAt = DateTime.UtcNow;
            var here = HereMessage();
            if(here != lastHere || (DateTime.UtcNow - hereSentAt).TotalSeconds > 30) {
                if(here != lastHere) Log.Warning($"[sync] you are here: {here}");
                lastHere = here;
                hereSentAt = DateTime.UtcNow;
                sync.Send(here);
            }
        }
    }

    /// <summary>The character logged in (its content id - the same across renames / world visits); 0: none.</summary>
    private static unsafe ulong LocalCharacterId() {
        if(Objects.LocalPlayer == null) return 0;
        var state = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState.Instance();
        return state != null && state->IsLoaded ? state->ContentId : 0;
    }

    /// <summary>The sync code and pairs of this character in config.SyncKey / SyncPairs (the last one's put away) -
    /// true if they changed. The first character you log in with keeps the code from before codes were per character.</summary>
    private bool SwitchSyncCharacter(ulong character) {
        if(config.SyncOwner == character) return false;
        if(config.SyncOwner == 0) {
            config.SyncOwner = character;
            Save();
            Log.Warning("[sync] this character keeps the sync code from before (codes are per character now)");
            return false;
        }
        config.CharacterSyncs[config.SyncOwner.ToString()] = new CharacterSync { Key = config.SyncKey, Pairs = config.SyncPairs };
        var mine = config.CharacterSyncs.TryGetValue(character.ToString(), out var kept) ? kept : new CharacterSync();
        config.CharacterSyncs.Remove(character.ToString());
        config.SyncKey = mine.Key;
        config.SyncPairs = mine.Pairs ?? new List<SyncPair>();
        config.SyncOwner = character;
        Save();
        Log.Warning($"[sync] another character - its own sync code ({config.SyncPairs.Count} pairs)");
        return true;
    }

    /// <summary>A pair says they're this character: taken if it's the code first seen on them (or one you added after
    /// removing that one) - else not (someone else claiming to be them), said once.</summary>
    private string PinnedIdent(string uid, string ident) {
        if(ident.Length == 0 || uid.Length == 0) return ident;
        // (nobody else is your own character: a pair saying so isn't taken - their hands would be drawn as yours)
        if(ident == MyIdent()) {
            if(pinSaid.Add(uid + ident)) Log.Warning($"[sync] {uid} says they're your own character - not taken");
            return string.Empty;
        }
        var now = DateTime.UtcNow;
        if(config.CodePins.TryGetValue(ident, out var pin) && pin.Uid != uid && (now - pin.Seen).TotalDays < PinDays) {
            // (a friend's new code: you added the new one and the old one isn't in your list any more)
            var added = config.SyncPairs.Any(p => p.Uid == uid) && !config.SyncPairs.Any(p => p.Uid == pin.Uid);
            if(!added) {
                if(pinSaid.Add(uid + ident)) {
                    Log.Warning($"[sync] {uid} says they're a character first seen with another code ({pin.Uid}) - not taken");
                    Chat.Print("[Slappy & Grabby] Someone claimed to be a character that has a different sync code - ignored.");
                }
                return string.Empty;
            }
        }
        if(pin == null || pin.Uid != uid || (now - pin.Seen).TotalDays > 1) {
            config.CodePins[ident] = new CodePin { Uid = uid, Seen = now };
            if(config.CodePins.Count > 3000)
                foreach(var old in config.CodePins.OrderBy(p => p.Value.Seen).Take(500).Select(p => p.Key).ToList()) config.CodePins.Remove(old);
            Save();
        }
        return ident;
    }

    private const double PinDays = 90;   // (a character not seen this long: their code may be claimed afresh)
    private readonly HashSet<string> pinSaid = new();

    private void StopSync() {
        DropAllRemotes();
        lastSentState = string.Empty;
        sync?.Dispose();
        sync = null;
        syncUid = string.Empty;
        lastHere = string.Empty;
        syncPeers.Clear();
    }

    /// <summary>Whose messages are taken: a pair of yours that isn't paused - or, with auto-pair on, whoever the server
    /// pairs you with. (The server only passes pairs' on; this is your own side's check.)</summary>
    private bool TakenFrom(string uid) {
        if(uid.Length == 0) return false;
        foreach(var pair in config.SyncPairs) if(pair.Uid == uid) return !pair.Paused;
        return config.AutoPair;
    }

    private void HandleSync(string text) {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text); } catch(JsonException) { return; }
        using(doc) {
            var root = doc.RootElement;
            if(root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("t", out var t)) return;
            switch(t.GetString()) {
                case "_closed":
                    Log.Warning("[sync] disconnected");
                    DropAllRemotes();
                    lastSentState = string.Empty;
                    syncUid = string.Empty;
                    lastHere = string.Empty;
                    foreach(var peer in syncPeers.Values) peer.Online = false;
                    SayAutoOff();
                    break;
                case "welcome":
                    syncUid = Str(root, "uid");
                    Log.Warning($"[sync] connected as {syncUid}");
                    syncProblem = string.Empty;
                    if(sync != null) sync.Status = "Connected";
                    lastSentState = string.Empty;   // (what you hold goes out again)
                    SayAutoOff();                   // (and who you're synced with around you)
                    SendPairs();
                    break;
                case "pairs":
                    if(root.TryGetProperty("pairs", out var pairs) && pairs.ValueKind == JsonValueKind.Array)
                        foreach(var pair in pairs.EnumerateArray()) {
                            var uid = Str(pair, "uid");
                            if(uid.Length == 0) continue;
                            var peer = Peer(uid);
                            peer.Online = pair.TryGetProperty("online", out var on) && on.ValueKind == JsonValueKind.True;
                            Log.Warning($"[sync] pair {uid}: {(peer.Online ? "online" : "offline")}");
                        }
                    break;
                case "here": {
                    if(!TakenFrom(Str(root, "from"))) break;
                    var peer = Peer(Str(root, "from"));
                    peer.Online = true;
                    var ident = PinnedIdent(Str(root, "from"), Str(root, "ident"));
                    var zone = Str(root, "zone");
                    RefreshIdents();
                    if(ident != peer.Ident || zone != peer.Zone)
                        Log.Warning($"[sync] pair {Str(root, "from")} is here: zone {zone}, character {(ident.Length == 0 ? "unknown" : byIdent.ContainsKey(ident) ? "around you" : "not around you")}");
                    peer.Ident = ident;
                    peer.Zone = zone;
                    break;
                }
                case "gone":
                    Log.Warning($"[sync] pair {Str(root, "from")} went offline");
                    if(syncPeers.TryGetValue(Str(root, "from"), out var left)) { left.Online = false; left.Zone = string.Empty; }
                    DropRemote(Str(root, "from"));
                    break;
                case "state":
                    // (a pair's state that doesn't read right - an old / changed / broken client: skipped, said once)
                    if(!TakenFrom(Str(root, "from"))) break;
                    try { ReceiveState(Str(root, "from"), root); }
                    catch(Exception ex) when(ex is InvalidOperationException or FormatException or ArgumentException or OverflowException or KeyNotFoundException) {
                        if(badStateSaid.Add(Str(root, "from"))) Log.Warning($"[sync] pair {Str(root, "from")} sent something unreadable - skipped ({ex.Message})");
                    }
                    break;
                case "autopairs":
                    ReceiveAutoPairs(root);
                    break;
                case "error":
                    syncProblem = Str(root, "msg");
                    Log.Warning($"[sync] server says: {syncProblem}");
                    break;
            }
        }
    }

    internal float layoutLeft, layoutWidth;   // (the settings window's: what its rows line up to - SettingsWindow.LayoutWidth)

    private float IconButtonWidth(FontAwesomeIcon icon) {
        ImGui.PushFont(UiBuilder.IconFont);
        var width = ImGui.CalcTextSize(icon.ToIconString()).X;
        ImGui.PopFont();
        return width + ImGui.GetStyle().FramePadding.X * 2;
    }

    /// <summary>The pairs table at its natural width (code, note, status, the three buttons with a gap before the bin).</summary>
    private float PairsNaturalWidth() {
        var style = ImGui.GetStyle();
        var scale = Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        var status = MathF.Max(ImGui.CalcTextSize("Offline").X, ImGui.CalcTextSize("Paused").X);
        var buttons = IconButtonWidth(FontAwesomeIcon.Cog) + IconButtonWidth(FontAwesomeIcon.Pause) + IconButtonWidth(FontAwesomeIcon.Trash) + style.ItemSpacing.X + 12 * scale + 12 * scale;
        var scrollbar = config.SyncPairs.Count > 15 ? style.ScrollbarSize : 0;
        return ImGui.CalcTextSize("XXXXX-XXXXX").X + 150 * scale + status + buttons + style.CellPadding.X * 8 + scrollbar;
    }

    /// <summary>(The settings window's width:) the sync section's widest row at its natural size.</summary>
    internal float SyncLayoutWidth() {
        var style = ImGui.GetStyle();
        var scale = Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        var width = ImGui.GetFrameHeight() + style.ItemInnerSpacing.X + ImGui.CalcTextSize("Connect to sync").X;
        if(!config.SyncEnabled) return width;
        var auto = ImGui.GetFrameHeight() + style.ItemInnerSpacing.X + ImGui.CalcTextSize("Auto-pair with sync plugin pairs around you").X;
        if(config.AutoPair) auto += style.ItemSpacing.X + ImGui.CalcTextSize(autoFound.Count > 0 ? $"({string.Join(", ", autoFound.Distinct())})" : "(no sync plugin found)").X;
        width = MathF.Max(width, auto);
        width = MathF.Max(width, 140 * scale + style.ItemSpacing.X + ImGui.CalcTextSize("Add pair").X + style.FramePadding.X * 2);
        if(config.SyncPairs.Count > 0) width = MathF.Max(width, PairsNaturalWidth());
        return width;
    }

    /// <summary>The pairs' table: past 15 of them, 15 rows high with a scroll bar (not on down off the screen).</summary>
    private bool PairsTable() {
        const int shown = 15;
        var scroll = config.SyncPairs.Count > shown;
        var rowHeight = ImGui.GetFrameHeight() + ImGui.GetStyle().CellPadding.Y * 2;
        var flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit | (scroll ? ImGuiTableFlags.ScrollY : ImGuiTableFlags.None);
        return ImGui.BeginTable("##pairs", 4, flags, new Vector2(layoutWidth > 0 ? layoutWidth : PairsNaturalWidth(), scroll ? rowHeight * shown : 0));
    }

    /// <summary>A small button with an icon (FontAwesome) on it - tinted, if a colour's given.</summary>
    private static bool IconButton(string id, Dalamud.Interface.FontAwesomeIcon icon, Vector4? tint = null) {
        ImGui.PushFont(Dalamud.Interface.UiBuilder.IconFont);
        if(tint is { } colour) ImGui.PushStyleColor(ImGuiCol.Text, colour);
        var clicked = ImGui.Button($"{icon.ToIconString()}##{id}");
        if(tint != null) ImGui.PopStyleColor();
        ImGui.PopFont();
        return clicked;
    }

    private PeerInfo Peer(string uid) {
        if(!syncPeers.TryGetValue(uid, out var peer)) syncPeers[uid] = peer = new PeerInfo();
        return peer;
    }

    // (text from the server / pairs: at most this long - an ident, a code, a key; nothing longer is ever sent)
    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: <= 200 } text ? text : string.Empty;

    private void SendPairs() {
        if(sync == null || syncUid.Length == 0) return;
        var uids = string.Join(",", config.SyncPairs.Where(p => !p.Paused).Select(p => "\"" + p.Uid + "\""));
        sync.Send("{\"t\":\"pairs\",\"uids\":[" + uids + "]}");
    }

    /// <summary>Who we are (a hash of the character, so pairs can find us among the players around them) and where.</summary>
    private string HereMessage() {
        var me = Objects.LocalPlayer;
        var ident = me == null ? string.Empty : CharacterIdent(me.Name.TextValue, me.HomeWorld.RowId);
        var zone = me == null ? string.Empty : $"{me.CurrentWorld.RowId}:{Client.TerritoryType}";
        return "{\"t\":\"here\",\"ident\":\"" + ident + "\",\"zone\":\"" + zone + "\"}";
    }

    internal static string CharacterIdent(string name, uint homeWorld) {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"slappygrabby-char:{name}@{homeWorld}"));
        return Convert.ToHexString(hash, 0, 12);
    }

    private static string FormatUid(string uid) => uid.Length == 10 ? uid[..5] + "-" + uid[5..] : uid;

    private static string CleanUid(string text) {
        var clean = new string(text.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        return clean.Length == 10 && clean.All(c => c is (>= 'A' and <= 'Z') or (>= '2' and <= '9')) && !clean.Contains('O') && !clean.Contains('I')
            ? clean : string.Empty;
    }

    // ------------------------------------------------------------------ the settings section

    private string addPairText = string.Empty;
    private string addPairProblem = string.Empty;

    /// <summary>(Dev window:) how walking with pairs works - toggles, sliders, the server.</summary>
    private bool DrawSyncDevSettings() {
        var changed = false;
        if(ImGui.Checkbox("Follow a pair who leads me by the hand", ref config.FollowWhenLed)) changed = true;
        if(ImGui.IsItemHovered()) ImGui.SetTooltip("When a pair holding your hand walks off, your game follows them (/follow).");
        if(ImGui.Checkbox("Walk with a pair who leads me by the hand (instead of /follow)", ref config.WalkWithPair)) changed = true;
        if(ImGui.IsItemHovered()) ImGui.SetTooltip("A pair leading you by the hand: your character walks beside them, through the game's own movement input.");
        if(ImGui.Checkbox("Slow-walk while holding hands", ref config.WalkWhenHolding)) changed = true;
        if(ImGui.IsItemHovered()) ImGui.SetTooltip("Holding someone's hand: your walk toggle goes on (back as it was once you let go).");
        var width = 200 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        var trail = config.LeadTrail * 100f;
        ImGui.SetNextItemWidth(width);
        if(ImGui.SliderFloat("Trail behind", ref trail, 0f, 100f, "%.0f%%")) { config.LeadTrail = trail / 100f; changed = true; }
        if(ImGui.IsItemHovered()) ImGui.SetTooltip("How far someone you lead by the hand walks behind your shoulder, once they've got going.");
        var start = config.LeadStart * 100f;
        ImGui.SetNextItemWidth(width);
        if(ImGui.SliderFloat("Catch up start", ref start, 0f, 100f, "%.0f%%")) { config.LeadStart = start / 100f; changed = true; }
        if(ImGui.IsItemHovered()) ImGui.SetTooltip("The trail and drag they start with as you set off.");
        ImGui.SetNextItemWidth(width);
        if(ImGui.SliderFloat("Catch up time", ref config.LeadSettle, 0.2f, 8f, "%.1f s")) changed = true;
        if(ImGui.IsItemHovered()) ImGui.SetTooltip("How long they take to ease from the catch up start to the trail / drag.");
        var drag = config.LeadDrag * 100f;
        ImGui.SetNextItemWidth(width);
        if(ImGui.SliderFloat("Drag", ref drag, 0f, 100f, "%.0f%%")) { config.LeadDrag = drag / 100f; changed = true; }
        if(ImGui.IsItemHovered()) ImGui.SetTooltip("How sluggishly they take your steps.");
        if(ImGui.Checkbox("Pairs walking with me: their real character (held and placed - no copy)", ref config.RealPairs)) changed = true;
        ImGui.BeginDisabled(config.RealPairs);
        if(ImGui.Checkbox("Show a pair I lead as a copy (smooth)", ref config.PairCopies)) changed = true;
        ImGui.EndDisabled();
        if(ImGui.Checkbox("Keep facing while walking (strafe / backpedal)", ref config.MatchFacing)) changed = true;
        ImGui.Spacing();
        ImGui.TextDisabled("Server");
        ImGui.SetNextItemWidth(-1);
        if(ImGui.InputTextWithHint("##syncserver", DefaultSyncServer, ref config.SyncServer, 200)) changed = true;
        if(ImGui.Button("Reconnect")) StopSync();
        return changed;
    }

    /// <summary>(Settings:) connecting, your code, your pairs.</summary>
    private bool DrawSyncSettings() {
        var changed = false;
        if(ImGui.Checkbox("Connect to sync", ref config.SyncEnabled)) changed = true;
        if(ImGui.IsItemHovered()) ImGui.SetTooltip("Connects to the Slappy & Grabby server, so the people you pair with see your grabs, leashes and phone - and you theirs.\nOff: only you see what you do.");
        if(config.SyncEnabled) changed |= DrawAutoPairToggle();
        if(walkProblem.Length > 0) ImGui.TextColored(new System.Numerics.Vector4(1f, 0.5f, 0.4f, 1f), walkProblem);
        if(!config.SyncEnabled) {
            ImGui.TextDisabled("Not connected.");
            return changed;
        }
        var status = sync?.Status ?? "Waiting for your character";
        var good = status == "Connected";
        ImGui.TextColored(good ? new Vector4(0.5f, 1f, 0.5f, 1f) : new Vector4(1f, 0.8f, 0.4f, 1f), status);
        if(syncProblem.Length > 0) ImGui.TextColored(new Vector4(1f, 0.5f, 0.5f, 1f), syncProblem);

        ImGui.TextUnformatted("Your sync code:");
        if(ImGui.IsItemHovered()) ImGui.SetTooltip("This character's code - each of your characters has its own, and its own pairs.");
        ImGui.SameLine();
        if(syncUid.Length > 0) {
            ImGui.TextColored(new Vector4(1f, 0.6f, 0.85f, 1f), FormatUid(syncUid));
            ImGui.SameLine();
            if(ImGui.SmallButton("Copy##synccode")) ImGui.SetClipboardText(FormatUid(syncUid));
        } else ImGui.TextDisabled("(after connecting)");

        ImGui.SetNextItemWidth(140 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
        var enter = ImGui.InputTextWithHint("##addpair", "XXXXX-XXXXX", ref addPairText, 16, ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SameLine();
        if(ImGui.IsItemHovered()) ImGui.SetTooltip("A friend's sync code. You both add each other's code - paired only once both have.");
        if(ImGui.Button("Add pair") || enter) {
            var uid = CleanUid(addPairText);
            if(uid.Length == 0) addPairProblem = "That isn't a sync code (10 letters / digits).";
            else if(uid == syncUid) addPairProblem = "That's your own code.";
            else if(config.SyncPairs.Any(p => p.Uid == uid)) addPairProblem = "Already added.";
            else if(config.SyncPairs.Count >= 200) addPairProblem = "That's the most pairs (200).";
            else {
                config.SyncPairs.Add(new SyncPair { Uid = uid, HandsOk = config.DefHandsOk, LeashOk = config.DefLeashOk, CarryOk = config.DefCarryOk, KissOk = config.DefKissOk, UndressOk = config.DefUndressOk, DpsOk = config.DefDpsOk, TouchOk = config.DefTouchOk });   // (starting from your defaults: the cog's Consent tab)
                addPairText = addPairProblem = string.Empty;
                changed = true;
                SendPairs();
            }
        }
        if(addPairProblem.Length > 0) ImGui.TextColored(new Vector4(1f, 0.5f, 0.5f, 1f), addPairProblem);

        // your pairs (added by code) - a drop-down, open to start with
        ImGui.Spacing();
        var pairsOpen = ImGui.CollapsingHeader($"Direct Pairs ({config.SyncPairs.Count})###directpairs", ImGuiTreeNodeFlags.DefaultOpen);
        if(!pairsOpen) {
        } else if(config.SyncPairs.Count == 0) {
            ImGui.TextDisabled("No pairs yet.");
        } else if(PairsTable()) {
            ImGui.TableSetupColumn("Code", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("Note", ImGuiTableColumnFlags.WidthFixed, 150 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthStretch);   // (the buttons - the trash can at the far right)
            SyncPair? remove = null;
            foreach(var pair in config.SyncPairs) {
                ImGui.PushID(pair.Uid);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(FormatUid(pair.Uid));
                ImGui.TableNextColumn();
                ImGui.SetNextItemWidth(150 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
                if(ImGui.InputTextWithHint("##note", "name / note", ref pair.Note, 40)) changed = true;
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                syncPeers.TryGetValue(pair.Uid, out var peer);
                if(pair.Paused) {
                    ImGui.TextColored(new Vector4(1f, 0.75f, 0.35f, 1f), "Paused");
                } else if(peer is { Online: true }) {
                    ImGui.TextColored(new Vector4(0.5f, 1f, 0.5f, 1f), "Online");
                } else {
                    ImGui.TextDisabled("Offline");
                }
                ImGui.TableNextColumn();
                // this pair's settings: a gear - its drop-down has the whitelist ticks
                if(IconButton("settings", Dalamud.Interface.FontAwesomeIcon.Cog)) ImGui.OpenPopup("##pairsettings");
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("Settings for this pair");
                if(ImGui.BeginPopup("##pairsettings")) {
                    if(ImGui.Checkbox("Hands", ref pair.HandsOk)) { changed = true; if(!pair.HandsOk) handsUnticked[pair.Uid] = DateTime.UtcNow; }
                    if(ImGui.IsItemHovered()) ImGui.SetTooltip("Walking hand in hand with them without being asked (your yes - they say yes on theirs too).");
                    if(ImGui.Checkbox("Leash", ref pair.LeashOk)) changed = true;
                    if(ImGui.IsItemHovered()) ImGui.SetTooltip("They can put you on their leashes without you being asked.");
                    if(ImGui.Checkbox("Carry", ref pair.CarryOk)) changed = true;
                    if(ImGui.Checkbox("Kiss", ref pair.KissOk)) changed = true;
                    if(ImGui.IsItemHovered()) ImGui.SetTooltip("They can pick you up and carry you without you being asked.");
                    if(ImGui.Checkbox("Undress", ref pair.UndressOk)) changed = true;
                    if(ImGui.IsItemHovered()) ImGui.SetTooltip("They can take your clothes off (their undress key, a hand on you) without you being asked.\nOff: you're asked each time. /slappy redress puts everything back.");
                    if(ImGui.Checkbox("DPS", ref pair.DpsOk)) changed = true;
                    if(ImGui.IsItemHovered()) ImGui.SetTooltip("They can use DPS with your spots (/slappy pussy, butthole, mouth) without you being asked.\nOff: you're asked each time.");
                    if(ImGui.Checkbox("Touch", ref pair.TouchOk)) changed = true;
                    if(ImGui.IsItemHovered()) ImGui.SetTooltip("Their grabs and slaps on you. Off: they don't land on you on your screen\n(hand holding and leashes still ask as ever).");
                    ImGui.EndPopup();
                }
                ImGui.SameLine();
                if(IconButton("pause", pair.Paused ? Dalamud.Interface.FontAwesomeIcon.Play : Dalamud.Interface.FontAwesomeIcon.Pause)) {
                    pair.Paused = !pair.Paused;
                    changed = true;
                    if(pair.Paused) { DropRemote(pair.Uid); if(syncPeers.TryGetValue(pair.Uid, out var paused)) paused.Online = false; }
                    SendPairs();
                }
                if(ImGui.IsItemHovered()) ImGui.SetTooltip(pair.Paused ? "Resume: paired again - you see each other again." : "Pause: not paired for now (they see nothing of yours, you nothing of theirs) - without removing them.");
                ImGui.SameLine();
                // (the trash can over at the right edge - a gap between it and the rest)
                ImGui.PushFont(UiBuilder.IconFont);
                var trashWidth = ImGui.CalcTextSize(FontAwesomeIcon.Trash.ToIconString()).X + ImGui.GetStyle().FramePadding.X * 2;
                ImGui.PopFont();
                var trashFrom = ImGui.GetCursorPosX();
                ImGui.SetCursorPosX(MathF.Max(trashFrom + 12 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale, trashFrom + ImGui.GetContentRegionAvail().X - trashWidth));
                if(IconButton("remove", Dalamud.Interface.FontAwesomeIcon.Trash, new Vector4(1f, 0.35f, 0.35f, 1f))) ImGui.OpenPopup("##removepair");
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("Remove this pair");
                if(ImGui.BeginPopup("##removepair")) {
                    ImGui.TextUnformatted($"Remove {(pair.Note.Length > 0 ? pair.Note : FormatUid(pair.Uid))} from your pairs?");
                    ImGui.TextDisabled("You'd have to add each other's codes again.");
                    ImGui.Spacing();
                    if(ImGui.Button("Remove##yes", new Vector2(90 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale, 0))) { remove = pair; ImGui.CloseCurrentPopup(); }
                    ImGui.SameLine();
                    if(ImGui.Button("Cancel##no", new Vector2(90 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale, 0))) ImGui.CloseCurrentPopup();
                    ImGui.EndPopup();
                }
                ImGui.PopID();
            }
            ImGui.EndTable();
            if(remove != null) {
                config.SyncPairs.Remove(remove);
                syncPeers.Remove(remove.Uid);
                DropRemote(remove.Uid);
                changed = true;
                SendPairs();
            }
        }
        changed |= DrawAutoPairs();
        return changed;
    }

    // ------------------------------------------------------------------ the connection (its own thread)

    internal sealed class SyncClient : IDisposable {
        public volatile string Status = "Connecting...";
        public readonly ConcurrentQueue<string> Inbox = new();
        private readonly ConcurrentQueue<string> outbox = new();
        private readonly SemaphoreSlim wake = new(0);
        private readonly CancellationTokenSource cancel = new();

        public void Start(string url, string key) => Task.Run(() => Loop(url, key, cancel.Token));

        public void Send(string json) {
            if(outbox.Count > 256) return;
            outbox.Enqueue(json);
            wake.Release();
        }

        public void Dispose() {
            cancel.Cancel();
            Status = "Off";
        }

        private async Task Loop(string url, string key, CancellationToken token) {
            var wait = 2.0;
            while(!token.IsCancellationRequested) {
                using(var socket = new ClientWebSocket())
                using(var connection = CancellationTokenSource.CreateLinkedTokenSource(token)) {
                    socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                    try {
                        Status = "Connecting...";
                        using(var timeout = CancellationTokenSource.CreateLinkedTokenSource(token)) {
                            timeout.CancelAfter(TimeSpan.FromSeconds(15));
                            await socket.ConnectAsync(new Uri(url), timeout.Token);
                        }
                        var connectedAt = DateTime.UtcNow;
                        while(outbox.TryDequeue(out _)) { }          // anything queued while away is stale
                        Status = "Signing in...";
                        await SendText(socket, "{\"t\":\"hello\",\"v\":1,\"key\":\"" + key + "\"}", token);
                        var receiving = Receive(socket, connection.Token);
                        var sending = SendQueued(socket, connection.Token);
                        await Task.WhenAny(receiving, sending);
                        connection.Cancel();
                        // (it held a while: back quickly; closed on us straight away - refused, say: slower each time)
                        if((DateTime.UtcNow - connectedAt).TotalSeconds > 30) wait = 2;
                        try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
                    } catch(OperationCanceledException) when(token.IsCancellationRequested) {
                        break;
                    } catch(Exception ex) {
                        Log.Debug($"Sync connection: {ex.Message}");
                    }
                }
                Inbox.Enqueue("{\"t\":\"_closed\"}");
                if(token.IsCancellationRequested) break;
                var seconds = wait + Random.Shared.NextDouble() * wait;     // spread out, so everyone doesn't come back at once
                Status = $"Not connected - trying again in {seconds:0} s";
                try { await Task.Delay(TimeSpan.FromSeconds(seconds), token); } catch(OperationCanceledException) { break; }
                wait = Math.Min(wait * 2, 60);
            }
        }

        private async Task Receive(ClientWebSocket socket, CancellationToken token) {
            var buffer = new byte[16 * 1024];
            while(socket.State == WebSocketState.Open && !token.IsCancellationRequested) {
                var length = 0;
                WebSocketReceiveResult result;
                do {
                    if(length >= buffer.Length) return;
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), token);
                    if(result.MessageType == WebSocketMessageType.Close) return;
                    length += result.Count;
                } while(!result.EndOfMessage);
                if(result.MessageType == WebSocketMessageType.Text && Inbox.Count < 1000)
                    Inbox.Enqueue(Encoding.UTF8.GetString(buffer, 0, length));
            }
        }

        private async Task SendQueued(ClientWebSocket socket, CancellationToken token) {
            while(socket.State == WebSocketState.Open && !token.IsCancellationRequested) {
                await wake.WaitAsync(token);
                while(outbox.TryDequeue(out var message)) await SendText(socket, message, token);
            }
        }

        private static Task SendText(ClientWebSocket socket, string text, CancellationToken token) =>
            socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, token);
    }
}
