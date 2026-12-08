using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;

namespace GrabbySlappy;

// Kissing: like a grab, with the mouth for a hand. /slappy kiss turns it on and off; on, the grab key held and the
// left mouse button down on someone's skin puts your lips there - the back, the neck and the head lean in till the
// mouth's on the spot, the head turned to face the skin; held: it stays, the mouse moved: it follows; let go: back up.
//   - Only someone right by you (the body leans - it doesn't step).
//   - Not Lalafell, either side.
//   - Pairs see it (which spot: sent along - "ks"); on you, only from pairs whose touch you take.
public sealed partial class Plugin {
    internal bool kissMode;
    private (nint Actor, int Vertex)? kissMine;                 // (where your lips are wanted, right now)
    private Vector2 kissTilt, kissPressMouse;                   // (the head turned about on the spot, by where the mouse has gone since the click: degrees - side to side, up and down)
    private (nint Kisser, nint Target, int Vertex, Vector2 Tilt, int Sounds)[] kissNow = Array.Empty<(nint, nint, int, Vector2, int)>();   // (everyone's - made on the UI's side, read by the bone update)
    private Vector2 kissPickMouse;
    private DateTime kissPickAt;

    private const float KissWithin = 2.2f;      // (metres between the two of you)
    private const float KissMouthUp = 0.022f;   // (the lips from the head's joint: up and forward - metres at size 1)
    private const float KissMouthOut = 0.098f;

    // (the kisses' sounds: which lot - picked in the little window that's up while kissing's on; 0: none)
    private static readonly (string Name, string Family, int Takes)[] KissPacks = { ("Regular", "kiss_regular", 7), ("Wet", "kiss_wet", 14), ("Suckles", "kiss_suckle", 22) };

    private void DrawKissWindow() {
        if(!kissMode) return;
        var open = true;
        ImGui.SetNextWindowPos(ImGuiHelpers.MainViewport.Pos + new Vector2(60, 240) * ImGuiHelpers.GlobalScale, ImGuiCond.FirstUseEver);
        if(ImGui.Begin("Kissing###GrabbySlappyKiss", ref open, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoFocusOnAppearing)) {
            var now = Math.Clamp(config.KissSounds, 0, KissPacks.Length);
            var picked = now;
            for(var i = 0; i < KissPacks.Length; i++) if(ImGui.RadioButton(KissPacks[i].Name + "##kisssounds", now == i + 1)) picked = i + 1;
            if(ImGui.RadioButton("No sound##kisssounds", now == 0)) picked = 0;
            if(ImGui.Checkbox("Crouch and kneel##kisscrouch", ref config.KissCrouch)) Save();
            ImGui.Separator();
            ImGui.Button("Kiss their lips (hold)##kisslips");
            KissButton(ImGui.IsItemActive());
            if(picked != config.KissSounds) {
                config.KissSounds = picked;
                Save();
                if(picked > 0) PlaySoundOf(KissPacks[picked - 1].Family, KissPacks[picked - 1].Takes);   // (what it sounds like)
            }
        } else KissButton(false);
        ImGui.End();
        if(!open) KissCommand();
    }

    private bool kissByButton;

    /// <summary>Someone you may kiss: right by you, not a Lalafell; a player only if they're your pair.</summary>
    private bool KissAllowed(Dalamud.Game.ClientState.Objects.Types.IGameObject obj, Dalamud.Game.ClientState.Objects.Types.IGameObject self) {
        if(obj.Address == self.Address || !Allowed(obj) || HiddenForClone(obj.Address) || DrawnLalafell(obj.Address)) return false;
        // (said no to your kiss: nothing of theirs to kiss at all, for a while)
        if(RemoteFor(obj.Address) is { } said && kissNoFrom.TryGetValue(said.Uid, out var noTill) && noTill > DateTime.UtcNow) return false;
        if(obj is Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter && !IsPair(obj.Address) && !StrangersTest && obj.Address != testClone) return false;
        return Vector3.Distance(self.Position, obj.Position) <= KissWithin;
    }

    /// <summary>The window's button, held: your target's lips (nobody targeted: whoever's nearest) - let go: over.</summary>
    private void KissButton(bool held) {
        if(!held || Objects.LocalPlayer is not { } self || SelfLalafell) {
            if(kissByButton) { kissByButton = false; kissMine = null; kissTilt = default; }
            return;
        }
        if(kissByButton && kissMine is { } on && ObjectAlive(on.Actor)) {
            // (the mouse moved about with the button held: the head turns on their lips - as on a spot of skin)
            var moved = (ImGui.GetMousePos() - kissPressMouse) / (4f * ImGuiHelpers.GlobalScale);
            kissTilt = new Vector2(Math.Clamp(moved.X, -24f, 24f), 0f);   // (side to side only - no nodding)
            return;
        }
        nint whom = 0;
        if(Targets.Target is { } target && KissAllowed(target, self)) whom = target.Address;
        else {
            var nearest = float.MaxValue;
            foreach(var obj in Objects) {
                if(!KissAllowed(obj, self)) continue;
                var far = Vector3.Distance(self.Position, obj.Position);
                if(far < nearest) { nearest = far; whom = obj.Address; }
            }
        }
        if(whom == 0) return;
        kissMine = (whom, KissLipsVertex);
        kissTilt = default;
        kissPressMouse = ImGui.GetMousePos();
        kissByButton = true;
    }

    internal void KissCommand() {
        kissMode = !kissMode;
        kissMine = null;
        kissByButton = false;
        kissLocked = kissHeldDown = false;
        Chat.Print(kissMode
            ? $"[Slappy & Grabby] kissing on: hold {ComboLabel(config.GroupKey)} and the left mouse button on someone right by you (the middle button slides; {ComboLabel(config.Key)} still grabs). /slappy kiss again: off."
            : "[Slappy & Grabby] kissing off.");
    }

    /// <summary>The grab key's held, kissing on: the mouse held down on someone's skin - your lips go there.</summary>
    private bool kissHeldDown, kissLocked;   // (the mouse is down on it now; kept on by the hand lock after the mouse let go)

    private void UpdateKissInput(bool held) {
        if(kissByButton) return;   // (the window's button is held: the lips are on theirs)
        // (the hand lock - its key: the lips stay where they are, mouse or not, till it's pressed again)
        if(!handLock) { if(kissLocked && !kissHeldDown) { kissMine = null; kissTilt = default; } kissLocked = false; }
        if(!held || Objects.LocalPlayer is not { } self || !CameraPosition(out var camera)) {
            kissHeldDown = false;
            if(handLock && kissMine != null) kissLocked = true; else { kissMine = null; kissTilt = default; }
            return;
        }
        // a see-through window over the whole screen, so clicks go to us and not to the game
        var viewport = ImGuiHelpers.MainViewport;
        ImGui.SetNextWindowPos(viewport.Pos);
        ImGui.SetNextWindowSize(viewport.Size);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        var open = ImGui.Begin("##GrabbySlappyKissOverlay", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground |
            ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing |
            ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoNav);
        ImGui.PopStyleVar();
        if(!open) { ImGui.End(); kissHeldDown = false; if(!handLock) kissMine = null; return; }
        var mouse = ImGui.GetMousePos();
        var over = ImGui.IsWindowHovered();
        // (the right button, the hand lock on: the kiss is let go of)
        if(over && handClicked[1] && (handLock || kissLocked)) { kissMine = null; kissLocked = false; kissTilt = default; }
        // the left button: down on a spot, the lips go there and stay; the middle one: they follow the mouse over the skin
        var left = handDown[0] && (kissHeldDown || over);
        var slide = slideDown && (kissHeldDown || over);
        var down = left || slide;
        var pressed = down && !kissHeldDown;
        if(!down) {
            if(kissHeldDown && handLock && kissMine != null) kissLocked = true;
            else if(!kissLocked) { kissMine = null; kissTilt = default; }
        } else {
            var now = DateTime.UtcNow;
            // (picked once, as the left button goes down - then the lips stay on that spot till it's let go, wherever the
            // mouse goes; the middle button: picked again as the mouse moves, some 12 times a second)
            var again = slide ? (now - kissPickAt).TotalSeconds > 0.08 && (pressed || Vector2.Distance(mouse, kissPickMouse) >= 2f)
                              : pressed || (kissMine == null && (now - kissPickAt).TotalSeconds > 0.05);
            if(again) {
                kissPickMouse = mouse;
                kissPickAt = now;
                var actors = new List<nint>();
                foreach(var obj in Objects) if(KissAllowed(obj, self)) actors.Add(obj.Address);
                // their lips (nothing drawn there - a click on the mouth): mouth to mouth, as the window's button does it
                nint lipsOf = 0;
                if(!slide) {
                    var nearest = float.MaxValue;
                    foreach(var who in actors) {
                        if(!KissMouthWorld(who, out var mouth) || !GameGui.WorldToScreen(mouth, out var mouthScreen) || !GameGui.WorldToScreen(mouth + Vector3.UnitY * 0.035f, out var edge)) continue;
                        var wide = MathF.Max(Vector2.Distance(mouthScreen, edge), 9f * ImGuiHelpers.GlobalScale);
                        var off = Vector2.Distance(mouse, mouthScreen);
                        if(off <= wide && off < nearest) { nearest = off; lipsOf = who; }
                    }
                }
                if(lipsOf != 0) { kissMine = (lipsOf, KissLipsVertex); kissPressMouse = mouse; kissLocked = false; }
                else if(actors.Count > 0) {
                    pickNoHair = true;
                    bool picked;
                    nint actor;
                    int vertex;
                    try { picked = MeshPick(mouse, camera, actors, out actor, out _, out _, out vertex); }
                    finally { pickNoHair = false; }
                    if(picked && vertex >= 0 && actor != self.Address) {
                        if(!slide || pressed || kissMine == null) kissPressMouse = mouse;
                        kissMine = (actor, vertex);
                        kissLocked = false;
                    }
                }
            }
        }
        kissHeldDown = down;
        // (the mouse moved about with the left button still down: the head turns on the spot - 4 pixels a degree; sliding: not)
        if(kissMine != null && left && !slide) {
            var moved = (mouse - kissPressMouse) / (4f * ImGuiHelpers.GlobalScale);
            kissTilt = new Vector2(Math.Clamp(moved.X, -24f, 24f), 0f);   // (side to side only - no nodding)
        }
        var draw = ImGui.GetWindowDrawList();
        draw.AddCircle(mouse, 7f * ImGuiHelpers.GlobalScale, kissMine != null ? 0xFFB469FFu : 0x80FFFFFFu, 24, 2f);
        ImGui.End();
    }

    /// <summary>Every frame (UI): who kisses whom where - you, and your pairs.</summary>
    private void UpdateKiss() {
        DrawKissWindow();
        if(Objects.LocalPlayer is not { } self || !config.Enabled || Client.IsPvP) {
            kissMine = null;
            if(kissNow.Length > 0) kissNow = Array.Empty<(nint, nint, int, Vector2, int)>();
            return;
        }
        if(kissMine is { } gone && !ObjectAlive(gone.Actor)) kissMine = null;
        if(faces == null && (kissMode || kissNow.Length > 0)) Faces();   // (the pucker: looked up once - Expressions.cs)
        List<(nint, nint, int, Vector2, int)>? all = null;
        var mine = MyIdent();
        var asking = string.Empty;
        var now = DateTime.UtcNow;
        if(kissMine is { } mineNow && !SelfLalafell) {
            // (a pair: only once they've said yes - asked on their side as your lips go for them; said no: off, and not
            // tried again for a while. An NPC, your test copy: nobody to ask)
            if(RemoteFor(mineNow.Actor) is not { } theirs) (all ??= new()).Add((self.Address, mineNow.Actor, mineNow.Vertex, kissTilt, KissHow));
            else if(theirs.KissDenies.Contains(mine)) {
                kissNoFrom[theirs.Uid] = now.AddSeconds(20);
                kissMine = null; kissLocked = false; kissByButton = false; kissTilt = default;
                Chat.Print($"[Slappy & Grabby] {NameOf(mineNow.Actor)} said no to the kiss.");
            } else if(theirs.KissAccepts.Contains(mine)) (all ??= new()).Add((self.Address, mineNow.Actor, mineNow.Vertex, kissTilt, KissHow));
        }
        foreach(var remote in remotes.Values) {
            if(remote.Owner == 0 || remote.KissTo.Length == 0 || (remote.KissVertex < 0 && remote.KissVertex != KissLipsVertex) || DrawnLalafell(remote.Owner)) continue;
            nint whom;
            if(remote.KissTo == mine) {
                if(SelfLalafell || !PairTouchAllowed(remote.Uid)) continue;
                // (asked first - unless they're one you always allow, or you said yes a little while ago)
                if(!KissAccepted(remote.Uid)) {
                    if(!(kissDenied.TryGetValue(remote.Uid, out var until) && until > now) && asking.Length == 0) asking = remote.Uid;
                    continue;
                }
                if(kissOnce.ContainsKey(remote.Uid)) kissOnce[remote.Uid] = now.AddMinutes(10);   // (a "once": good for as long as the kisses keep coming)
                whom = self.Address;
            } else {
                if(!byIdent.TryGetValue(remote.KissTo, out whom) || whom == 0 || whom == remote.Owner || DrawnLalafell(whom)) continue;
                // (someone else kissed: only if that one's said yes - a pair of yours; anyone else: not known, not shown)
                if(RemoteFor(whom) is not { } other || IdentOf(remote.Owner) is not { Length: > 0 } from || !other.KissAccepts.Contains(from)) continue;
            }
            (all ??= new()).Add((remote.Owner, whom, remote.KissVertex, remote.KissTilt, remote.KissSounds));
        }
        // (the question stays up a little after their lips have gone - a quick peck is still asked about)
        if(asking.Length > 0) { kissAsking = asking; kissAskTill = now.AddSeconds(15); }
        else if(kissAsking.Length > 0 && (now > kissAskTill || KissAccepted(kissAsking))) kissAsking = string.Empty;
        if(all != null) kissNow = all.ToArray();
        else if(kissNow.Length > 0) kissNow = Array.Empty<(nint, nint, int, Vector2, int)>();
    }

    // ---- being kissed by a pair: only once it's agreed - like being carried or leashed. Always (their Kiss tick), once
    // (good while the kisses keep coming - ten minutes after the last), or no (not asked again for 20 seconds; on their
    // side kissing you doesn't work at all meanwhile). Sent: whose kisses you take ("kyk") and whose you've refused ("kyn").
    private readonly Dictionary<string, DateTime> kissOnce = new(), kissDenied = new(), kissNoFrom = new();
    private string kissAsking = string.Empty;
    private DateTime kissAskTill;

    private bool KissWhitelisted(string uid) => ConsentFor(uid, static p => p.KissOk, static a => a.KissOk, config.DefKissOk);
    private bool KissAccepted(string uid) => !(kissDenied.TryGetValue(uid, out var until) && until > DateTime.UtcNow) &&
        (KissWhitelisted(uid) || (kissOnce.TryGetValue(uid, out var good) && good > DateTime.UtcNow));

    private void DrawKissPrompt() {
        if(!remotes.TryGetValue(kissAsking, out var remote) || remote.Owner == 0) return;
        var name = NameOf(remote.Owner);
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.Pos + viewport.Size / 2, ImGuiCond.Always, new Vector2(0.5f, 0.5f));
        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse;
        if(!ImGui.Begin("##kissprompt", flags)) { ImGui.End(); return; }
        ImGui.TextColored(new Vector4(1f, 0.6f, 0.85f, 1f), name);
        ImGui.SameLine(0, 4);
        ImGui.TextUnformatted("wants to kiss you.");
        ImGui.Spacing();
        var width = 120 * ImGuiHelpers.GlobalScale;
        var row = width * 3 + ImGui.GetStyle().ItemSpacing.X * 2;
        var free = ImGui.GetContentRegionAvail().X - row;
        if(free > 0) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + free / 2);
        if(ImGui.Button("Accept Always", new Vector2(width, 0))) {
            if(config.SyncPairs.Find(p => p.Uid == kissAsking) is { } pair) pair.KissOk = true;
            else if(AutoPrefMakeForUid(kissAsking, name) is { } auto) auto.KissOk = true;
            else kissOnce[kissAsking] = DateTime.UtcNow.AddMinutes(10);
            Save();
            kissAsking = string.Empty;
        }
        ImGui.SameLine();
        if(ImGui.Button("Accept Once", new Vector2(width, 0))) { kissOnce[kissAsking] = DateTime.UtcNow.AddMinutes(10); kissAsking = string.Empty; }
        ImGui.SameLine();
        if(ImGui.Button("Deny", new Vector2(width, 0))) { kissDenied[kissAsking] = DateTime.UtcNow.AddSeconds(20); kissAsking = string.Empty; }
        ImGui.End();
    }

    /// <summary>Added to your state: of the pairs whose lips are going for you now - whose kiss you take, whose you've refused.</summary>
    private string KissConsentState() {
        var mine = MyIdent();
        var now = DateTime.UtcNow;
        List<string>? yes = null, no = null;
        foreach(var remote in remotes.Values) {
            if(remote.Owner == 0 || remote.KissTo != mine || mine.Length == 0 || IdentOf(remote.Owner) is not { Length: > 0 } ident) continue;
            if(KissAccepted(remote.Uid) && PairTouchAllowed(remote.Uid) && !SelfLalafell) (yes ??= new()).Add(ident);
            else if(kissDenied.TryGetValue(remote.Uid, out var until) && until > now) (no ??= new()).Add(ident);
        }
        var text = string.Empty;
        if(yes != null) text += ",\"kyk\":[" + string.Join(',', yes.ConvertAll(i => $"\"{i}\"")) + "]";
        if(no != null) text += ",\"kyn\":[" + string.Join(',', no.ConvertAll(i => $"\"{i}\"")) + "]";
        return text;
    }

    // (how you kiss, as one number: which sounds (0: none) - and 16 on top: no crouching or kneeling for it)
    private int KissHow => Math.Clamp(config.KissSounds, 0, KissPacks.Length) | (config.KissCrouch ? 0 : 16);

    private string KissState() =>
        (kissMine is { } k && IdentOf(k.Actor) is { Length: > 0 } ident ? $",\"ks\":[\"{ident}\",{k.Vertex},{(int)MathF.Round(kissTilt.X)},{(int)MathF.Round(kissTilt.Y)},{KissHow}]" : string.Empty) + KissConsentState();

    private void ReceiveKiss(RemotePlayer remote, JsonElement d) {
        remote.KissTo = string.Empty;
        remote.KissVertex = -1;
        remote.KissTilt = default;
        remote.KissSounds = 0;
        remote.KissAccepts.Clear();
        remote.KissDenies.Clear();
        foreach(var (key, into) in new[] { ("kyk", remote.KissAccepts), ("kyn", remote.KissDenies) })
            if(d.TryGetProperty(key, out var list) && list.ValueKind == JsonValueKind.Array)
                foreach(var one in list.EnumerateArray())
                    if(one.ValueKind == JsonValueKind.String && one.GetString() is { Length: > 0 and <= 96 } who && into.Count < 8) into.Add(who);
        if(d.TryGetProperty("ks", out var ks) && ks.ValueKind == JsonValueKind.Array && ks.GetArrayLength() is 2 or 4 or 5 &&
           ks[0].ValueKind == JsonValueKind.String && ks[0].GetString() is { Length: > 0 and <= 96 } to &&
           ks[1].ValueKind == JsonValueKind.Number && ks[1].TryGetInt32(out var vertex) && (vertex >= 0 || vertex == KissLipsVertex) && vertex < 1000000) {
            remote.KissTo = to;
            remote.KissVertex = vertex;
            if(ks.GetArrayLength() == 5 && ks[4].ValueKind == JsonValueKind.Number && ks[4].TryGetInt32(out var sounds)) remote.KissSounds = Math.Clamp(sounds & 15, 0, KissPacks.Length) | (sounds & 16);
            if(ks.GetArrayLength() >= 4 && ks[2].TryGetSingle(out var tx) && ks[3].TryGetSingle(out var ty) && float.IsFinite(tx) && float.IsFinite(ty))
                remote.KissTilt = new Vector2(Math.Clamp(tx, -24f, 24f), Math.Clamp(ty, -15f, 15f));
        }
    }

    // ---------------------------------------------------------------- the bone update

    private const int KissHeldPack = 1;   // (the wet ones: heard while a kiss is held)
    private readonly Dictionary<nint, float> kissWeight = new();                        // (how far into it each one is: eased in and out)
    private readonly Dictionary<nint, (bool On, double At, Vector2 Tilt)> kissSound = new();   // (each one's kisses heard: the last one - when, and how the head was turned)
    private Vector3 kissSpotWorld;   // (KissPose: where the spot was, the last one posed - and whether it was)
    private bool kissPosed;
    private readonly Dictionary<nint, (nint Target, int Vertex, Vector2 Tilt, Vector2 Shown, int Sounds)> kissLast = new();     // (...and where - still, while easing out)
    private readonly HashSet<nint> kissSeen = new();
    private readonly List<nint> kissScratch = new();
    private readonly Dictionary<int, hkQsTransformf> kissBefore = new();
    private readonly HashSet<int> kissTouched = new();
    private static readonly string[] KissChain = { "j_sebo_a", "j_sebo_b", "j_sebo_c", "j_kubi", "j_kao" };
    private static readonly float[] KissMost = { 32f, 32f, 32f, 40f, 36f };   // (how far each of those may bend for it, degrees)
    // (the lips' joints, on the face's own skeleton - whichever of these a face has: their middle is the mouth)
    private static readonly string[] KissLipJoints = { "j_f_ulip_01_l", "j_f_ulip_01_r", "j_f_dlip_01_l", "j_f_dlip_01_r", "j_f_ulip_a", "j_f_dlip_a", "j_f_ulip_b", "j_f_dlip_b" };
    private readonly int[] kissJoint = new int[5];
    private readonly float[] kissUsed = new float[5];

    private unsafe void ApplyKiss() {
        var pairs = kissNow;
        if(pairs.Length == 0 && kissWeight.Count == 0) { ApplyCrouch(); HandsBowsLeft(); KissStancesHold(); KissRecord(); return; }
        var dt = Math.Clamp(lastDt, 0.001f, 0.1f);
        kissSeen.Clear();
        foreach(var k in pairs) {
            if(!kissSeen.Add(k.Kisser)) continue;
            // (the turning about: glided to)
            var shown = kissLast.TryGetValue(k.Kisser, out var was) && was.Target == k.Target ? was.Shown : default;
            shown += (k.Tilt - shown) * (1 - MathF.Exp(-dt * 10f));
            kissLast[k.Kisser] = (k.Target, k.Vertex, k.Tilt, shown, k.Sounds);
            // (down on the knees takes longer than a lean)
            var takes = kissStances.TryGetValue(k.Kisser, out var legsNow) && legsNow.To.Kneel ? 0.75f : 0.3f;
            kissWeight[k.Kisser] = MathF.Min(1f, (kissWeight.TryGetValue(k.Kisser, out var had) ? had : 0f) + dt / takes);
        }
        kissScratch.Clear();
        foreach(var who in kissWeight.Keys) kissScratch.Add(who);
        foreach(var who in kissScratch) {
            if(!kissSeen.Contains(who)) {
                var less = kissWeight[who] - dt / (kissStances.TryGetValue(who, out var legsWere) && legsWere.To.Kneel ? 0.75f : 0.3f);
                if(less <= 0f) { kissWeight.Remove(who); kissLast.Remove(who); kissSound.Remove(who); continue; }
                kissWeight[who] = less;
            }
            if(!kissLast.TryGetValue(who, out var to)) continue;
            kissPosed = false;
            KissPose(who, to.Target, to.Vertex, SmoothStep(Math.Clamp(kissWeight[who], 0f, 1f)), to.Shown, (to.Sounds & 16) == 0);
            // heard: once, as the lips come off (a kiss that landed)
            kissSound.TryGetValue(who, out var heard);
            if(kissSeen.Contains(who)) {
                var held = clock.Elapsed.TotalSeconds;
                if(kissPosed && !heard.On && kissWeight[who] >= 0.9f) kissSound[who] = (true, held, default);
                // (held on: a wet one every second - whatever's picked for the one as the lips come off; no sound picked: none)
                else if(kissPosed && heard.On && held - heard.At >= 1.0 && (to.Sounds & 15) > 0) {
                    kissSound[who] = (true, held, default);
                    PlaySoundOf(KissPacks[KissHeldPack].Family, KissPacks[KissHeldPack].Takes, kissSpotWorld, 0.8f);
                }
                continue;
            }
            if(!heard.On) continue;
            kissSound.Remove(who);
            if(kissPosed && (to.Sounds & 15) > 0 && (to.Sounds & 15) <= KissPacks.Length) {
                var pack = KissPacks[(to.Sounds & 15) - 1];
                PlaySoundOf(pack.Family, pack.Takes, kissSpotWorld, 0.9f);
            }
        }
        ApplyCrouch();
        HandsBowsLeft();
        KissStancesHold();
        KissRecord();
    }

    private readonly HashSet<nint> kissDone = new();   // (whose bones a kiss - or its legs - changed this frame)

    /// <summary>The bones as a kiss leaves them, noted for each one posed: what Customize+ &amp; co do to them after is
    /// measured against this next frame (Hands.cs) - left at what the hands noted earlier in the frame, all a kiss moved
    /// after that was taken for another plugin's doing and undone: the arms thrown about.</summary>
    private void KissRecord() {
        if(kissDone.Count == 0) return;
        var all = new List<nint>(deltaActors);
        foreach(var who in kissDone) {
            if(!ObjectAlive(who)) continue;
            RecordPre(who);
            if(!all.Contains(who)) all.Add(who);
        }
        deltaActors = all.ToArray();
        kissDone.Clear();
    }

    /// <summary>Where the lips are as the head is now, and which way the face looks.</summary>
    private static unsafe bool KissMouth(hkaPose* pose, int head, Quaternion restHead, Vector3 lips, out Vector3 at, out Vector3 looks) {
        at = looks = default;
        if(!Read(pose, head, out var headAt, out var headTurn)) return false;
        var turned = Quaternion.Normalize(headTurn * Quaternion.Inverse(restHead));
        at = headAt + Vector3.Transform(lips, turned);
        looks = Vector3.Transform(Vector3.UnitZ, turned);
        return float.IsFinite(at.X) && float.IsFinite(at.Y) && float.IsFinite(at.Z);
    }

    /// <summary>One pass up the back to the head: each joint turned a share of what would put the lips on the spot -
    /// as far as it's still got room to bend.</summary>
    private unsafe void KissReach(Body body, hkaPose* pose, int head, Quaternion restHead, Vector3 lips, Vector3 aim, float w, int joints, float share, float extra) {
        for(var j = 0; j < joints; j++) {
            if(!Read(pose, kissJoint[j], out var pivot, out _) || !KissMouth(pose, head, restHead, lips, out var mouth, out _)) return;
            Vector3 a = mouth - pivot, b = aim - pivot;
            if(a.LengthSquared() < 1e-8f || b.LengthSquared() < 1e-8f) continue;
            var angle = MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(a), Vector3.Normalize(b)), -1f, 1f));
            var room = ((j == 0 ? kissFirstMost : KissMost[j]) + extra) * kissAmount * w * MathF.PI / 180f - kissUsed[j];
            var step = MathF.Min(angle * share, room);
            if(!(step > 0.0005f) || !float.IsFinite(angle) || angle < 1e-5f) continue;
            var turn = Quaternion.Slerp(Quaternion.Identity, FromTo(a, b), step / angle);
            if(!float.IsFinite(turn.W) || !float.IsFinite(turn.X)) continue;
            RotateSubtree(body, pose, kissJoint[j], pivot, turn, kissTouched);
            kissUsed[j] += step;
        }
    }

    /// <summary>One body leant in till its mouth is on a spot of another's skin: the back, the neck and the head each
    /// bent a share of the way (none past what it may), the head turned to face the skin.</summary>
    private readonly Dictionary<nint, (nint Target, Vector3 At, Vector3 Normal, int Frame)> kissSpots = new();   // (each one's lips: where on the other's body they're drawn going to)
    private const int KissLipsVertex = -2;   // (not a spot of skin: their lips - the two mouths meet, both heads leant in)

    private unsafe void KissPose(nint kisser, nint target, int vertex, float w, Vector2 tilt, bool legs) {
        if(w <= 0.001f || kisser == target || !ObjectAlive(kisser) || !ObjectAlive(target)) return;
        if(vertex == KissLipsVertex) {
            // mouth to mouth: met most of the way over at theirs - they lean in the rest; each faces the other, both
            // heads tipped the same way round (their own right), so the noses pass
            if(!KissMouthWorld(kisser, out var mine) || !KissMouthWorld(target, out var theirs)) return;
            var apart = mine - theirs;
            if(apart.LengthSquared() < 1e-8f || !float.IsFinite(apart.X)) return;
            var tipped = new Vector2(12f, 0f);
            // the two of them standing: shared out by height (KissShare) - the taller comes down, the shorter goes up, each
            // head pitched to the other; met where it's the least strain on the two together
            if(KissShare(kisser, target, mine, theirs, legs && CrouchLevelOf(kisser) <= 0.001f, out var share)) {
                var across = new Vector3(theirs.X - mine.X, 0f, theirs.Z - mine.Z);
                var gap = across.Length();
                var along = gap > 1e-4f ? across / gap : Vector3.UnitZ;
                var met = new Vector3(mine.X, 0f, mine.Z) + along * (gap * share.Fx) + Vector3.UnitY * (share.Low + (share.High - share.Low) * share.Fy);
                float cos = MathF.Cos(share.Slope), sin = MathF.Sin(share.Slope);   // (the slope: above 0, you're the taller - you look down, they look up)
                kissSpotWorld = met;
                kissLegsTiptoe = share.Tiptoe == 1;
                var shared = KissLean(kisser, met, -(along * cos - Vector3.UnitY * sin), w, tilt + tipped, 1f, legs);
                kissLegsTiptoe = share.Tiptoe == 2;
                if(shared) {
                    if(share.TheirLegs) { if(kissLegTargets.Count > 64) kissLegTargets.Clear(); kissLegTargets[target] = renderFrame; }
                    KissLean(target, met, -(-along * cos + Vector3.UnitY * sin), w, tipped + tilt, 1f, share.TheirLegs);
                }
                kissLegsTiptoe = false;
                kissPosed = shared;
                return;
            }
            var meet = theirs + apart * 0.3f;
            var toMe = Vector3.Normalize(apart);
            kissSpotWorld = meet;
            var leant = KissLean(kisser, meet, toMe, w, tilt + tipped, 1f, legs);
            if(leant) KissLean(target, meet, -toMe, w, tipped + tilt, 0.6f, false);   // (their head turns about as yours does: each to their own side - the two stay fitted together)
            kissPosed = leant;
            return;
        }
        var tPose = Pose(target, out _);
        if(tPose == null || tPose->ModelInSync == 0) return;
        if(!skins.TryGetValue(target, out var cloud) || !cloud.Done || vertex < 0 || vertex >= cloud.Vertices.Count) return;
        if(!Root(target, out var tAt, out var tTurn, out var tScale)) return;
        if(!SkinPointNow(BodyFor(target), tPose, cloud, cloud.Vertices[vertex], out var spot, out var normal)) return;
        // (the spot the lips go to: glided to - slid over the skin with the middle button, or moved to another, they travel
        // there; kept against the kissed one's own body, so it goes with them)
        if(kissSpots.Count > 64) kissSpots.Clear();
        if(kissSpots.TryGetValue(kisser, out var shown) && shown.Target == target && shown.Frame >= renderFrame - 2) {
            var k = 1f - MathF.Exp(-Math.Clamp(lastDt, 0.001f, 0.1f) * 9f);
            spot = shown.At + (spot - shown.At) * k;
            normal = SafeNormal(shown.Normal + (normal - shown.Normal) * k, normal);
        }
        kissSpots[kisser] = (target, spot, normal, renderFrame);
        kissSpotWorld = tAt + Vector3.Transform(spot * tScale, tTurn);
        kissPosed = KissLean(kisser, kissSpotWorld, normal == Vector3.Zero ? Vector3.Zero : Vector3.Transform(normal, tTurn), w, tilt, 1f, legs);
    }

    // ---- mouth to mouth, shared out by height (the "lips - height difference" simulation): where the two mouths meet is
    // looked for - a handful of heights between them as they stand, a little nearer one or the other - and the one that's
    // the least strain on the two bodies together taken. The shorter may go up on tiptoes, the taller down on bent knees
    // (or kneeling, a long way taller); each one's legs only if their own "crouch and kneel" is on. Worked out once for
    // where the two stand; side on, on each body's own lengths.
    private readonly Dictionary<nint, int> kissLegTargets = new();   // (whose legs a kiss on them has - and the frame)
    private readonly Dictionary<nint, (nint Target, Vector3 Mine, Vector3 Theirs, int Frame, bool Legs, bool Ok, KissShared Found, int Made)> kissShares = new();

    private struct KissShared {
        public float Fx, Fy, Low, High, Slope;   // (how far across from your mouth to theirs; how far up from the lower mouth to the higher - world heights)
        public int Tiptoe;                       // (1: you're the shorter - 2: they are)
        public bool TheirLegs;
    }

    /// <summary>Their legs take part in a kiss on their lips: their own setting - yours for yourself, a pair's as sent;
    /// anyone else (an NPC): as you have it.</summary>
    private bool KissCrouchOf(nint actor) =>
        SelfActor() is { } me && me.Address == actor ? config.KissCrouch : RemoteFor(actor) is { } remote ? remote.KissCrouch : config.KissCrouch;

    private unsafe bool KissSideOf(nint actor, out KissSide b, out float size, out Vector3 rootAt, out bool upright) {
        b = default; size = 0f; rootAt = default; upright = false;
        var pose = Pose(actor, out _);
        if(pose == null || pose->ModelInSync == 0 || pose->Skeleton == null || !Root(actor, out rootAt, out _, out var rootScale)) return false;
        var body = HandBody(actor);
        var count = Math.Min(Math.Min(pose->Skeleton->Bones.Length, pose->ModelPose.Length), Math.Min(pose->LocalPose.Length, pose->Skeleton->ReferencePose.Length));
        int hara = BoneIndex(body, pose, "n_hara"), back1 = BoneIndex(body, pose, "j_sebo_b"), back2 = BoneIndex(body, pose, "j_sebo_c"), neck = BoneIndex(body, pose, "j_kubi"),
            head = BoneIndex(body, pose, "j_kao"), thigh = BoneIndex(body, pose, "j_asi_a_l"), knee = BoneIndex(body, pose, "j_asi_b_l"), ankle = BoneIndex(body, pose, "j_asi_d_l");
        if(count <= 0 || count > 4096) return false;
        Span<int> joints = stackalloc int[] { hara, back1, back2, neck, head, thigh, knee, ankle };
        foreach(var index in joints) if(index < 0 || index >= count) return false;
        var unit = KissUnit(body, pose, count);
        if(unit <= 0f) return false;
        var lips = KissLipsOf(actor, pose, head, RestTransform(pose, head).Turn, unit);
        b = new KissSide { Hara = KissFlat(pose, unit, hara), Hip = KissFlat(pose, unit, thigh), Knee = KissFlat(pose, unit, knee), Ankle = KissFlat(pose, unit, ankle) };
        b.S0 = KissFlat(pose, unit, back1) - b.Hara; b.S1 = KissFlat(pose, unit, back2) - KissFlat(pose, unit, back1); b.S2 = KissFlat(pose, unit, neck) - KissFlat(pose, unit, back2);
        b.S3 = KissFlat(pose, unit, head) - KissFlat(pose, unit, neck); b.S4 = new Vector2(lips.Z, lips.Y) / unit;
        b.Thigh = Vector2.Distance(b.Hip, b.Knee); b.Shin = Vector2.Distance(b.Knee, b.Ankle);
        if(b.Thigh < 0.05f || b.Shin < 0.05f || !float.IsFinite(b.Thigh) || !float.IsFinite(b.Shin)) return false;
        size = unit * rootScale.Y;
        // (on their feet: the hips about as high as they are at rest - as the game has them, whatever's been posed on top;
        // sat down, lying, riding: not something to share out by height)
        var hips = BoneAt(pose, hara, hkaPose.PropagateOrNot.DontPropagate);
        var rest = RestTransform(pose, hara).At.Y;
        upright = hips != null && rest > 0.05f && StartOf(body, hara, *hips).Translation.Y > 0.85f * rest;
        return size > 0.05f && float.IsFinite(size);
    }

    private unsafe bool KissShare(nint kisser, nint target, Vector3 mine, Vector3 theirs, bool legs, out KissShared found) {
        found = default;
        if(kissShares.Count > 64) kissShares.Clear();
        // (kept while the two stand where they stood: mouths move as they lean in - where they stand doesn't)
        if(kissShares.TryGetValue(kisser, out var had) && had.Target == target && had.Legs == legs && had.Frame >= renderFrame - 30 &&
           (!had.Ok || had.Found.TheirLegs == (KissCrouchOf(target) && CrouchLevelOf(target) <= 0.001f && !carryPosed.Contains(target) && !carryCarriers.Contains(target))) &&
           Root(kisser, out var atNow, out _, out _) && Root(target, out var theirNow, out _, out _) &&
           // (one of them on the move: not worked out all over again every frame - a few times a second at most)
           ((Vector3.Distance(atNow, had.Mine) < 0.05f && Vector3.Distance(theirNow, had.Theirs) < 0.05f) || renderFrame - had.Made < 20)) {
            kissShares[kisser] = had with { Frame = renderFrame };
            found = had.Found;
            return had.Ok;
        }
        var ok = KissShareFind(kisser, target, mine, theirs, legs, out found, out var mineAt, out var theirsAt);
        kissShares[kisser] = (target, mineAt, theirsAt, renderFrame, legs, ok, found, renderFrame);
        if(LoggingOn && (ok || had.Target != target || had.Ok)) Log.Warning(ok
            ? $"[kiss] lips shared: met {found.Fx:0.0} across, {found.Fy:0.00} up between {found.Low:0.00} and {found.High:0.00}; slope {found.Slope * 180f / MathF.PI:0}; tiptoes {found.Tiptoe}; their legs {found.TheirLegs}"
            : "[kiss] lips not shared (one of the two isn't standing): as before");
        return ok;
    }

    private unsafe bool KissShareFind(nint kisser, nint target, Vector3 mine, Vector3 theirs, bool legs, out KissShared found, out Vector3 mineAt, out Vector3 theirsAt) {
        found = default; theirsAt = default; mineAt = default;
        // (carried, or carrying: their bodies aren't where they stand - nothing to share out by height; as before)
        if(carryPosed.Contains(kisser) || carryCarriers.Contains(kisser) || carryPosed.Contains(target) || carryCarriers.Contains(target)) return false;
        if(!KissSideOf(kisser, out var a, out var sizeA, out mineAt, out var uprightA) || !KissSideOf(target, out var b, out var sizeB, out theirsAt, out var uprightB)) return false;
        if(!uprightA || !uprightB) return false;
        var theirLegs = KissCrouchOf(target) && CrouchLevelOf(target) <= 0.001f && !carryPosed.Contains(target) && !carryCarriers.Contains(target);
        // side on: you at 0 looking along +x; they stand facing you, their mouth as far off as the two mouths are now
        Vector2 lipsA = a.Hara + a.S0 + a.S1 + a.S2 + a.S3 + a.S4, lipsB = b.Hara + b.S0 + b.S1 + b.S2 + b.S3 + b.S4;
        var gap = MathF.Max(new Vector2(theirs.X - mine.X, theirs.Z - mine.Z).Length(), 0.02f);
        float mouthA = lipsA.X * sizeA, mouthB = mouthA + gap, standB = mouthB + lipsB.X * sizeB, floorB = theirsAt.Y - mineAt.Y;
        float highA = lipsA.Y * sizeA, highB = floorB + lipsB.Y * sizeB;
        float low = MathF.Min(highA, highB), high = MathF.Max(highA, highB);
        bool tallerA = highA > highB + 0.03f, tallerB = highB > highA + 0.03f;
        var slope = Math.Clamp(0.8f * MathF.Atan2(highA - highB, gap), -32f * MathF.PI / 180f, 32f * MathF.PI / 180f);
        Vector2 faceA = new(-MathF.Cos(slope), MathF.Sin(slope)), faceB = new(-MathF.Cos(slope), -MathF.Sin(slope));
        var least = float.MaxValue;
        for(var y = 0; y <= 6; y++)
            for(var x = 0; x < 3; x++) {
                float fy = high - low < 0.01f ? 0f : y / 6f, fx = 0.3f + 0.2f * x;
                var meet = new Vector2(mouthA + fx * gap, low + fy * (high - low));
                Vector2 forA = meet / sizeA, forB = new Vector2(standB - meet.X, meet.Y - floorB) / sizeB;
                var legsA = SideSolve(a, forA, faceA, MathF.Min(forA.X - 0.02f, 0.6f), 0f, tallerB, legs);
                var legsB = SideSolve(b, forB, faceB, MathF.Min(forB.X - 0.02f, 0.6f), 0f, tallerA, theirLegs);
                var cost = legsA.Cost + legsB.Cost;
                if(cost >= least) continue;
                least = cost;
                found = new KissShared { Fx = fx, Fy = fy, Low = mineAt.Y + low, High = mineAt.Y + high, Slope = slope, Tiptoe = tallerB ? 1 : tallerA ? 2 : 0, TheirLegs = theirLegs };
                if(high - low < 0.01f && x == 2) y = 7;
            }
        return least < float.MaxValue;
    }

    /// <summary>The lips against the head's joint (the head's own turned axes): where the face's own lip joints are,
    /// right now (the face as it's drawn) - none found: about where a face has them.</summary>
    private unsafe Vector3 KissLipsOf(nint actor, hkaPose* pose, int head, Quaternion restHead, float unit) {
        var lips = new Vector3(0f, KissMouthUp, KissMouthOut) * unit;
        if(!Read(pose, head, out var headNow, out var headTurnNow)) return lips;
        var sum = Vector3.Zero;
        var found = 0;
        foreach(var name in KissLipJoints) {
            if(!CachedAnyBone(actor, name, out var lipPose, out var lipIndex) || lipPose == null || lipIndex < 0 || lipPose->ModelInSync == 0) continue;
            if(!Read(lipPose, lipIndex, out var lipAt, out _)) continue;
            sum += lipAt;
            found++;
        }
        if(found == 0) return lips;
        var local = Vector3.Transform(sum / found - headNow, Quaternion.Inverse(Quaternion.Normalize(headTurnNow * Quaternion.Inverse(restHead))));
        // (only if it's where a mouth could be: in front of the head's joint, not far off it)
        return float.IsFinite(local.X) && local.Z > 0.03f * unit && local.Length() < 0.25f * unit ? local + new Vector3(0f, 0f, 0.004f * unit) : lips;
    }

    private static unsafe float KissUnit(Body body, hkaPose* pose, int count) {
        var hara = BoneIndex(body, pose, "n_hara");
        var unit = hara >= 0 && hara < count ? pose->Skeleton->ReferencePose[hara].Translation.Y / CarryData.CarriedHipsHigh : 1f;
        return unit > 0.05f && float.IsFinite(unit) ? unit : 0f;
    }

    /// <summary>Where someone's mouth is, as they stand right now (world).</summary>
    private unsafe bool KissMouthWorld(nint actor, out Vector3 world) {
        world = default;
        var pose = Pose(actor, out _);
        if(pose == null || pose->ModelInSync == 0 || pose->Skeleton == null || !Root(actor, out var at, out var turn, out var scale)) return false;
        var body = HandBody(actor);
        var head = BoneIndex(body, pose, "j_kao");
        var count = Math.Min(Math.Min(pose->Skeleton->Bones.Length, pose->ModelPose.Length), Math.Min(pose->LocalPose.Length, pose->Skeleton->ReferencePose.Length));
        if(head < 0 || head >= count) return false;
        var unit = KissUnit(body, pose, count);
        if(unit <= 0f) return false;
        var restHead = RestTransform(pose, head).Turn;
        if(!KissMouth(pose, head, restHead, KissLipsOf(actor, pose, head, restHead, unit), out var mouth, out _)) return false;
        world = at + Vector3.Transform(mouth * scale, turn);
        return float.IsFinite(world.X) && float.IsFinite(world.Y) && float.IsFinite(world.Z);
    }

    private DateTime kissFarLogged;
    private readonly CarryScratch kissArm = new();   // (for the arm's bend and swing - Carry.cs's: only what it touched is kept)
    private float kissFirstMost = 32f;   // (how far the bottom of the back may bend: more, down on the knees)
    private float kissAmount = 1f;   // (how much of what each joint may bend this one's given: the one who's kissed leans in less)

    /// <summary>One body leant in till its mouth is on a spot (world; which way the skin there faces - zero: not
    /// known): the back, the neck and the head each bent a share of the way (none past what it may), the head turned to
    /// face the skin, turned about on the spot by <paramref name="tilt"/>.</summary>
    private unsafe bool KissLean(nint actor, Vector3 worldSpot, Vector3 worldFacing, float w, Vector2 tilt, float amount, bool legs) {
        var pose = Pose(actor, out _);
        if(pose == null || pose->ModelInSync == 0 || pose->Skeleton == null || !Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return false;
        var toMine = Quaternion.Inverse(rootTurn);
        var goal = Vector3.Transform(worldSpot - rootAt, toMine) / rootScale;   // (the spot, in this one's own axes)
        var facing = worldFacing == Vector3.Zero ? Vector3.Zero : Vector3.Transform(worldFacing, toMine);
        if(!float.IsFinite(goal.X) || !float.IsFinite(goal.Y) || !float.IsFinite(goal.Z)) return false;
        kissAmount = Math.Clamp(amount, 0f, 1f);

        var body = HandBody(actor);
        BoneIndex(body, pose, "j_kao");   // (first: a new skeleton forgets what was written on the old one)
        for(var j = 0; j < KissChain.Length; j++) {
            kissJoint[j] = BoneIndex(body, pose, KissChain[j]);
            if(kissJoint[j] < 0) return false;
            kissUsed[j] = 0f;
        }
        var head = kissJoint[^1];
        var count = Math.Min(Math.Min(pose->Skeleton->Bones.Length, pose->ModelPose.Length), Math.Min(pose->LocalPose.Length, pose->Skeleton->ReferencePose.Length));
        if(count <= 0 || count > 4096 || head >= count) return false;
        var unit = KissUnit(body, pose, count);
        if(unit <= 0f) return false;
        var restHead = RestTransform(pose, head).Turn;
        var lips = KissLipsOf(actor, pose, head, restHead, unit);

        // (what the game had - for whatever's been posed already this frame: before that)
        kissBefore.Clear();
        for(var i = 0; i < count; i++) {
            var bone = BoneAt(pose, i, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) return false;
            kissBefore[i] = StartOf(body, i, *bone);
        }
        kissTouched.Clear();
        // (the arms: as they were held before any of it - turned back to that after, not swung along with the back)
        int armLeft = BoneIndex(body, pose, "j_ude_a_l"), armRight = BoneIndex(body, pose, "j_ude_a_r");
        Quaternion armLeftWas = default, armRightWas = default;
        var hasLeft = armLeft >= 0 && armLeft < count && Read(pose, armLeft, out _, out armLeftWas);
        var hasRight = armRight >= 0 && armRight < count && Read(pose, armRight, out _, out armRightWas);
        // (a hand that holds something: it stays on it - where its palm is now, and how the hand's turned, kept for after)
        var holds = SelfActor() is { } me && me.Address == actor ? hands : RemoteFor(actor)?.Hands;
        Span<bool> holding = stackalloc bool[2];
        Span<Vector3> palmWas = stackalloc Vector3[2];
        Span<Quaternion> handWas = stackalloc Quaternion[2];
        Span<int> handBone = stackalloc int[2], foreBone = stackalloc int[2];
        for(var side = 0; side < 2; side++) {
            handBone[side] = BoneIndex(body, pose, "j_te_" + SideName[side]);
            foreBone[side] = BoneIndex(body, pose, "j_ude_b_" + SideName[side]);
            holding[side] = holds != null && side < holds.Length && holds[side] is { Releasing: false, Leash: false, Away: false } && handBone[side] >= 0 && foreBone[side] >= 0 &&
                handBone[side] < count && foreBone[side] < count && PalmNormal(body, pose, side, out _, out _, out palmWas[side]) && Read(pose, handBone[side], out _, out handWas[side]);
        }

        // the legs first: stepped in, knees bent - or down on both knees, sat back as far as the spot's low (KissLegs.cs);
        // not for someone carried or carrying (their body's somewhere else already)
        kissFirstMost = KissMost[0];
        var onLegs = false;
        var armsKissHang = 1f;   // (folded forward by hand: the arms go with the body, by that much)
        // (down by hand - the crouch key: those legs, whatever the spot - nothing's worked out for the kiss)
        var byHand = CrouchLevelOf(actor);
        if((legs || byHand > 0.001f) && !carryPosed.Contains(actor) && !carryCarriers.Contains(actor)) {
            if(byHand > 0.001f) kissLegsManual = CrouchLegs(byHand);
            // (out of reach whatever the legs do - they go up and down only: nothing of theirs touched, and the lean alone
            // goes as far as a lean does)
            try { onLegs = KissLegsApply(actor, body, pose, count, unit, lips, goal, facing, w, true, out _); }
            finally { kissLegsManual = null; }
            armsKissHang = armsHang; armsHang = 1f;
            // (down on the knees the bottom of the back may bend further - that much more as they get down, not all at once)
            if(kissStances.TryGetValue(actor, out var down)) kissFirstMost = KissMost[0] + 13f * down.KneelShown * SmoothStep(Math.Clamp(down.W, 0f, 1f));
        }
        if(!KissMouth(pose, head, restHead, lips, out var from, out _)) { if(onLegs) KissDone(actor, body, pose, count); return false; }
        // (too far to lean to: left alone - never bent double at something out of reach)
        // (with the legs in it, they've been worked out to reach: the lean's on from the start - it doesn't wait till the body's got near)
        if(!onLegs && Vector3.Distance(from, goal) > 0.75f * unit) {
            if(LoggingOn && (DateTime.UtcNow - kissFarLogged).TotalSeconds > 1) { kissFarLogged = DateTime.UtcNow; Log.Warning($"[kiss] too far to lean to: {Vector3.Distance(from, goal) / unit:0.00} of a body away (0.75 at most), legs {legs}"); }
            return false;
        }
        var aim = Vector3.Lerp(from, goal - facing * (0.003f * unit), w);   // (the lips on the skin, pressed in a hair - eased there)

        for(var pass = 0; pass < 4; pass++) KissReach(body, pose, head, restHead, lips, aim, w, KissChain.Length, pass < 3 ? 0.4f : 1f, 0f);
        // the head turned so the mouth faces the skin - never round by more than 35 degrees - then the back and the
        // neck take the lips back onto the spot
        if(KissMouth(pose, head, restHead, lips, out _, out var looks) && Read(pose, head, out var headPivot, out _)) {
            var turn = Quaternion.Identity;
            if(facing != Vector3.Zero) {
                var onto = -Vector3.Normalize(facing);
                var angle = MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(looks), onto), -1f, 1f));
                const float most = 35f * MathF.PI / 180f;
                if(angle > 0.02f && float.IsFinite(angle)) turn = Quaternion.Slerp(Quaternion.Identity, FromTo(looks, onto), w * MathF.Min(1f, most / angle));
            }
            // the kissing itself: the head rolled side to side (and turned a little with it), nodded up and down - on
            // the spot: the lips are put back on it after
            if(tilt != Vector2.Zero) {
                var forward = SafeNormal(Vector3.Transform(looks, turn), Vector3.UnitZ);
                var right = SafeNormal(Vector3.Cross(Vector3.UnitY, forward), Vector3.UnitX);
                const float degree = MathF.PI / 180f;
                var about = Quaternion.CreateFromAxisAngle(forward, tilt.X * w * degree) * Quaternion.CreateFromAxisAngle(Vector3.UnitY, tilt.X * 0.35f * w * degree) *
                    Quaternion.CreateFromAxisAngle(right, tilt.Y * w * degree);
                turn = Quaternion.Normalize(about * turn);
            }
            if(turn != Quaternion.Identity && float.IsFinite(turn.W) && float.IsFinite(turn.X)) {
                RotateSubtree(body, pose, head, headPivot, turn, kissTouched);
                for(var pass = 0; pass < 3; pass++) KissReach(body, pose, head, restHead, lips, aim, w, KissChain.Length - 1, pass < 2 ? 0.5f : 1f, 10f);
            }
        }

        if(hasLeft && !holding[0] && Read(pose, armLeft, out var leftAt, out var leftNow)) RotateSubtree(body, pose, armLeft, leftAt, Quaternion.Slerp(Quaternion.Identity, Quaternion.Normalize(armLeftWas * Quaternion.Inverse(leftNow)), armsKissHang), kissTouched);
        if(hasRight && !holding[1] && Read(pose, armRight, out var rightAt, out var rightNow)) RotateSubtree(body, pose, armRight, rightAt, Quaternion.Slerp(Quaternion.Identity, Quaternion.Normalize(armRightWas * Quaternion.Inverse(rightNow)), armsKissHang), kissTouched);
        // (the holding hands: the body's leant away from under them - each arm bent and swung to put its palm back where it
        // was, the hand turned back as it was, the palm put back once more)
        for(var side = 0; side < 2; side++) {
            var upper = side == 0 ? armLeft : armRight;
            if(!holding[side] || upper < 0 || upper >= count) continue;
            kissArm.Touched.Clear();
            CarryReachOnce(pose, body, kissArm, upper, foreBone[side], handBone[side], side, palmWas[side]);
            if(Read(pose, handBone[side], out var wristNow, out var handNow)) {
                var back = Quaternion.Normalize(handWas[side] * Quaternion.Inverse(handNow));
                if(float.IsFinite(back.W) && float.IsFinite(back.X)) RotateSubtree(body, pose, handBone[side], wristNow, back, kissTouched);
            }
            CarryReachOnce(pose, body, kissArm, upper, foreBone[side], handBone[side], side, palmWas[side]);
            foreach(var index in kissArm.Touched) kissTouched.Add(index);
        }
        KissDone(actor, body, pose, count);
        return true;
    }

    /// <summary>What's been turned and moved, kept track of (so it isn't added twice to a pose the game doesn't make
    /// again) - and the face's, the hair's, a hat's skeleton taken along with the head.</summary>
    private unsafe void KissDone(nint actor, Body body, hkaPose* pose, int count) {
        kissDone.Add(actor);
        foreach(var index in kissTouched) {
            if(index < 0 || index >= count) continue;
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            body.Last[index] = new Written { Valid = true, Base = kissBefore[index], Result = *bone };
        }
        MoveHungSkeletons(actor, pose, kissBefore);
    }
}
