using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace GrabbySlappy;

// Walking hand in hand with a pair only once it's agreed: a pair who takes your hand gets you asked (in the middle of
// the screen) - Accept Always (whitelisted: never asked about them again - yours only, they still say yes on theirs),
// Accept Once (till your hands part) or Deny (their hand lets go, and they can't ask again for a little while).
// Each side sends who it accepts ("hk") and who it just denied ("hn") with its hands.
public sealed partial class Plugin {
    private readonly HashSet<string> handsOnce = new();                     // accepted once - till the hands part
    private readonly Dictionary<string, DateTime> handsDenied = new();      // denied - not asked again till then
    private readonly Dictionary<string, DateTime> handsJoinedAt = new();    // (hands last joined, for "once")
    private string handsAsking = string.Empty;                              // the pair being asked about now
    private readonly Dictionary<string, DateTime> handsUnticked = new();    // (whitelist ticks you took off - they're told, a while)

    private bool HandsWhitelisted(string uid) => ConsentFor(uid, static p => p.HandsOk, static a => a.HandsOk, config.DefHandsOk);

    /// <summary>You accept walking hand in hand with this pair (always, or this once).</summary>
    private bool IAcceptHands(string uid) => HandsWhitelisted(uid) || handsOnce.Contains(uid);

    /// <summary>Walking hand in hand with this pair is agreed: BOTH of you said yes. Whoever asks says yes by asking - taking
    /// the other's hand, or the hold hands key on them - so only the one asked gets the prompt (unless whitelisted).</summary>
    private bool HandsAgreed(RemotePlayer remote) =>
        (IAcceptHands(remote.Uid) || IAskHands(remote)) && (remote.AcceptsMe || TheyAskHands(remote));

    /// <summary>You're asking this pair: your hand on theirs, or your hold hands key on them.</summary>
    private bool IAskHands(RemotePlayer remote) {
        if(remote.Owner == 0) return false;
        if(IHoldHandOf(remote.Owner)) return true;
        return holdHandsDown && holdHandsWith != 0 && RemoteFor(holdHandsWith) == remote;
    }

    /// <summary>This pair is asking you: their hand on yours, or their hold hands key on you.</summary>
    private bool TheyAskHands(RemotePlayer remote) =>
        remote.Owner != 0 && (remote.AsksHands || (Objects.LocalPlayer is { } self && HoldsMyHandOnly(remote, self.Address)));

    private bool HandsAgreedWith(nint actor) => RemoteFor(actor) is { } remote && HandsAgreed(remote);

    /// <summary>Added to your hands' state: who you accept, who you just denied (pairs around only - it's kept short).</summary>
    private string HandConsentState() {
        var text = new StringBuilder();
        var accepted = remotes.Values.Where(r => r.Owner != 0 && IAcceptHands(r.Uid)).Select(r => r.Uid).ToList();
        // (your whitelisted pairs here - the ones who get this; not being in it is unticking. Not the rest: who else you
        // whitelisted isn't theirs to know)
        var zone = lastHere.Length > 0 && Objects.LocalPlayer is { } me ? $"{me.CurrentWorld.RowId}:{Client.TerritoryType}" : string.Empty;
        var always = config.SyncPairs.Where(p => p.HandsOk && syncPeers.TryGetValue(p.Uid, out var peer) && peer.Online && peer.Zone == zone)
            .Select(p => p.Uid).Take(40).ToList();
        var now = DateTime.UtcNow;
        var denied = handsDenied.Where(d => d.Value > now).Select(d => d.Key).ToList();
        if(accepted.Count > 0) text.Append(",\"hk\":[").Append(string.Join(',', accepted.Select(u => $"\"{u}\""))).Append(']');
        if(always.Count > 0) text.Append(",\"ha\":[").Append(string.Join(',', always.Select(u => $"\"{u}\""))).Append(']');
        var unticked = handsUnticked.Where(u => (now - u.Value).TotalMinutes < 10 && !HandsWhitelisted(u.Key)).Select(u => u.Key).Take(20).ToList();
        if(unticked.Count > 0) text.Append(",\"hx\":[").Append(string.Join(',', unticked.Select(u => $"\"{u}\""))).Append(']');
        // (the hold hands key on a pair not agreed yet: asking them - their prompt comes up)
        if(holdHandsDown && holdHandsWith != 0 && RemoteFor(holdHandsWith) is { } asked && !HandsAgreed(asked))
            text.Append(",\"hq\":[\"").Append(asked.Uid).Append("\"]");
        if(denied.Count > 0) text.Append(",\"hn\":[").Append(string.Join(',', denied.Select(u => $"\"{u}\""))).Append(']');
        return text.ToString();
    }

    private void ReceiveHandConsent(RemotePlayer remote, JsonElement d) {
        static bool Lists(JsonElement d, string name, string uid) {
            if(uid.Length == 0 || !d.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array) return false;
            foreach(var e in list.EnumerateArray()) if(e.ValueKind == JsonValueKind.String && e.GetString() == uid) return true;
            return false;
        }
        var accepts = Lists(d, "hk", syncUid);
        if(accepts && !remote.AcceptsMe) Log.Warning($"[hands] pair {remote.Uid} accepted holding hands with you");
        remote.AcceptsMe = accepts;
        // they tick you (Accept Always): that's their yes only - yours is still asked (the prompt). They untick you:
        // unticked on yours too
        var always = Lists(d, "ha", syncUid);
        var pair = config.SyncPairs.FirstOrDefault(p => p.Uid == remote.Uid);
        if(pair != null && syncUid.Length > 0 && Lists(d, "hx", syncUid) && pair.HandsOk) {
            pair.HandsOk = false; Save(); Log.Warning($"[hands] pair {remote.Uid} took you off their whitelist - off yours too");
        }
        remote.AlwaysMe = always;
        remote.HeardConsent = true;
        var denies = Lists(d, "hn", syncUid);
        if(denies && !remote.DeniesMe) {
            // they said no: your hand on theirs lets go
            Log.Warning($"[hands] pair {remote.Uid} denied holding hands - letting go");
            if(remote.Owner != 0) {
                ReleaseHandsOn(remote.Owner);
                // (your hold hands key asking them: off)
                var real = PairOfCopy(remote.Owner) is var r and not 0 ? r : remote.Owner;
                if(holdHandsWith == real) { holdHandsMode.On = false; holdHandsWith = 0; Chat.Print($"[Slappy & Grabby] {NameOf(real)} said no to holding hands."); }
            }
        }
        remote.DeniesMe = denies;
        remote.AsksHands = Lists(d, "hq", syncUid);   // (their hold hands key on you)
    }

    // ---- their Touch tick off for you: your hands and slaps don't land on them at all - not on your side, not on
    // anyone's (hand holding has its own asking). Sent: whom you've got it off for ("tx").
    private bool TouchRefused(nint actor) {
        var real = PairOfCopy(actor) is var r and not 0 ? r : actor;
        return RemoteFor(real) is { } theirs && MyIdent() is { Length: > 0 } mine && theirs.TouchDenies.Contains(mine);
    }

    private string TouchState() {
        List<string>? no = null;
        foreach(var remote in remotes.Values) {
            if(remote.Owner == 0 || PairTouchAllowed(remote.Uid) || IdentOf(remote.Owner) is not { Length: > 0 } ident) continue;
            if((no ??= new()).Count < 16) no.Add(ident);
        }
        return no == null ? string.Empty : ",\"tx\":[" + string.Join(',', no.ConvertAll(i => $"\"{i}\"")) + "]";
    }

    private void ReceiveTouch(RemotePlayer remote, JsonElement d) {
        remote.TouchDenies.Clear();
        if(d.TryGetProperty("tx", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach(var one in list.EnumerateArray())
                if(one.ValueKind == JsonValueKind.String && one.GetString() is { Length: > 0 and <= 96 } who && remote.TouchDenies.Count < 16) remote.TouchDenies.Add(who);
    }

    /// <summary>A hand of yours on someone who's turned it off meanwhile: let go.</summary>
    private void UpdateTouchRefused() {
        foreach(var hold in hands) {
            if(hold is not { Releasing: false } || ZoneDef.All[hold.Zone].Kind == ZoneKind.Hand || !TouchRefused(hold.Actor)) continue;
            LetPartGo(hold);
            hold.Releasing = true;
        }
        if(press is { } pressed && ZoneDef.All[pressed.Target.Zone].Kind != ZoneKind.Hand && TouchRefused(pressed.Target.Actor)) Release(clock.Elapsed.TotalSeconds);
    }

    private void ReleaseHandsOn(nint actor) {
        var real = PairOfCopy(actor) is var r and not 0 ? r : actor;
        var copy = PairCopyOf(real);
        foreach(var h in hands)
            if(h is { Releasing: false } && ZoneDef.All[h.Zone].Kind == ZoneKind.Hand && (h.Actor == real || (copy != 0 && h.Actor == copy)))
                h.Releasing = true;
    }

    /// <summary>Every frame: who's asking (a pair's hand on yours, not agreed yet), "once" ending as hands part, the prompt.</summary>
    private void UpdateHandConsent() {
        if(Objects.LocalPlayer is not { } self) { handsAsking = string.Empty; return; }
        var now = DateTime.UtcNow;
        string? asking = null;
        foreach(var remote in remotes.Values) {
            if(remote.Owner == 0) continue;
            var theirsOnMine = HoldsMyHandOnly(remote, self.Address);   // (a hand - their leash on you is asked about on its own: LeashConsent.cs)
            if(theirsOnMine || IHoldHandOf(remote.Owner)) handsJoinedAt[remote.Uid] = now;
            // (accepted once: over once the hands have been apart a couple of seconds)
            if(handsOnce.Contains(remote.Uid) && handsJoinedAt.TryGetValue(remote.Uid, out var joined) && (now - joined).TotalSeconds > 2)
                handsOnce.Remove(remote.Uid);
            if(!(theirsOnMine || remote.AsksHands) || IAcceptHands(remote.Uid)) continue;   // (asked and not said yes yet: the prompt)
            if(handsDenied.TryGetValue(remote.Uid, out var until) && until > now) continue;
            asking ??= remote.Uid;
            if(remote.Uid == handsAsking) asking = remote.Uid;   // (the one already asked about stays)
        }
        handsAsking = asking ?? string.Empty;
        if(handsAsking.Length > 0) DrawHandsPrompt();
    }

    private void DrawHandsPrompt() {
        if(!remotes.TryGetValue(handsAsking, out var remote) || remote.Owner == 0) return;
        var name = NameOf(remote.Owner);
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.Pos + viewport.Size / 2, ImGuiCond.Always, new Vector2(0.5f, 0.5f));
        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse;
        if(!ImGui.Begin("##handsprompt", flags)) { ImGui.End(); return; }
        ImGui.TextColored(new Vector4(1f, 0.6f, 0.85f, 1f), name);
        ImGui.SameLine(0, 4);
        ImGui.TextUnformatted("wants to hold hands with you - holding hands, whoever moves last leads the other.");
        ImGui.Spacing();
        var width = 120 * ImGuiHelpers.GlobalScale;
        // (the three buttons in the middle, under the question)
        var row = width * 3 + ImGui.GetStyle().ItemSpacing.X * 2;
        var free = ImGui.GetContentRegionAvail().X - row;
        if(free > 0) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + free / 2);
        if(ImGui.Button("Accept Always", new Vector2(width, 0))) {
            // (a pair: its Hands tick; an auto pair: theirs - in the Auto-Pairs list)
            if(config.SyncPairs.FirstOrDefault(p => p.Uid == handsAsking) is { } pair) pair.HandsOk = true;
            else if(AutoPrefMakeForUid(handsAsking, name) is { } auto) auto.HandsOk = true;
            else handsOnce.Add(handsAsking);
            Save();
            Log.Warning($"[hands] {name}: accepted always");
            handsAsking = string.Empty;
        }
        ImGui.SameLine();
        if(ImGui.Button("Accept Once", new Vector2(width, 0))) {
            handsOnce.Add(handsAsking);
            handsJoinedAt[handsAsking] = DateTime.UtcNow;
            Log.Warning($"[hands] {name}: accepted once");
            handsAsking = string.Empty;
        }
        ImGui.SameLine();
        if(ImGui.Button("Deny", new Vector2(width, 0))) {
            handsDenied[handsAsking] = DateTime.UtcNow.AddSeconds(15);
            ReleaseHandsOn(remote.Owner);   // (and yours on theirs, if any)
            Log.Warning($"[hands] {name}: denied");
            handsAsking = string.Empty;
        }
        ImGui.End();
    }

    private string NameOf(nint actor) {
        var real = PairOfCopy(actor) is var r and not 0 ? r : actor;
        foreach(var obj in Objects) if(obj.Address == real) return obj.Name.TextValue;
        return "Someone";
    }
}
