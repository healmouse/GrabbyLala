using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace GrabbySlappy;

// Being put on a pair's leash only once it's agreed - like hand holding (HandConsent.cs): a pair who clips a leash on
// you gets you asked - Accept Always (whitelisted: their leashes go on you from then on), Accept Once (till it comes
// off) or Deny (it comes off, and they can't ask again for a little while). Till you accept, it isn't on you on your
// screen (nor anyone else's), and you don't walk with it. Not both ways: you whitelisting them doesn't let you leash
// them. Each side sends whose leashes it accepts ("lk") and whose it just denied ("ln").
public sealed partial class Plugin {
    /// <summary>How a holder's leashes sit (their Dev-window tuning) - sent with their leashes, so everyone draws them
    /// the same as on the holder's screen.</summary>
    private readonly record struct LeashTune(float NippleOut, float CrotchOut, float CrotchDown, float RingAlong, float RingSize, float MinionOut, float Size);

    private static readonly LeashTune DefaultTune = new(0.006f, 0.03f, 0f, 0.12f, 1f, 0.003f, 1.5f);

    private LeashTune MyTune => new(config.LeashNippleSkinOut, config.LeashCrotchOut, config.LeashCrotchDown, config.LeashRingAlong, config.LeashRingSize, config.LeashMinionOut, config.LeashSize);

    /// <summary>The tuning of whoever holds this leash: yours, a pair's (as they sent it), or the defaults.</summary>
    private LeashTune TuneFor(nint holder) {
        if(holder == 0 || (SelfActor() is { } me && me.Address == holder)) return MyTune;
        return RemoteFor(holder)?.Tune ?? DefaultTune;
    }

    private readonly HashSet<string> leashOnce = new();                     // accepted once - till it comes off
    private readonly Dictionary<string, DateTime> leashDenied = new();      // denied - not asked again till then
    private readonly Dictionary<string, DateTime> leashOnAt = new();        // (their leash last on you, for "once")
    private string leashAsking = string.Empty;                              // the pair being asked about now
    private readonly HashSet<nint> leashWaitSaid = new();                   // (your leash on a pair: "waiting for them" said)

    /// <summary>This pair's grabs and slaps on you are taken (their Touch tick - on unless you took it off).</summary>
    private bool PairTouchAllowed(string uid) {
        foreach(var p in config.SyncPairs) if(p.Uid == uid) return p.TouchOk;
        return AutoPrefForUid(uid)?.TouchOk ?? config.DefTouchOk;
    }

    private bool LeashWhitelisted(string uid) => ConsentFor(uid, static p => p.LeashOk, static a => a.LeashOk, config.DefLeashOk);

    /// <summary>You accept being on this pair's leash (always, or this once).</summary>
    private bool IAcceptLeash(string uid) => !LeashSlipped(uid) && (LeashWhitelisted(uid) || leashOnce.Contains(uid));

    // (slipped off: you let go - their leash isn't taken again for a while, whitelisted or not, whatever their side does)
    private readonly Dictionary<string, DateTime> leashSlipped = new();
    private bool LeashSlipped(string uid) => leashSlipped.TryGetValue(uid, out var until) && until > DateTime.UtcNow;

    /// <summary>Off every pair's leash, on your side at once - not waiting for theirs to unclip. True: you were on one.</summary>
    private bool SlipLeashes() {
        var any = false;
        var self = Objects.LocalPlayer?.Address ?? 0;
        foreach(var remote in remotes.Values) {
            var onMe = false;
            foreach(var line in remote.LeashLines) if(self != 0 && line.Actor == self) onMe = true;
            if(!onMe && !leashOnce.Contains(remote.Uid)) continue;
            any |= onMe;
            leashOnce.Remove(remote.Uid);
            leashSlipped[remote.Uid] = DateTime.UtcNow.AddSeconds(30);
            leashDenied[remote.Uid] = DateTime.UtcNow.AddSeconds(30);   // (they're told "no" - and it isn't asked again meanwhile)
            if(onMe) remote.LeashLines = remote.LeashLines.Where(l => l.Actor != self).ToList();
        }
        if(any) { leashedByPair = false; onPairLeash = false; }
        return any;
    }

    /// <summary>Your leash on this one is agreed: a pair who said yes - or not a pair (an NPC, your minion; the dev test).</summary>
    private bool LeashAcceptedBy(nint actor) {
        if(IsCompanion(actor)) return true;
        if(RemoteFor(actor) is { } remote) return remote.LeashAcceptsMe;
        return !IsPlayer(actor) || StrangersTest;
    }

    private bool IsPlayer(nint actor) {
        var real = PairOfCopy(actor) is var r and not 0 ? r : actor;
        foreach(var obj in Objects) if(obj.Address == real) return obj.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc;
        return false;
    }

    /// <summary>Can a leash go on this one: NPCs, your own minion - other players only your pairs (anyone: the dev test).</summary>
    private bool Leashable(Dalamud.Game.ClientState.Objects.Types.IGameObject obj) =>
        obj.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc || IsPair(obj.Address) || StrangersTest;

    /// <summary>Walking together with this pair is agreed - hand in hand, or on a leash (theirs on you, or yours on them).</summary>
    private bool WalkAgreed(RemotePlayer remote) {
        if(HandsAgreed(remote)) return true;
        if(ICarry(remote) || CarriesMe(remote)) return true;   // (carrying: said yes to - Carry.cs)
        if(remote.Owner == 0 || Objects.LocalPlayer is not { } self) return false;
        foreach(var line in remote.LeashLines) if(line.Actor == self.Address) return true;   // (only there once you accepted)
        if(remote.LeashAcceptsMe) foreach(var line in leashLines) if(RemoteFor(line.Actor) == remote) return true;
        return false;
    }

    private bool WalkAgreedWith(nint actor) => RemoteFor(actor) is { } remote && WalkAgreed(remote);

    /// <summary>Added to your state: whose leashes you accept, whose you just denied (pairs around only).</summary>
    private string LeashConsentState() {
        var text = new StringBuilder();
        var accepted = remotes.Values.Where(r => r.Owner != 0 && IAcceptLeash(r.Uid)).Select(r => r.Uid).ToList();
        var now = DateTime.UtcNow;
        var denied = leashDenied.Where(d => d.Value > now).Select(d => d.Key).ToList();
        if(accepted.Count > 0) text.Append(",\"lk\":[").Append(string.Join(',', accepted.Select(u => $"\"{u}\""))).Append(']');
        if(denied.Count > 0) text.Append(",\"ln\":[").Append(string.Join(',', denied.Select(u => $"\"{u}\""))).Append(']');
        return text.ToString();
    }

    private void ReceiveLeashConsent(RemotePlayer remote, JsonElement d) {
        static bool Lists(JsonElement d, string name, string uid) {
            if(uid.Length == 0 || !d.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array) return false;
            foreach(var e in list.EnumerateArray()) if(e.ValueKind == JsonValueKind.String && e.GetString() == uid) return true;
            return false;
        }
        var accepts = Lists(d, "lk", syncUid);
        if(accepts && !remote.LeashAcceptsMe) {
            Log.Warning($"[leash] pair {remote.Uid} accepted your leash");
            foreach(var line in leashLines)
                if(remote.Owner != 0 && RemoteFor(line.Actor) == remote && leashWaitSaid.Remove(line.Actor))
                    Chat.Print($"[Slappy & Grabby] {NameOf(line.Actor)} accepted your leash.");
        }
        remote.LeashAcceptsMe = accepts;
        var denies = Lists(d, "ln", syncUid);
        if(denies && !remote.LeashDeniesMe && remote.Owner != 0) {
            // they said no: your leash comes off them
            Log.Warning($"[leash] pair {remote.Uid} denied your leash - taking it off");
            foreach(var line in leashLines.ToList())
                if(RemoteFor(line.Actor) == remote) {
                    Chat.Print($"[Slappy & Grabby] {NameOf(line.Actor)} said no to your leash.");
                    TakeLeashOff(line, quiet: true);
                }
        }
        remote.LeashDeniesMe = denies;
    }

    /// <summary>Every frame: who's asking (a pair's leash on you, not accepted yet), "once" ending as it comes off, the prompt.</summary>
    private void UpdateLeashConsent() {
        leashWaitSaid.RemoveWhere(actor => LeashLineOf(actor) == null);
        if(Objects.LocalPlayer is not { } self) { leashAsking = string.Empty; return; }
        var mine = MyIdent();
        var now = DateTime.UtcNow;
        string? asking = null;
        foreach(var remote in remotes.Values) {
            var theirsOnMe = remote.Owner != 0 && mine.Length > 0 && remote.WantedLeashes.Any(w => w.To == mine);
            if(theirsOnMe) leashOnAt[remote.Uid] = now;
            // (accepted once: over once it's been off a couple of seconds)
            if(leashOnce.Contains(remote.Uid) && (!leashOnAt.TryGetValue(remote.Uid, out var on) || (now - on).TotalSeconds > 2))
                leashOnce.Remove(remote.Uid);
            if(!theirsOnMe || IAcceptLeash(remote.Uid)) continue;
            if(leashDenied.TryGetValue(remote.Uid, out var until) && until > now) continue;
            asking ??= remote.Uid;
            if(remote.Uid == leashAsking) asking = remote.Uid;   // (the one already asked about stays)
        }
        leashAsking = asking ?? string.Empty;
        // (one question at a time: hands first)
        if(leashAsking.Length > 0 && handsAsking.Length == 0) DrawLeashPrompt(mine);
    }

    private void DrawLeashPrompt(string mine) {
        if(!remotes.TryGetValue(leashAsking, out var remote) || remote.Owner == 0) return;
        var name = NameOf(remote.Owner);
        var what = remote.WantedLeashes.FirstOrDefault(w => w.To == mine) is { } w ? LeashTypeName(w.Skin).ToLowerInvariant() : "leash";
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.Pos + viewport.Size / 2, ImGuiCond.Always, new Vector2(0.5f, 0.5f));
        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse;
        if(!ImGui.Begin("##leashprompt", flags)) { ImGui.End(); return; }
        ImGui.TextColored(new Vector4(1f, 0.6f, 0.85f, 1f), name);
        ImGui.SameLine(0, 4);
        ImGui.TextUnformatted($"wants to put you on their {what} - on it they walk your character (/slappy unleash slips it off).");
        ImGui.Spacing();
        var width = 120 * ImGuiHelpers.GlobalScale;
        var row = width * 3 + ImGui.GetStyle().ItemSpacing.X * 2;
        var free = ImGui.GetContentRegionAvail().X - row;
        if(free > 0) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + free / 2);
        if(ImGui.Button("Accept Always", new Vector2(width, 0))) {
            // (a pair: its Leash tick; an auto pair: theirs - in the Auto-Pairs list)
            if(config.SyncPairs.FirstOrDefault(p => p.Uid == leashAsking) is { } pair) pair.LeashOk = true;
            else if(AutoPrefMakeForUid(leashAsking, name) is { } auto) auto.LeashOk = true;
            else leashOnce.Add(leashAsking);
            Save();
            Log.Warning($"[leash] {name}: accepted always");
            leashAsking = string.Empty;
        }
        ImGui.SameLine();
        if(ImGui.Button("Accept Once", new Vector2(width, 0))) {
            leashOnce.Add(leashAsking);
            leashOnAt[leashAsking] = DateTime.UtcNow;
            Log.Warning($"[leash] {name}: accepted once");
            leashAsking = string.Empty;
        }
        ImGui.SameLine();
        if(ImGui.Button("Deny", new Vector2(width, 0))) {
            leashDenied[leashAsking] = DateTime.UtcNow.AddSeconds(15);
            Log.Warning($"[leash] {name}: denied");
            leashAsking = string.Empty;
        }
        ImGui.End();
    }

    /// <summary>Your leash just clipped on a pair who hasn't accepted yet: say so.</summary>
    private void SayLeashWaiting(nint who) {
        if(LeashAcceptedBy(who) || RemoteFor(who) == null || !leashWaitSaid.Add(who)) return;
        Chat.Print($"[Slappy & Grabby] asked {NameOf(who)} - waiting for them to accept your leash.");
    }
}
