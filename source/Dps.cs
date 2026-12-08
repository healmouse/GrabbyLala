using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;

namespace GrabbySlappy;

/// <summary>One of your character's three spots (DPS): where it is and which way in - against the bone it's on
/// (the pelvis, or the head for the mouth), so it moves with you.</summary>
public sealed class DpsHole {
    public bool Set;
    public Vector3 At;       // (against its bone: model units)
    public Vector3 Way;      // (the way in, against its bone)
    public float InOut;      // further in (+) / out (-) along the way, m
    public float Tilt, Turn; // the way in tipped up / down, turned left / right - degrees
    public float MidAlong = 0.5f;   // the point between the spot and the inside point: how far along from the one to the other...
    public Vector3 Mid;             // ...and moved off that line: left (+x) / up (+y) / forward (+z) in the body's own axes, m
    public Vector3 Inside;   // where inside the body the way in heads for, moved from where it is as it comes: left (+x) /
                             // up (+y) / forward (+z) in the body's own axes, m
}

// DPS - the dynamic penetration system: the shaft's bones bent, each frame, so it goes in at a spot on someone and on
// along the way in there - instead of straight through them.
//   - The spots are YOURS: set by clicking on your own character (the cog's DPS tab) - pussy, butthole, mouth. They're
//     sent to your pairs, so theirs can be found on your screen and yours on theirs.
//   - /slappy pussy | butthole (ass) | mouth, a pair targeted: it starts (they're asked first, unless they ticked DPS
//     for you); the same again, or walking away, stops it.
//   - Each game works the bend out itself from what it sees; only the spots and who's with whom are sent.
// Never with a Lalafell on either side; never NPCs or players who aren't pairs (your own test copy: yes).
public sealed partial class Plugin {
    internal static readonly string[] DpsNames = { "pussy", "butthole", "mouth" };
    private static string DpsBone(int which) => which == 2 ? "j_kao" : "j_kosi";
    /// <summary>The bone inside the body a spot's way in heads for: the mid spine's (as the animations' rigs have the
    /// shaft's end follow), the neck's for the mouth.</summary>
    private static string DpsInside(int which) => which == 2 ? "j_kubi" : "j_sebo_b";

    /// <summary>The line a shaft follows: through its points one after the other (its base, the spot, the point
    /// between, the point inside) and straight on past the last - each corner rounded off (a curve, not a kink).
    /// <paramref name="s"/>: how far along it.</summary>
    private static Vector3 DpsPath(Vector3[] p, float round, float s) {
        var n = p.Length;
        if(n < 2) return n == 1 ? p[0] : default;
        var at = new float[n];   // (how far along each point is)
        var len = new float[n];
        for(var i = 0; i < n - 1; i++) { len[i] = Vector3.Distance(p[i + 1], p[i]); at[i + 1] = at[i] + len[i]; }
        Vector3 Way(int i) => len[i] > 1e-6f ? (p[i + 1] - p[i]) / len[i] : i > 0 ? Way(i - 1) : Vector3.UnitZ;
        // a corner: rounded within its reach either side (never more than a good part of the lines it joins)
        for(var i = 1; i < n - 1; i++) {
            var r = MathF.Min(round, MathF.Min(len[i - 1], len[i]) * 0.45f);
            if(r < 1e-4f || MathF.Abs(s - at[i]) >= r) continue;
            var t = (s - (at[i] - r)) / (2 * r);
            Vector3 a = p[i] - Way(i - 1) * r, c = p[i] + Way(i) * r;
            return Vector3.Lerp(Vector3.Lerp(a, p[i], t), Vector3.Lerp(p[i], c, t), t);
        }
        if(s <= 0) return p[0] + Way(0) * s;
        for(var i = 0; i < n - 1; i++) if(s < at[i + 1]) return p[i] + Way(i) * (s - at[i]);
        return p[n - 1] + Way(n - 2) * (s - at[n - 1]);
    }

    /// <summary>A pair's side of it, as they tell it.</summary>
    private sealed class DpsSide {
        public string To = string.Empty;         // whom theirs is with (their character's hash)
        public int Hole;
        public bool Bottom;                      // (false: theirs into that one's spot - true: that one's into theirs)
        public bool Fresh;                       // (just changed, and it's with you: it replaces what you had going with them)
        public string Said = string.Empty;       // (what of it you've been told in chat)
        public DpsHole?[] Holes = new DpsHole?[3];
        public readonly HashSet<string> Accepts = new();   // whom they've said yes to, right now
        public double AskedAt = -100;
    }

    /// <summary>A spot as it comes (set up on one body - near enough on most; clicked / tuned on your own where not).</summary>
    internal static DpsHole DpsDefault(int which) => which switch {
        0 => new DpsHole { Set = true, At = new(0.18637f, -0.0107f, 0.00021f), Way = new(-0.99694f, 0.03958f, -0.06738f), MidAlong = 0.19f, Mid = new(0f, 0f, -0.014f) },
        1 => new DpsHole { Set = true, At = new(0.1739f, 0.04225f, -0.00756f), Way = new(-0.63795f, -0.18798f, -0.74678f), MidAlong = 0.05f, Mid = new(0f, 0f, 0.031f) },
        _ => new DpsHole { Set = true, At = new(0.06193f, 0.01775f, 0.00254f), Way = new(-0.13414f, -0.97653f, -0.16851f), InOut = -0.003f,
            Inside = new(0.008f, 0.223f, 0.044f), MidAlong = 0.05f, Mid = new(0f, -0.003f, -0.054f) },
    };

    /// <summary>One of your spots - as it comes until you've set it up yourself.</summary>
    internal DpsHole MyHole(int which) {
        if(config.DpsHoles == null || config.DpsHoles.Length != 3) config.DpsHoles = new DpsHole[3];
        if(config.DpsHoles[which] is not { Set: true }) config.DpsHoles[which] = DpsDefault(which);
        return config.DpsHoles[which];
    }

    // ---- GPose: givers and receivers picked by hand (the DPS tab) - any number of givers on a receiver, a giver a
    // receiver too; each giver's one shaft goes to one place
    internal readonly List<(nint Giver, nint Receiver, int Hole)> dpsPose = new();
    private readonly DpsHole[] dpsDefaults = { DpsDefault(0), DpsDefault(1), DpsDefault(2) };

    /// <summary>The characters standing in GPose (not Lalafell), with their names - a number added where two share one.</summary>
    internal unsafe List<(nint Address, string Name)> DpsPoseActors() {
        var list = new List<(nint, string)>();
        if(!Client.IsGPosing) return list;
        var seen = new Dictionary<string, int>();
        foreach(var obj in Objects) {
            if(obj.ObjectIndex < 200 || obj is not Dalamud.Game.ClientState.Objects.Types.ICharacter) continue;
            if(Pose(obj.Address, out _) == null || DrawnLalafell(obj.Address)) continue;   // (people only - not our own stand-ins, minions, props)
            var name = obj.Name.TextValue;
            if(name.Length == 0) name = $"Actor {obj.ObjectIndex}";
            seen[name] = seen.TryGetValue(name, out var n) ? n + 1 : 1;
            list.Add((obj.Address, seen[name] > 1 ? $"{name} ({seen[name]})" : name));
        }
        return list;
    }

    /// <summary>(GPose) That one made the GPose target.</summary>
    internal void DpsPoseTarget(nint actor) {
        if(!Client.IsGPosing || actor == 0) return;
        try { foreach(var obj in Objects) if(obj.Address == actor) { Targets.GPoseTarget = obj; break; } }
        catch(Exception ex) { Log.Warning($"[dps] GPose target: {ex.Message}"); }
    }

    /// <summary>(GPose) That giver's shaft into that receiver's spot - instead of wherever it went before.</summary>
    internal void DpsPoseAdd(nint giver, nint receiver, int hole) {
        if(giver == 0 || receiver == 0 || giver == receiver || hole is < 0 or > 2) return;
        dpsPose.RemoveAll(p => p.Giver == giver);
        if(dpsPose.Count < 16) dpsPose.Add((giver, receiver, hole));
    }

    /// <summary>Whose spot that is: yours on your own character (and its GPose copy), a pair's as they've set theirs up,
    /// anyone else's as it comes.</summary>
    private DpsHole DpsHoleFor(nint actor, int which) {
        var name = NameOf(actor);
        if(Objects.LocalPlayer is { } self && (actor == self.Address || name == self.Name.TextValue)) return MyHole(which);
        foreach(var remote in remotes.Values)
            if(remote.Owner != 0 && remote.Dps.Holes[which] is { Set: true } theirs && NameOf(remote.Owner) == name) return theirs;
        return dpsDefaults[which];
    }

    /// <summary>(The settings) which spots' markers to show: the ones whose settings are open there - told every frame
    /// they are, used the frame after.</summary>
    internal int dpsShowMask;

    // yours, going
    private nint dpsTarget;
    private string dpsTo = string.Empty;
    private int dpsHole;
    private bool dpsBottom;      // (false: yours into their spot - "top"; true: theirs into yours - "bottom")
    private bool dpsWasOn;       // (they'd said yes: their yes gone again is them ending it)
    private double dpsFarSince = -1;
    // (consent, as whoever it's done to)
    private readonly HashSet<string> dpsOnce = new();
    private readonly Dictionary<string, DateTime> dpsDenied = new();
    private string dpsAsking = string.Empty;
    private int dpsAskingHole;
    private bool dpsAskingBottom;
    // (this frame: whose shaft goes where - worked out on the UI side, posed on the render side)
    private (nint From, nint On, int Which, DpsHole Hole)[] dpsNow = Array.Empty<(nint, nint, int, DpsHole)>();
    private readonly Dictionary<nint, float> dpsWeight = new();
    // setting a spot up
    internal int dpsPicking = -1;
    private bool dpsMouseWas;
    private readonly List<(Vector3 Model, Vector3 Normal, ZoneKind Kind)> dpsScratch = new();

    // ---------------------------------------------------------------- the commands

    private static readonly string[][] DpsWords = {
        new[] { "pussy", "vagina", "puss" },
        new[] { "butthole", "ass", "asshole", "asspussy", "bussy", "anal", "butt" },
        new[] { "mouth", "bj", "blowjob" },
    };

    private static int DpsWord(string word) {
        for(var i = 0; i < DpsWords.Length; i++) foreach(var w in DpsWords[i]) if(word.Equals(w, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>/slappy top &lt;spot&gt; - yours into your target's; /slappy bot (bottom) &lt;spot&gt; - theirs into yours. The
    /// spot: pussy (vagina, puss), butthole (ass, asshole, bussy, anal...), mouth (bj, blowjob). True: it was one of these.</summary>
    internal bool DpsCommandText(string arg) {
        var parts = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if(parts.Length == 0) return false;
        var first = parts[0].ToLowerInvariant();
        if(first is "top" or "bot" or "bottom") {
            var which = parts.Length == 2 ? DpsWord(parts[1]) : -1;
            if(which < 0) { Chat.Print("[Slappy & Grabby] /slappy top <pussy | butthole | mouth> - yours into your target's. /slappy bot <...> - theirs into yours. /slappy stop ends it."); return true; }
            DpsCommand(which, first != "top");
            return true;
        }
        if(parts.Length == 1 && DpsWord(first) is var spot and >= 0) { DpsCommand(spot, false); return true; }   // (the spot alone: top)
        if(arg.Equals("dps stop", StringComparison.OrdinalIgnoreCase)) { DpsStopAll(); return true; }
        if(first == "dps" && parts.Length >= 2 && parts[1].Equals("log", StringComparison.OrdinalIgnoreCase)) {
            DpsLogStart(parts.Length >= 3 && float.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds) ? seconds : 3f);
            return true;
        }
        if(arg.Equals("dps", StringComparison.OrdinalIgnoreCase)) { optionsWindow.ShowDps(); return true; }   // (its settings)
        return false;
    }

    /// <summary>With your target (a pair - or your test copy): yours into their spot (top), or theirs into yours
    /// (bottom). The same again: stop.</summary>
    internal void DpsCommand(int which, bool bottom) {
        if(Objects.LocalPlayer is not { } self) return;
        if(dpsTarget != 0) {
            var same = which == dpsHole && bottom == dpsBottom && Targets.Target is { } t && (t.Address == dpsTarget || PairOfCopy(t.Address) == dpsTarget);
            DpsStop(same ? "stopped." : string.Empty);
            if(same) return;
        }
        if(!config.DpsOn) { Chat.Print("[Slappy & Grabby] DPS is off (the cog's DPS tab)."); return; }
        if(NoFollowHere || Client.IsGPosing) { Chat.Print("[Slappy & Grabby] not in a duty, PvP or GPose."); return; }
        if(SelfLalafell) return;
        if(Targets.Target is not { } target || target.Address == self.Address) { Chat.Print("[Slappy & Grabby] target who first."); return; }
        var who = PairOfCopy(target.Address) is var real and not 0 ? real : target.Address;
        if(DrawnLalafell(who)) return;
        if(!bottom && !DpsChain(self.Address, out _)) { Chat.Print("[Slappy & Grabby] your body has no shaft bones to bend (it needs a body mod with them) - /slappy bot is theirs into yours."); return; }
        if(bottom && !DpsChain(who, out _)) { Chat.Print($"[Slappy & Grabby] {NameOf(who)}'s body has no shaft bones to bend - /slappy top is yours into theirs."); return; }
        var what = bottom ? $"{NameOf(who)}'s into your {DpsNames[which]}" : $"yours into {NameOf(who)}'s {DpsNames[which]}";
        if(who == testClone && testClone != 0) {
            dpsTarget = who; dpsTo = string.Empty; dpsHole = which; dpsBottom = bottom; dpsFarSince = -1; dpsWasOn = false;
            Chat.Print($"[Slappy & Grabby] DPS: {what} (your copy). /slappy stop ends it.");
            return;
        }
        if(IdentOf(who) is not { Length: > 0 } ident) { Chat.Print("[Slappy & Grabby] only your pairs (and your test copy)."); return; }
        if(RemoteFor(who) is not { } remote) {
            if(PairUidHere(ident, out var why) is not { } uid) { Chat.Print($"[Slappy & Grabby] can't with {NameOf(who)}: {why}"); return; }
            if(!remotes.ContainsKey(uid)) remotes[uid] = new RemotePlayer { Uid = uid };
            remote = remotes[uid];
        }
        if(!bottom && remote.Dps.Holes[which] is not { Set: true }) { Chat.Print($"[Slappy & Grabby] {NameOf(who)} has DPS off - or isn't on this version."); return; }
        dpsTarget = who; dpsTo = ident; dpsHole = which; dpsBottom = bottom; dpsFarSince = -1; dpsWasOn = false;
        remote.Dps.Fresh = false;   // (yours is the newer one now)
        Chat.Print($"[Slappy & Grabby] DPS: {what} - they're asked first, unless they ticked DPS for you. /slappy stop ends it.");
    }

    internal void DpsStop(string why) {
        if(dpsTarget == 0) return;
        dpsTarget = 0;
        dpsTo = string.Empty;
        dpsFarSince = -1;
        dpsWasOn = false;
        if(why.Length > 0) Chat.Print($"[Slappy & Grabby] DPS {why}");
    }

    /// <summary>All of it over (/slappy stop, let go of all): yours - and whoever has theirs going with you is told no
    /// for a while (their game ends it).</summary>
    internal void DpsStopAll() {
        var any = dpsTarget != 0;
        DpsStop(string.Empty);
        var mine = MyIdent();
        foreach(var remote in remotes.Values) {
            if(remote.Dps.To.Length == 0 || remote.Dps.To != mine) continue;
            dpsDenied[remote.Uid] = DateTime.UtcNow.AddSeconds(20);
            dpsOnce.Remove(remote.Uid);
            any = true;
        }
        if(any) Chat.Print("[Slappy & Grabby] DPS stopped.");
    }

    // ---------------------------------------------------------------- every frame (UI)

    private void UpdateDps() {
        var now = clock.Elapsed.TotalSeconds;
        if(Objects.LocalPlayer is not { } self) { dpsNow = Array.Empty<(nint, nint, int, DpsHole)>(); dpsAsking = string.Empty; return; }
        var mine = MyIdent();
        var active = new List<(nint, nint, int, DpsHole)>();
        // (a Lalafell: none of it at all - no spots, no markers, nobody's into theirs or theirs into anybody's)
        var small = SelfLalafell;
        if(small) dpsPicking = -1;
        var off = !config.DpsOn || NoFollowHere || Client.IsGPosing;
        if((off || small) && dpsTarget != 0) DpsStop("stopped.");

        // yours: gone, too far for a moment, or ended by them - over
        if(dpsTarget != 0) {
            if(!ObjectAlive(dpsTarget) || (dpsTarget != testClone && RemoteFor(dpsTarget) == null)) DpsStop("stopped - they're gone.");
            else if(Root(self.Address, out var here, out _, out _) && Root(dpsTarget, out var there, out _, out _)) {
                if(Vector3.Distance(here, there) > 5f) { if(dpsFarSince < 0) dpsFarSince = now; else if(now - dpsFarSince > 0.6) DpsStop("stopped - too far apart."); }
                else dpsFarSince = -1;
            }
        }
        if(dpsTarget != 0 && !off) {
            if(dpsTarget == testClone) active.Add(dpsBottom ? (testClone, self.Address, dpsHole, MyHole(dpsHole)) : (self.Address, testClone, dpsHole, MyHole(dpsHole)));
            else if(RemoteFor(dpsTarget) is { } theirs) {
                if(theirs.Dps.Accepts.Contains(mine)) {
                    dpsWasOn = true;
                    if(dpsBottom) active.Add((theirs.Owner, self.Address, dpsHole, MyHole(dpsHole)));
                    else if(theirs.Dps.Holes[dpsHole] is { Set: true } hole) active.Add((self.Address, theirs.Owner, dpsHole, hole));
                } else if(dpsWasOn) DpsStop("stopped - they ended it.");
            }
        }

        // the pairs': each one's with you (if you said yes) or with another pair (if that one did)
        var asking = string.Empty;
        var askingHole = 0;
        var askingBottom = false;
        if(!off)
            foreach(var remote in remotes.Values) {
                var d = remote.Dps;
                if(remote.Owner == 0 || d.To.Length == 0 || d.Hole is < 0 or > 2 || DrawnLalafell(remote.Owner)) continue;
                if(d.To == mine) {
                    if(small) continue;
                    // (what you have going with them yourself: theirs replaces it if it's the newer - else yours stands)
                    if(dpsTarget != 0 && (dpsTarget == remote.Owner || RemoteFor(dpsTarget) == remote)) {
                        if(!d.Fresh) continue;
                        DpsStop(string.Empty);
                    }
                    d.Fresh = false;
                    if(!DpsAccepted(remote.Uid)) {
                        if(!(dpsDenied.TryGetValue(remote.Uid, out var until) && until > DateTime.UtcNow) && asking.Length == 0) { asking = remote.Uid; askingHole = d.Hole; askingBottom = d.Bottom; }
                        continue;
                    }
                    // (their "top": theirs into yours; their "bottom": yours into theirs)
                    if(!d.Bottom) active.Add((remote.Owner, self.Address, d.Hole, MyHole(d.Hole)));
                    else if(d.Holes[d.Hole] is { Set: true } into) active.Add((self.Address, remote.Owner, d.Hole, into));
                    else continue;
                    var key = $"{d.Hole}{(d.Bottom ? 'b' : 't')}";
                    if(d.Said != key) {
                        d.Said = key;
                        Chat.Print(d.Bottom ? $"[Slappy & Grabby] DPS: {NameOf(remote.Owner)} has yours going into their {DpsNames[d.Hole]}. /slappy stop ends it."
                            : $"[Slappy & Grabby] DPS: {NameOf(remote.Owner)}'s is going into your {DpsNames[d.Hole]}. /slappy stop ends it.");
                    }
                    continue;
                }
                if(!byIdent.TryGetValue(d.To, out var onWhom) || onWhom == 0 || DrawnLalafell(onWhom)) continue;
                if(RemoteFor(onWhom) is not { } other || other == remote || IdentOf(remote.Owner) is not { Length: > 0 } fromIdent || !other.Dps.Accepts.Contains(fromIdent)) continue;
                if(!d.Bottom) { if(other.Dps.Holes[d.Hole] is { Set: true } theirHole) active.Add((remote.Owner, other.Owner, d.Hole, theirHole)); }
                else if(d.Holes[d.Hole] is { Set: true } ownHole) active.Add((other.Owner, remote.Owner, d.Hole, ownHole));
            }
        // GPose: who's posed into whom there (picked in the DPS tab) - on your screen only, as all of GPose is
        if(!Client.IsGPosing) { if(dpsPose.Count > 0) dpsPose.Clear(); }
        else if(config.DpsOn)
            for(var i = dpsPose.Count - 1; i >= 0; i--) {
                var (giver, receiver, spot) = dpsPose[i];
                if(!ObjectAlive(giver) || !ObjectAlive(receiver)) { dpsPose.RemoveAt(i); continue; }
                if(DrawnLalafell(giver) || DrawnLalafell(receiver)) continue;
                active.Add((giver, receiver, spot, DpsHoleFor(receiver, spot)));
            }
        dpsNow = active.ToArray();
        foreach(var (shaft, _, _, _) in active) { DpsLearnTip(shaft); DpsMeasureAfter(shaft); }
        DpsLogTick();
        if(dpsLeft.Count > 0) foreach(var key in dpsLeft.Keys.ToArray()) if(!active.Any(a => a.Item1 == key)) { dpsLeft.Remove(key); dpsAfter.Remove(key); }
        if(dpsWeight.Count > 0) foreach(var key in dpsWeight.Keys.ToArray()) if(!active.Any(a => a.Item1 == key)) dpsWeight.Remove(key);
        // (whoever stopped asking: their "once" is used up)
        if(dpsOnce.Count > 0) dpsOnce.RemoveWhere(uid => !remotes.TryGetValue(uid, out var r) || r.Dps.To != mine);

        dpsAsking = asking;
        dpsAskingHole = askingHole;
        dpsAskingBottom = askingBottom;
        // (one question at a time: hands, the leash, undressing, a fight - then this)
        if(dpsAsking.Length > 0 && handsAsking.Length == 0 && leashAsking.Length == 0 && undressAsking == null && fightAsking.Length == 0) DrawDpsPrompt();
        // (your spots' markers: only while their settings are open in the DPS tab - or one's being clicked)
        var show = small ? 0 : (config.DpsShowSpots ? dpsShowMask : 0) | (dpsPicking is >= 0 and <= 2 ? 1 << dpsPicking : 0);
        dpsShowMask = 0;
        if(show != 0) DrawDpsMarkers(self.Address, show);
    }

    private bool DpsAccepted(string uid) {
        if(dpsDenied.TryGetValue(uid, out var until) && until > DateTime.UtcNow) return false;   // (said no / stopped it: for a while)
        if(dpsOnce.Contains(uid)) return true;
        foreach(var p in config.SyncPairs) if(p.Uid == uid) return p.DpsOk;
        return AutoPrefForUid(uid)?.DpsOk ?? config.DefDpsOk;
    }

    private void DrawDpsPrompt() {
        if(!remotes.TryGetValue(dpsAsking, out var remote) || remote.Owner == 0) return;
        var name = NameOf(remote.Owner);
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.Pos + viewport.Size / 2, ImGuiCond.Always, new Vector2(0.5f, 0.5f));
        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse;
        if(!ImGui.Begin("##dpsprompt", flags)) { ImGui.End(); return; }
        ImGui.TextColored(new Vector4(1f, 0.6f, 0.85f, 1f), name);
        ImGui.SameLine(0, 4);
        var spotName = DpsNames[Math.Clamp(dpsAskingHole, 0, 2)];
        ImGui.TextUnformatted(dpsAskingBottom ? $"wants yours in their {spotName} (DPS)." : $"wants to put theirs in your {spotName} (DPS).");
        ImGui.Spacing();
        var width = 120 * ImGuiHelpers.GlobalScale;
        var row = width * 3 + ImGui.GetStyle().ItemSpacing.X * 2;
        var free = ImGui.GetContentRegionAvail().X - row;
        if(free > 0) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + free / 2);
        if(ImGui.Button("Accept Always", new Vector2(width, 0))) {
            if(config.SyncPairs.FirstOrDefault(p => p.Uid == dpsAsking) is { } pair) pair.DpsOk = true;
            else if(AutoPrefMakeForUid(dpsAsking, name) is { } auto) auto.DpsOk = true;
            else dpsOnce.Add(dpsAsking);
            Save();
        }
        ImGui.SameLine();
        if(ImGui.Button("Accept Once", new Vector2(width, 0))) dpsOnce.Add(dpsAsking);
        ImGui.SameLine();
        if(ImGui.Button("Deny", new Vector2(width, 0))) dpsDenied[dpsAsking] = DateTime.UtcNow.AddSeconds(20);
        ImGui.End();
    }

    // ---------------------------------------------------------------- sync

    private string DpsState() {
        var text = new StringBuilder();
        if(config.DpsOn && !SelfLalafell && config.DpsHoles is { Length: 3 } holes && holes.Any(h => h is { Set: true })) {
            text.Append(",\"dph\":[");
            for(var i = 0; i < 3; i++) {
                if(i > 0) text.Append(',');
                var h = holes[i];
                if(h is not { Set: true }) { text.Append('0'); continue; }
                text.Append('[').Append(F(h.At.X)).Append(',').Append(F(h.At.Y)).Append(',').Append(F(h.At.Z)).Append(',')
                    .Append(F(h.Way.X)).Append(',').Append(F(h.Way.Y)).Append(',').Append(F(h.Way.Z)).Append(',')
                    .Append(F(h.InOut)).Append(',').Append(F(h.Tilt)).Append(',').Append(F(h.Turn)).Append(',')
                    .Append(F(h.Inside.X)).Append(',').Append(F(h.Inside.Y)).Append(',').Append(F(h.Inside.Z)).Append(',')
                    .Append(F(h.MidAlong)).Append(',').Append(F(h.Mid.X)).Append(',').Append(F(h.Mid.Y)).Append(',').Append(F(h.Mid.Z)).Append(']');
            }
            text.Append(']');
        }
        if(dpsTarget != 0 && dpsTo.Length > 0) text.Append(",\"dp\":[\"").Append(dpsTo).Append("\",").Append(dpsHole).Append(',').Append(dpsBottom ? 1 : 0).Append(']');
        // (whom you've said yes to, of those asking now)
        var first = true;
        foreach(var remote in remotes.Values) {
            if(remote.Owner == 0 || remote.Dps.To.Length == 0 || remote.Dps.To != MyIdent() || !DpsAccepted(remote.Uid)) continue;
            if(IdentOf(remote.Owner) is not { Length: > 0 } ident) continue;
            text.Append(first ? ",\"dpk\":[\"" : ",\"").Append(ident).Append('"');
            first = false;
        }
        if(!first) text.Append(']');
        return text.ToString();
    }

    private void ReceiveDps(RemotePlayer remote, JsonElement d) {
        var side = remote.Dps;
        var (hadTo, hadHole, hadBottom) = (side.To, side.Hole, side.Bottom);
        side.To = string.Empty;
        side.Accepts.Clear();
        for(var i = 0; i < 3; i++) side.Holes[i] = null;
        if(d.TryGetProperty("dph", out var holes) && holes.ValueKind == JsonValueKind.Array && holes.GetArrayLength() == 3)
            for(var i = 0; i < 3; i++) {
                var h = holes[i];
                if(h.ValueKind != JsonValueKind.Array || h.GetArrayLength() != 16 || Vec(h, 0, 16) is not { } at || Vec(h, 3, 16) is not { } way || Vec(h, 9, 16) is not { } insideBy ||
                   Vec(h, 13, 16) is not { } midBy || Finite(h[12]) is not { } midAlong) continue;
                if(Finite(h[6]) is not { } inOut || Finite(h[7]) is not { } tilt || Finite(h[8]) is not { } turn) continue;
                // (every number from a pair: in range, or the spot isn't taken)
                if(at.Length() > 1.5f || way.LengthSquared() < 0.25f || way.LengthSquared() > 4f) continue;
                side.Holes[i] = new DpsHole { Set = true, At = at, Way = Vector3.Normalize(way), InOut = Math.Clamp(inOut, -0.1f, 0.1f), Tilt = Math.Clamp(tilt, -60f, 60f), Turn = Math.Clamp(turn, -60f, 60f),
                    Inside = Vector3.Clamp(insideBy, new Vector3(-0.3f), new Vector3(0.3f)),
                    MidAlong = Math.Clamp(midAlong, 0.05f, 0.95f), Mid = Vector3.Clamp(midBy, new Vector3(-0.3f), new Vector3(0.3f)) };
            }
        if(d.TryGetProperty("dp", out var dp) && dp.ValueKind == JsonValueKind.Array && dp.GetArrayLength() is 2 or 3 && dp[0].ValueKind == JsonValueKind.String &&
           dp[1].ValueKind == JsonValueKind.Number && dp[1].TryGetInt32(out var which) && which is >= 0 and <= 2 && dp[0].GetString() is { Length: > 0 and <= 96 } to) {
            side.To = to;
            side.Hole = which;
            side.Bottom = dp.GetArrayLength() == 3 && dp[2].ValueKind == JsonValueKind.Number && dp[2].TryGetInt32(out var role) && role == 1;
            // (something new, and it's with you: it replaces what you had going with them)
            if((to != hadTo || which != hadHole || side.Bottom != hadBottom) && to == MyIdent()) side.Fresh = true;
        }
        if(side.To.Length == 0) { side.Fresh = false; side.Said = string.Empty; }
        if(d.TryGetProperty("dpk", out var ok) && ok.ValueKind == JsonValueKind.Array)
            foreach(var one in ok.EnumerateArray())
                if(one.ValueKind == JsonValueKind.String && one.GetString() is { Length: > 0 and <= 96 } ident && side.Accepts.Count < 8) side.Accepts.Add(ident);
    }

    // ---------------------------------------------------------------- where a spot is

    /// <summary>A spot on someone as posed now: where it is and the way in (world).</summary>
    private bool DpsHoleWorld(nint actor, int which, DpsHole hole, out Vector3 at, out Vector3 way) =>
        DpsHoleWorld(actor, which, hole, out at, out way, out _, out _);

    // (where the way in heads for, against the spine bone: a little under and in front of it - as the animations' rigs
    // have the shaft's end; the mouth: the neck bone itself)
    private static Vector3 DpsInsideAt(int which) => which == 2 ? Vector3.Zero : new Vector3(0f, -0.035f, 0.04f);

    /// <summary>...and the two points it goes by after the spot (world): the one between, and the one inside (as far
    /// in as it goes).</summary>
    private unsafe bool DpsHoleWorld(nint actor, int which, DpsHole hole, out Vector3 at, out Vector3 way, out Vector3 midAt, out Vector3 insideAt) {
        at = way = midAt = insideAt = default;
        var pose = Pose(actor, out _);
        if(pose == null || pose->ModelInSync == 0 || !Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return false;
        if(!Read(pose, BoneIndex(HandBody(actor), pose, DpsBone(which)), out var boneAt, out var boneTurn)) return false;
        const float deg = MathF.PI / 180;
        var body = HandBody(actor);
        var spot = boneAt + Vector3.Transform(hole.At, boneTurn);
        // the way in: from the spot toward the middle of the body - a spine bone inside it (the belly's; the mouth: the
        // neck's), so the tip heads up inside along the spine instead of straight through. (No such bone: as clicked.)
        var modelWay = SafeNormal(Vector3.Transform(hole.Way, boneTurn), Vector3.UnitZ);
        // (everything set "left / up / forward" is in the BODY's own directions there - turned as its bones are turned
        // from how they rest: lying down, bent over, on all fours, "up" is still toward the head)
        var anchor = BoneIndex(body, pose, DpsBone(which));
        var lean = ReferenceModelTurn(pose, anchor, out var anchorRest) ? Quaternion.Normalize(boneTurn * Quaternion.Inverse(anchorRest)) : Quaternion.Identity;
        if(!float.IsFinite(lean.W)) lean = Quaternion.Identity;
        var insideBone = BoneIndex(body, pose, DpsInside(which));
        var hasInside = Read(pose, insideBone, out var inside, out var insideTurn);
        if(hasInside) {
            var insideLean = ReferenceModelTurn(pose, insideBone, out var insideRest) ? Quaternion.Normalize(insideTurn * Quaternion.Inverse(insideRest)) : lean;
            if(!float.IsFinite(insideLean.W)) insideLean = lean;
            inside += Vector3.Transform(DpsInsideAt(which) + hole.Inside, insideLean);
            if(Vector3.Distance(inside, spot) > 0.03f) modelWay = SafeNormal(inside - spot, modelWay);
        }
        // (tipped up / down, turned left / right - in the body's own axes)
        var tipped = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -hole.Tilt * deg) * Quaternion.CreateFromAxisAngle(Vector3.UnitY, hole.Turn * deg);
        modelWay = SafeNormal(Vector3.Transform(Vector3.Transform(Vector3.Transform(modelWay, Quaternion.Inverse(lean)), tipped), lean), modelWay);
        var model = spot + modelWay * (hole.InOut / MathF.Max(rootScale.Y, 0.01f));
        at = rootAt + Vector3.Transform(model * rootScale, rootTurn);
        // (the inside point as the tilt / turn leave it: as deep as it was, along the way in - and the point between:
        // part of the way there, moved off the line as set)
        var deep = hasInside ? MathF.Max(Vector3.Distance(inside, spot), 0.03f) : 0.12f;
        var modelInside = model + modelWay * deep;
        var modelMid = Vector3.Lerp(model, modelInside, Math.Clamp(hole.MidAlong, 0.05f, 0.95f)) + Vector3.Transform(hole.Mid, lean);
        insideAt = rootAt + Vector3.Transform(modelInside * rootScale, rootTurn);
        midAt = rootAt + Vector3.Transform(modelMid * rootScale, rootTurn);
        way = SafeNormal(Vector3.Transform(modelWay, rootTurn), Vector3.UnitZ);
        return float.IsFinite(at.X) && float.IsFinite(at.Y) && float.IsFinite(at.Z);
    }

    /// <summary>The shaft's bones, base to tip - the erect ones, unless they're shrunk away (then the soft ones).</summary>
    private bool DpsChain(nint actor, out int[] chain) => DpsChain(actor, out chain, out _);

    private unsafe bool DpsChain(nint actor, out int[] chain, out int which) {
        chain = Array.Empty<int>();
        which = 0;
        var pose = Pose(actor, out _);
        if(pose == null) return false;
        var body = HandBody(actor);
        foreach(var def in ZoneDef.All) {
            if(def.Kind != ZoneKind.Penis || def.Chains == null) continue;
            for(var c = 0; c < def.Chains.Length; c++) {
                var names = def.Chains[c];
                var found = new List<int>();
                foreach(var name in names) { var index = BoneIndex(body, pose, name); if(index >= 0) found.Add(index); }
                if(found.Count < 3) continue;
                if(PeekModel(pose, found[0], out var first) && MathF.Abs(first.Scale.X) < 0.2f) continue;   // (not the one showing)
                chain = found.ToArray();
                which = c;
                return true;
            }
        }
        return false;
    }

    // ---------------------------------------------------------------- the bend (render)

    private unsafe void ApplyDps() {
        var list = dpsNow;
        if(list.Length == 0) return;
        foreach(var (from, on, which, hole) in list) {
            if(from == 0 || on == 0) continue;
            try { DpsBend(from, on, which, hole); }
            catch(Exception ex) { Log.Warning($"[dps] {ex.Message}"); }
        }
    }

    private unsafe void DpsBend(nint from, nint on, int which, DpsHole hole) {
        var pose = Pose(from, out _);
        if(pose == null || pose->ModelInSync == 0 || !Root(from, out var rootAt, out var rootTurn, out var rootScale)) return;
        if(!DpsChain(from, out var chain, out var whichChain) || !DpsHoleWorld(on, which, hole, out var holeAt, out _, out var holeMid, out var holeInside)) return;
        var body = HandBody(from);
        // from what the game (and the bounce) left - not from last frame's bend
        var starts = new Dictionary<int, hkQsTransformf>();
        foreach(var index in Subtree(body, pose, chain[0])) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) return;
            var start = StartOf(body, index, *bone);
            *bone = start;
            starts[index] = start;
        }
        // the spot in this body's own space
        var size = MathF.Max(rootScale.Y, 0.01f);
        var undo = Quaternion.Inverse(rootTurn);
        var entry = Vector3.Transform(holeAt - rootAt, undo) / size;
        var between = Vector3.Transform(holeMid - rootAt, undo) / size;
        var deepest = Vector3.Transform(holeInside - rootAt, undo) / size;
        // the shaft: each joint's place along it
        var count = chain.Length;
        // What's done to the joints after us (Customize+ & co, where they come after) is known, joint by joint: so the
        // bend is worked out on the joints as they'll be drawn, and what's written is what gets drawn so
        var model = dpsAfter.TryGetValue(from, out var known) && known.Shift.Length == count ? known : null;
        // (only while it tells where the joints are drawn: one that's out by centimetres - a big Customize+ profile it hasn't
        // got the measure of, or never will - isn't gone by; the bend's made on the joints as the game has them, steady)
        var modelOff = false;
        if(model != null)
            for(var i = 0; i < count; i++) {
                var wrong = i > 0 && model.Carried[i] ? model.ErrCarried[i] : model.ErrOwn[i];
                if(wrong <= 0.03f && (model.Carried[i] || model.Shift[i].Length() <= 1f) && float.IsFinite(wrong)) continue;
                model = null; modelOff = true;
                break;
            }
        var startAt = new Vector3[count];
        var startTurn = new Quaternion[count];
        for(var i = 0; i < count; i++) {
            if(!starts.TryGetValue(chain[i], out var joint)) return;
            startAt[i] = ToVector(joint.Translation);
            startTurn[i] = DpsQ(joint);
        }
        var places = new Vector3[count];
        var turns = new Quaternion[count];
        DpsDrawn(model, startAt, startTurn, places, turns);
        for(var i = 0; i < count; i++) if(!float.IsFinite(places[i].X + places[i].Y + places[i].Z) || !float.IsFinite(turns[i].W)) return;
        var along = new float[count];
        for(var i = 1; i < count; i++) along[i] = along[i - 1] + Vector3.Distance(places[i], places[i - 1]);
        var tip = count > 1 ? along[count - 1] - along[count - 2] : 0.03f;
        // (the skin goes on past the last joint - the glans: as far as this body's own model does, where that's known)
        if(dpsTips.TryGetValue(from, out var past) && whichChain < past.Length && past[whichChain] > 0) tip = MathF.Max(tip, past[whichChain] * along[count - 1]);
        var length = along[count - 1] + tip;
        if(length < 0.01f || !float.IsFinite(length)) return;
        var baseAt = places[0];
        var toEntry = entry - baseAt;
        var far = toEntry.Length();
        if(!float.IsFinite(far) || far < 1e-4f) return;
        // (out of reach: not bent at all; coming closer: it points at the spot more and more; in reach: all the way)
        var reach = Math.Clamp((2.2f * length - far) / (0.95f * length), 0f, 1f);
        dpsWeight.TryGetValue(from, out var eased);
        eased = Math.Clamp(eased + (reach > 0 ? 1 : -1) * Math.Clamp(lastDt, 0f, 0.1f) / 0.35f, 0f, 1f);
        dpsWeight[from] = eased;
        var weight = SmoothStep(reach) * SmoothStep(eased);
        var keptAll = new float[count];
        Array.Fill(keptAll, 1f);
        if(DpsLogging(from, on)) {
            dpsLog!.Append("R f=").Append(renderFrame).Append(" dt=").Append(LogN(lastDt)).Append(" spot=").Append(which).Append(" joints=").Append(count)
                .Append(" w=").Append(LogN(weight)).Append(" reach=").Append(LogN(reach)).Append(" far=").Append(LogN(far)).Append(" len=").Append(LogN(length)).Append(" tip=").Append(LogN(tip))
                .Append(" size=").Append(LogN(size)).Append(" base=").Append(LogV(baseAt)).Append(" start=").Append(LogV(entry)).Append(" mid=").Append(LogV(between)).Append(" end=").Append(LogV(deepest)).Append('\n');
            if(model == null) dpsLog.Append(modelOff ? "  after: not gone by (out by too much)\n" : "  after: none\n");
            else for(var i = 0; i < count; i++)
                dpsLog.Append("  after j").Append(i).Append(model.Carried[i] ? " carried" : " own").Append(" shift=").Append(LogV(model.Shift[i])).Append(" turn=").Append(LogQ(model.Turn[i]))
                    .Append(" grow=").Append(LogN(model.Grow[i])).Append(" lean=").Append(LogQ(model.Lean[i])).Append(" cturn=").Append(LogQ(model.CarriedTurn[i]))
                    .Append(" errOwn=").Append(LogN(model.ErrOwn[i] * 1000)).Append(" errCarried=").Append(LogN(model.ErrCarried[i] * 1000)).Append('\n');
        }
        if(weight <= 0.001f) { DpsLeftAs(from, pose, chain, keptAll); return; }
        // the line it follows: straight to the spot, then on along the way in
        var line = new[] { baseAt, entry, between, deepest };
        Vector3 Path(float s) => DpsPath(line, length * 0.22f, s);
        // as deep as it goes: the point between the spot and the inside point. What's past it is pushed into itself -
        // only that part: the joints past the point bunched up at it and shrunk away (the tip with them), the rest of
        // the shaft left as it is
        var room = far + Vector3.Distance(between, entry);
        float Pushed(float s) => s <= room ? s : s + (room + (s - room) * DpsPastStop - s) * weight;
        var bentAt = (Vector3[])places.Clone();
        var bentTurn = (Quaternion[])turns.Clone();
        var shrunk = new float[count];
        Array.Fill(shrunk, 1f);
        for(var i = 0; i < count; i++) {
            var at = bentAt[i];
            Vector3 now, want;
            if(i < count - 1) {
                now = bentAt[i + 1] - at;
                want = Path(Pushed(along[i + 1])) - at;
            } else {
                // (the last joint: on the way the one before it points, toward where the tip belongs)
                now = at - bentAt[i - 1];
                want = Path(Pushed(along[i] + tip)) - at;
            }
            if(now.LengthSquared() < 1e-10f || want.LengthSquared() < 1e-10f) continue;
            // (this joint and all past it, round it)
            var round = Quaternion.Slerp(Quaternion.Identity, FromTo(now, want), weight);
            for(var k = i; k < count; k++) {
                bentAt[k] = at + Vector3.Transform(bentAt[k] - at, round);
                bentTurn[k] = Quaternion.Normalize(round * bentTurn[k]);
            }
            // (pushed in: the next joint slid back along this one, as much as its stretch of the shaft is past the point -
            // and this joint's own skin shrunk by as much)
            var end = i < count - 1 ? along[i + 1] : along[i] + tip;
            var span = end - along[i];
            if(span < 1e-5f || end <= room) continue;
            var kept = Math.Clamp((Pushed(end) - Pushed(along[i])) / span, 0.02f, 1f);
            keptAll[i] = kept;
            if(i < count - 1) {
                var by = (bentAt[i + 1] - at) * (kept - 1);
                for(var k = i + 1; k < count; k++) bentAt[k] += by;
            }
            shrunk[i] = MathF.Max(kept, DpsSmallest);
        }
        // as to be written: what comes after us taken back off
        var leftAt = new Vector3[count];
        var leftTurn = new Quaternion[count];
        DpsUndrawn(model, bentAt, bentTurn, leftAt, leftTurn);
        for(var i = 0; i < count; i++)
            if(!float.IsFinite(leftAt[i].X + leftAt[i].Y + leftAt[i].Z) || !float.IsFinite(leftTurn[i].W)) { DpsLeftAs(from, pose, chain, keptAll); return; }
        // written: the joints so; whatever else hangs off one goes with it
        var jointOf = new Dictionary<int, int>(count);
        for(var i = 0; i < count; i++) jointOf[chain[i]] = i;
        var parents = pose->Skeleton->ParentIndices;
        foreach(var (index, start) in starts) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            var result = start;
            Vector3 at;
            Quaternion turn;
            if(jointOf.TryGetValue(index, out var self)) {
                at = leftAt[self];
                turn = leftTurn[self];
                result.Scale.X *= shrunk[self]; result.Scale.Y *= shrunk[self]; result.Scale.Z *= shrunk[self];
            } else {
                var above = index;
                var joint = -1;
                for(var step = 0; step < 64 && above >= 0 && above < parents.Length; step++) {
                    above = parents[above];
                    if(jointOf.TryGetValue(above, out joint)) break;
                    joint = -1;
                }
                if(joint < 0) continue;
                var carry = Quaternion.Normalize(leftTurn[joint] * Quaternion.Inverse(startTurn[joint]));
                at = leftAt[joint] + Vector3.Transform(ToVector(start.Translation) - startAt[joint], carry);
                turn = Quaternion.Normalize(carry * DpsQ(start));
            }
            result.Translation.X = at.X; result.Translation.Y = at.Y; result.Translation.Z = at.Z;
            result.Rotation.X = turn.X; result.Rotation.Y = turn.Y; result.Rotation.Z = turn.Z; result.Rotation.W = turn.W;
            *bone = result;
            body.Last[index] = new Written { Valid = true, Base = start, Result = result };
        }
        if(DpsLogging(from, on)) {
            dpsLog!.Append("  room=").Append(LogN(room)).Append('\n');
            for(var i = 0; i < count; i++)
                dpsLog.Append("  j").Append(i).Append(" along=").Append(LogN(along[i])).Append(" pushed=").Append(LogN(Pushed(along[i]))).Append(" kept=").Append(LogN(keptAll[i]))
                    .Append(" game=").Append(LogV(startAt[i])).Append(LogQ(startTurn[i])).Append(" was=").Append(LogV(places[i])).Append(" bent=").Append(LogV(bentAt[i])).Append(LogQ(bentTurn[i]))
                    .Append(" left=").Append(LogV(leftAt[i])).Append(LogQ(leftTurn[i])).Append(" shrunk=").Append(LogN(shrunk[i])).Append('\n');
        }
        DpsLeftAs(from, pose, chain, keptAll);
    }

    /// <summary>What's done to a shaft's joints after us, as measured. Each joint either on its own (moved and turned
    /// by a fixed amount in its own space, whatever the one before it got) or carried by the one before it (what that
    /// one got goes on to it: its stretch from it grown and leant by a fixed amount, then its own turn). Which of the
    /// two a joint is shows in which one keeps telling where it's drawn.</summary>
    private sealed class DpsAfter {
        public readonly Vector3[] Shift;
        public readonly Quaternion[] Turn, Lean, CarriedTurn;
        public readonly float[] Grow, ErrOwn, ErrCarried;
        public readonly bool[] Carried;
        public DpsAfter(int count) {
            Shift = new Vector3[count];
            Turn = new Quaternion[count]; Lean = new Quaternion[count]; CarriedTurn = new Quaternion[count];
            Grow = new float[count]; ErrOwn = new float[count]; ErrCarried = new float[count];
            Carried = new bool[count];
            for(var i = 0; i < count; i++) { Turn[i] = Lean[i] = CarriedTurn[i] = Quaternion.Identity; Grow[i] = 1f; }
        }
    }

    /// <summary>The joints as they'll be drawn, from the joints as written.</summary>
    private static void DpsDrawn(DpsAfter? m, Vector3[] at, Quaternion[] turn, Vector3[] drawnAt, Quaternion[] drawnTurn) {
        for(var i = 0; i < at.Length; i++) {
            if(m == null) { drawnAt[i] = at[i]; drawnTurn[i] = turn[i]; continue; }
            if(i == 0 || !m.Carried[i]) {
                drawnAt[i] = at[i] + Vector3.Transform(m.Shift[i], turn[i]);
                drawnTurn[i] = Quaternion.Normalize(turn[i] * m.Turn[i]);
                continue;
            }
            var local = Vector3.Transform(at[i] - at[i - 1], Quaternion.Inverse(turn[i - 1]));
            drawnAt[i] = drawnAt[i - 1] + Vector3.Transform(Vector3.Transform(local, m.Lean[i]) * m.Grow[i], drawnTurn[i - 1]);
            var carry = drawnTurn[i - 1] * Quaternion.Inverse(turn[i - 1]);
            drawnTurn[i] = Quaternion.Normalize(carry * turn[i] * m.CarriedTurn[i]);
        }
    }

    /// <summary>The joints to write, for them to be drawn as given.</summary>
    private static void DpsUndrawn(DpsAfter? m, Vector3[] drawnAt, Quaternion[] drawnTurn, Vector3[] at, Quaternion[] turn) {
        for(var i = 0; i < at.Length; i++) {
            if(m == null) { at[i] = drawnAt[i]; turn[i] = drawnTurn[i]; continue; }
            if(i == 0 || !m.Carried[i]) {
                turn[i] = Quaternion.Normalize(drawnTurn[i] * Quaternion.Inverse(m.Turn[i]));
                at[i] = drawnAt[i] - Vector3.Transform(m.Shift[i], turn[i]);
                continue;
            }
            var carry = drawnTurn[i - 1] * Quaternion.Inverse(turn[i - 1]);
            turn[i] = Quaternion.Normalize(Quaternion.Inverse(carry) * drawnTurn[i] * Quaternion.Inverse(m.CarriedTurn[i]));
            var local = Vector3.Transform(drawnAt[i] - drawnAt[i - 1], Quaternion.Inverse(drawnTurn[i - 1]));
            at[i] = at[i - 1] + Vector3.Transform(Vector3.Transform(local, Quaternion.Inverse(m.Lean[i])) / MathF.Max(m.Grow[i], 0.05f), turn[i - 1]);
        }
    }

    private static float DpsAngle(Quaternion a, Quaternion b) => 2 * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(a, b)), 0f, 1f));

    // by character: its shaft's joints as we left them this frame - and what's done to them after that, as measured
    private readonly Dictionary<nint, (int Frame, hkQsTransformf[] Joints, float[] Kept)> dpsLeft = new();
    private static Quaternion DpsQ(hkQsTransformf t) => new(t.Rotation.X, t.Rotation.Y, t.Rotation.Z, t.Rotation.W);
    private readonly Dictionary<nint, DpsAfter> dpsAfter = new();

    private unsafe void DpsLeftAs(nint from, hkaPose* pose, int[] chain, float[] kept) {
        var joints = new hkQsTransformf[chain.Length];
        for(var i = 0; i < chain.Length; i++) {
            var bone = BoneAt(pose, chain[i], hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) return;
            joints[i] = *bone;
        }
        if(dpsLeft.Count > 64) dpsLeft.Clear();
        dpsLeft[from] = (renderFrame, joints, kept);
    }

    /// <summary>(UI) The shaft as it's drawn against how we left it: what came after us.</summary>
    private unsafe void DpsMeasureAfter(nint actor) {
        try {
            if(!dpsLeft.TryGetValue(actor, out var left) || renderFrame - left.Frame > 2) { dpsAfter.Remove(actor); return; }
            var pose = Pose(actor, out _);
            if(pose == null || pose->ModelInSync == 0 || !DpsChain(actor, out var chain) || chain.Length != left.Joints.Length || chain.Length < 2) return;
            var count = chain.Length;
            var at = new Vector3[count];
            var turn = new Quaternion[count];
            var drawnAt = new Vector3[count];
            var drawnTurn = new Quaternion[count];
            var drawnScale = new Vector3[count];
            var any = false;
            for(var i = 0; i < count; i++) {
                if(!PeekModel(pose, chain[i], out var drawn)) return;
                at[i] = ToVector(left.Joints[i].Translation);
                turn[i] = DpsQ(left.Joints[i]);
                drawnAt[i] = ToVector(drawn.Translation);
                drawnTurn[i] = DpsQ(drawn);
                drawnScale[i] = ToVector(drawn.Scale);
                // (drawn metres from where it was left: nothing to learn from - and what was learnt so far put it there: forgotten,
                // or it's never measured again and stays as it is)
                if(!float.IsFinite(drawnAt[i].X + drawnAt[i].Y + drawnAt[i].Z) || !float.IsFinite(drawnTurn[i].W) || Vector3.Distance(drawnAt[i], at[i]) > 3f) { dpsAfter.Remove(actor); return; }
                any |= Vector3.Distance(drawnAt[i], at[i]) > 0.0005f || DpsAngle(turn[i], drawnTurn[i]) > 0.01f;
            }
            if(dpsLog != null && dpsLog.Length < 2_000_000 && (dpsLogWho == 0 || dpsNow.Any(a => a.Item1 == actor && (a.Item1 == dpsLogWho || a.Item2 == dpsLogWho)))) {
                dpsLog.Append("U f=").Append(renderFrame).Append(" left f=").Append(left.Frame).Append('\n');
                for(var i = 0; i < count; i++)
                    dpsLog.Append("  j").Append(i).Append(" drawn=").Append(LogV(drawnAt[i])).Append(LogQ(drawnTurn[i])).Append(" scale=").Append(LogV(drawnScale[i]))
                        .Append(" left=").Append(LogV(at[i])).Append(LogQ(turn[i])).Append(" scale=").Append(LogV(ToVector(left.Joints[i].Scale))).Append('\n');
            }
            // (nothing came after: as it is)
            if(!any) { dpsAfter.Remove(actor); return; }
            dpsAfter.TryGetValue(actor, out var old);
            if(old != null && old.Shift.Length != count) old = null;
            var m = new DpsAfter(count);
            for(var i = 0; i < count; i++) {
                // on its own: how far it was moved and how it was turned, in its own space as we left it
                var back = Quaternion.Inverse(turn[i]);
                var shift = Vector3.Transform(drawnAt[i] - at[i], back);
                var own = Quaternion.Normalize(back * drawnTurn[i]);
                // carried: its stretch from the joint before it, in that one's space - as left and as drawn
                var grow = old?.Grow[i] ?? 1f;
                var lean = old?.Lean[i] ?? Quaternion.Identity;
                var carriedTurn = Quaternion.Identity;
                float errOwn = 0, errCarried = 0;
                if(i > 0) {
                    var local = Vector3.Transform(at[i] - at[i - 1], Quaternion.Inverse(turn[i - 1]));
                    var localDrawn = Vector3.Transform(drawnAt[i] - drawnAt[i - 1], Quaternion.Inverse(drawnTurn[i - 1]));
                    if(local.Length() > 1e-4f && localDrawn.Length() > 1e-5f) {
                        grow = Math.Clamp(localDrawn.Length() / local.Length(), 0.05f, 20f);
                        lean = FromTo(local, localDrawn);
                    }
                    var carry = drawnTurn[i - 1] * Quaternion.Inverse(turn[i - 1]);
                    carriedTurn = Quaternion.Normalize(Quaternion.Inverse(carry * turn[i]) * drawnTurn[i]);
                    // (how well each way told where this one's drawn, from what was known before)
                    if(old != null) {
                        var span = MathF.Max(localDrawn.Length(), 0.01f);
                        errOwn = Vector3.Distance(drawnAt[i], at[i] + Vector3.Transform(old.Shift[i], turn[i])) + span * DpsAngle(old.Turn[i], own);
                        errCarried = Vector3.Distance(drawnAt[i], drawnAt[i - 1] + Vector3.Transform(Vector3.Transform(local, old.Lean[i]) * old.Grow[i], drawnTurn[i - 1]))
                                     + span * DpsAngle(old.CarriedTurn[i], carriedTurn);
                    }
                }
                if(!float.IsFinite(shift.X + shift.Y + shift.Z) || !float.IsFinite(own.W) || !float.IsFinite(carriedTurn.W) || !float.IsFinite(lean.W) || !float.IsFinite(grow)) return;
                if(old != null) {
                    static Quaternion Ease(Quaternion before, Quaternion measured) => Quaternion.Normalize(Quaternion.Slerp(before, Quaternion.Dot(before, measured) < 0 ? Quaternion.Negate(measured) : measured, 0.5f));
                    shift = Vector3.Lerp(old.Shift[i], shift, 0.5f);
                    own = Ease(old.Turn[i], own);
                    carriedTurn = Ease(old.CarriedTurn[i], carriedTurn);
                    lean = Ease(old.Lean[i], lean);
                    grow = old.Grow[i] + (grow - old.Grow[i]) * 0.5f;
                    m.ErrOwn[i] = old.ErrOwn[i] * 0.8f + errOwn * 0.2f;
                    m.ErrCarried[i] = old.ErrCarried[i] * 0.8f + errCarried * 0.2f;
                    // (the other way only when it's clearly the one that tells it)
                    m.Carried[i] = old.Carried[i];
                    if(i > 0 && !m.Carried[i] && m.ErrCarried[i] < 0.5f * m.ErrOwn[i] - 0.0003f) m.Carried[i] = true;
                    else if(m.Carried[i] && m.ErrOwn[i] < 0.5f * m.ErrCarried[i] - 0.0003f) m.Carried[i] = false;
                }
                m.Shift[i] = shift; m.Turn[i] = own; m.Grow[i] = grow; m.Lean[i] = lean; m.CarriedTurn[i] = carriedTurn;
            }
            if(dpsAfter.Count > 64) dpsAfter.Clear();
            dpsAfter[actor] = m;
        } catch(Exception ex) { Log.Warning($"[dps] measure: {ex.Message}"); }
    }

    // ---------------------------------------------------------------- a recording (/slappy dps log): off unless asked for

    private System.Text.StringBuilder? dpsLog;
    private long dpsLogUntil;
    private nint dpsLogWho;

    private static string LogN(float v) => v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
    private static string LogV(Vector3 v) => $"[{LogN(v.X)},{LogN(v.Y)},{LogN(v.Z)}]";
    private static string LogQ(Quaternion q) => $"[{LogN(q.X)},{LogN(q.Y)},{LogN(q.Z)},{LogN(q.W)}]";

    private bool DpsLogging(nint from, nint on) => dpsLog != null && dpsLog.Length < 2_000_000 && (dpsLogWho == 0 || from == dpsLogWho || on == dpsLogWho);

    /// <summary>(/slappy dps log [seconds]) What the bend does, frame by frame, for a few seconds - with your target
    /// (or everyone it's going on with, without one): into a file and onto the clipboard.</summary>
    private void DpsLogStart(float seconds) {
        if(dpsLog != null) { Chat.Print("[Slappy & Grabby] DPS: already recording."); return; }
        if(dpsNow.Length == 0) { Chat.Print("[Slappy & Grabby] DPS: nothing's going on to record - start it first."); return; }
        seconds = float.IsFinite(seconds) ? Math.Clamp(seconds, 0.5f, 10f) : 3f;
        dpsLogWho = Targets.Target?.Address ?? 0;
        if(dpsLogWho != 0 && !dpsNow.Any(a => a.Item1 == dpsLogWho || a.Item2 == dpsLogWho)) dpsLogWho = 0;
        dpsLog = new System.Text.StringBuilder();
        dpsLog.Append("dps log ").Append(typeof(Plugin).Assembly.GetName().Version).Append(" - R: the bend (render), then each joint as it was / as left; U: the same joints as drawn (after everything else)\n");
        dpsLogUntil = Environment.TickCount64 + (long)(seconds * 1000);
        Chat.Print($"[Slappy & Grabby] DPS: recording for {seconds:0.#} s{(dpsLogWho != 0 ? " (your target's)" : string.Empty)}...");
    }

    private void DpsLogTick() {
        if(dpsLog == null || Environment.TickCount64 < dpsLogUntil) return;
        var text = dpsLog.ToString();
        dpsLog = null;
        try {
            var path = System.IO.Path.Combine(Interface.GetPluginConfigDirectory(), "dps_log.txt");
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, text);
            ImGui.SetClipboardText(text.Length > 400_000 ? text[..400_000] : text);
            Chat.Print($"[Slappy & Grabby] DPS: recorded ({text.Length / 1024} KB) - on the clipboard, and in {path}");
        } catch(Exception ex) { Chat.Print($"[Slappy & Grabby] DPS: the recording couldn't be saved - {ex.Message}"); }
    }

    // by character: how far its shaft's skin goes on past the last joint, as a share of the shaft's length - per chain
    private readonly Dictionary<nint, float[]> dpsTips = new();

    /// <summary>(UI) A character's shaft measured once: where its skin ends past the last joint (from its own model).</summary>
    private void DpsLearnTip(nint actor) {
        if(actor == 0 || dpsTips.ContainsKey(actor)) return;
        RequestSkin(actor);
        if(!skins.TryGetValue(actor, out var cloud) || !cloud.Done) return;
        var past = new float[2];
        foreach(var v in cloud.Vertices)
            if(v.Kind == ZoneKind.Penis && v.Chain is >= 0 and < 2 && float.IsFinite(v.T) && v.T - 1 > past[v.Chain]) past[v.Chain] = MathF.Min(v.T - 1, 0.6f);
        if(dpsTips.Count > 64) dpsTips.Clear();
        dpsTips[actor] = past;
    }

    private const float DpsPastStop = 0.08f;   // (what's past the point keeps this much of its length: bunched up just behind it)
    private const float DpsSmallest = 0.2f;    // (and a joint all the way past it shrinks to this)

    /// <summary>A bone and everything hanging off it moved (model space).</summary>
    private static unsafe void DpsSlide(Body body, hkaPose* pose, int root, Vector3 by, HashSet<int> touched) {
        if(!float.IsFinite(by.X) || !float.IsFinite(by.Y) || !float.IsFinite(by.Z)) return;
        foreach(var index in Subtree(body, pose, root)) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            touched.Add(index);
            bone->Translation.X += by.X; bone->Translation.Y += by.Y; bone->Translation.Z += by.Z;
        }
    }

    // ---------------------------------------------------------------- setting a spot up (a click on yourself)

    /// <summary>Setting one of your spots up: the dot under the mouse on your own body, a click keeps it. True: the
    /// mouse is this's (no grab starts under it).</summary>
    private unsafe bool UpdateDpsPick() {
        if(dpsPicking is < 0 or > 2 || SelfLalafell) { dpsPicking = -1; dpsMouseWas = true; return false; }
        var down = (GetAsyncKeyState(0x01) & 0x8000) != 0;
        var pressed = down && !dpsMouseWas;
        dpsMouseWas = down;
        if(Objects.LocalPlayer is not { } self || KeyDown(VirtualKey.ESCAPE) || Client.IsGPosing) { dpsPicking = -1; return false; }
        var which = dpsPicking;
        var io = ImGui.GetIO();
        var draw = ImGui.GetForegroundDrawList();
        var mouse = ImGui.GetMousePos();
        var hint = $"Click your {DpsNames[which]} on your own character (Esc: cancel)";
        draw.AddText(mouse + new Vector2(18, 8) + new Vector2(1, 1), 0xE0000000, hint);
        draw.AddText(mouse + new Vector2(18, 8), 0xFFFFFFFF, hint);
        if(io.WantCaptureMouse) return true;   // (over a window: its own)
        var pose = Pose(self.Address, out _);
        if(pose == null || !Root(self.Address, out var rootAt, out var rootTurn, out var rootScale) || !CameraPosition(out var camera)) return true;
        if(!Read(pose, BoneIndex(HandBody(self.Address), pose, DpsBone(which)), out var boneAt, out var boneTurn)) return true;
        Vector3 ToWorld(Vector3 model) => rootAt + Vector3.Transform(model * rootScale, rootTurn);
        (Vector3 Model, Vector3 Normal)? pick = null;
        // the skin under the mouse - of the layer nearest the camera, the point nearest the mouse
        RequestSkin(self.Address);
        if(skins.TryGetValue(self.Address, out var cloud) && cloud.Done && SkinNow(self.Address, cloud, dpsScratch)) {
            var wide = 26 * ImGuiHelpers.GlobalScale;
            var nearest = float.MaxValue;
            var candidates = new List<(int Index, float Depth, float Distance)>();
            for(var i = 0; i < dpsScratch.Count; i++) {
                var world = ToWorld(dpsScratch[i].Model);
                if(!GameGui.WorldToScreen(world, out var screen)) continue;
                var distance = Vector2.Distance(mouse, screen);
                if(distance >= wide) continue;
                var depth = Vector3.Distance(camera, world);
                nearest = MathF.Min(nearest, depth);
                candidates.Add((i, depth, distance));
            }
            var best = float.MaxValue;
            foreach(var c in candidates)
                if(c.Depth <= nearest + 0.035f && c.Distance < best) { best = c.Distance; pick = (dpsScratch[c.Index].Model, dpsScratch[c.Index].Normal); }
        }
        // the mouth (no body skin there): on the front of the face, where the mouse is over it
        if(pick == null && which == 2) {
            var centre = boneAt + Vector3.UnitZ * 0.085f;
            var spot = centre;
            for(var pass = 0; pass < 3; pass++) {
                const float step = 0.03f;
                if(!GameGui.WorldToScreen(ToWorld(spot), out var s0) || !GameGui.WorldToScreen(ToWorld(spot + Vector3.UnitX * step), out var sx) ||
                   !GameGui.WorldToScreen(ToWorld(spot + Vector3.UnitY * step), out var sy)) { spot = centre; break; }
                Vector2 ax = (sx - s0) / step, ay = (sy - s0) / step, need = mouse - s0;
                var det = ax.X * ay.Y - ax.Y * ay.X;
                if(MathF.Abs(det) < 1e-3f) break;
                spot += Vector3.UnitX * ((need.X * ay.Y - need.Y * ay.X) / det) + Vector3.UnitY * ((ax.X * need.Y - ax.Y * need.X) / det);
            }
            if(Vector3.Distance(spot, centre) < 0.14f) pick = (spot, Vector3.UnitZ);
        }
        if(pick is not { } hit) return true;
        if(GameGui.WorldToScreen(ToWorld(hit.Model), out var dot)) {
            draw.AddCircleFilled(dot, 5 * ImGuiHelpers.GlobalScale, 0xE0FFFFFF);
            draw.AddCircle(dot, 5 * ImGuiHelpers.GlobalScale, 0xC0000000, 16, 1.5f);
        }
        if(pressed) {
            // kept against its bone: the place, and the way in (into the skin there)
            var undo = Quaternion.Inverse(boneTurn);
            var hole = MyHole(which);
            hole.At = Vector3.Transform(hit.Model - boneAt, undo);
            hole.Way = SafeNormal(Vector3.Transform(-hit.Normal, undo), -Vector3.UnitZ);
            hole.Set = true;
            Save();
            dpsPicking = -1;
            Chat.Print($"[Slappy & Grabby] your {DpsNames[which]} is set.");
        }
        return true;
    }

    /// <summary>Your spots shown on you: a dot each, and a line the way in.</summary>
    private void DrawDpsMarkers(nint self, int which) {
        var draw = ImGui.GetForegroundDrawList();
        uint[] colours = { 0xFFB080FF, 0xFF60C0FF, 0xFFFFC060 };
        for(var i = 0; i < 3; i++) {
            if((which & (1 << i)) == 0) continue;
            if(MyHole(i) is not { Set: true } hole || !DpsHoleWorld(self, i, hole, out var at, out _, out var mid, out var inside)) continue;
            if(!GameGui.WorldToScreen(at, out var a) || !GameGui.WorldToScreen(inside, out var b) || !GameGui.WorldToScreen(mid, out var m)) continue;
            // (the spot, the line in by the point between - a small dot - and, a ring, where inside the body it heads for)
            draw.AddLine(a, m, colours[i], 2f);
            draw.AddLine(m, b, colours[i], 2f);
            draw.AddCircleFilled(m, 4.5f * ImGuiHelpers.GlobalScale, colours[i]);
            draw.AddCircle(m, 4.5f * ImGuiHelpers.GlobalScale, 0xFF000000, 12, 1.5f);
            draw.AddCircle(b, 5 * ImGuiHelpers.GlobalScale, colours[i], 16, 2f);
            draw.AddCircleFilled(a, 4 * ImGuiHelpers.GlobalScale, colours[i]);
            // (named: the start - the opening; the middle - as deep as it goes; the end - where it heads for)
            void Name(Vector2 p, string text) { draw.AddText(p + new Vector2(8, -7) + new Vector2(1, 1), 0xE0000000, text); draw.AddText(p + new Vector2(8, -7), colours[i], text); }
            Name(a, $"{DpsNames[i]}: start");
            Name(m, "middle");
            Name(b, "end");
        }
    }
}
