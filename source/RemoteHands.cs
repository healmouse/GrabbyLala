using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;

namespace GrabbySlappy;

// Sync, part 2: your hands go to your pairs, theirs come to you.
//
// Sent (in "state", about 10 times a second at most, only when something changed):
//   {"v":1,"h":[{"s":side,"to":"self" | character hash,"z":zone,"g":grip along the penis,"c":[x,y,z] the clicked spot
//     (rest pose, the part's model space) or null,"w":wheel,"p":[offset xyz, turn xyz, bulge] the part's pull}, ...]}
// Received: the same from a pair - their character's arms are posed onto what they hold, exactly like yours are.
public sealed partial class Plugin {
    private sealed class WantedHold {
        public int Side, Zone;
        public string To = string.Empty;
        public float Grip = float.NaN, Wheel, Elbow;
        public Vector3? Clicked;
        public Vector3 PullOffset, PullTurn;
        public float PullBulge;
        public bool Leash;
        public int SlapId;          // (a slap by hand - which one; 0: a hold)
        public bool SlapGroup;
    }

    /// <summary>A pair's leash on someone, as they said ("mself": their own minion).</summary>
    private sealed class WantedLeash {
        public string To = string.Empty;
        public int Side, Slot;
        public string Skin = LeashSkinClassic;
        public bool CuffFront, Crotch, Ok;
        public Vector3? Nipple, Minion;
        public float NippleOut;
        public float Length = 1;
        public Vector3? Spot;
        public float SpotOut;
    }

    private sealed class RemotePlayer {
        public string Uid = string.Empty;                    // their sync code
        public bool AcceptsMe, DeniesMe;                     // hand holding: they accepted you / just denied you (HandConsent.cs)
        public bool AlwaysMe, HeardConsent;
        public bool AsksHands;                               // (their hold hands key on you, not agreed yet: you're asked)                  // (they whitelisted you; heard from them at least once)
        public nint Owner;                                   // their character here (0: not around)
        public readonly FightSide Fight = new();             // their side of a fight (Fight.cs)
        public readonly CarrySide Carry = new();             // whom they carry, whose carrying they accept (Carry.cs)
        public readonly DpsSide Dps = new();                 // their spots, and whose theirs is in (Dps.cs)
        public readonly HandHold?[] Hands = new HandHold?[2];
        public WantedHold?[] Wanted = new WantedHold?[2];
        public System.Collections.Generic.List<LeadInfo>? Watching;   // whom else they walk by the hand (watching them: Watchers.cs)
        public Vector3? SaysAt;                              // where they are (they say - following you): their real character's spot
        public DateTime SaysAtTime;
        public int LetGoCount = -1;                          // their "let go of everything" presses - a new one: your hands on them let go
        public LeadInfo? Lead;                               // leading you by the hand: where they want you (WalkWithPair.cs)
        public int ClaimCount = -1;                          // their movement key presses (LeadSwap.cs) - -1: not heard yet
        public DateTime ClaimAt;                             // when their last press reached you
        public string Follows = string.Empty;                // whom they walk after now (their ident) - a chain: LeadSwap.cs
        public DateTime JoinedAt;                            // hands last joined with theirs (WalkWithPair.cs)
        public bool LeashOut;                                // a free leash carried in their hands (Leash.cs)
        public List<WantedLeash> WantedLeashes = new();      // their leashes on people, as they said
        public LeashTune? Tune;                              // (how their leashes sit - their tuning; null: not said - the defaults)
        public bool LeashAcceptsMe, LeashDeniesMe;           // your leash on them: they accepted it / just denied it (LeashConsent.cs)
        public string CarrySkin = LeashSkinClassic;          // (the free one they carry: its look)
        public List<LeashLine> LeashLines = new();
        public bool LeashFrontMode;
        public WantedHold?[]? WantedLate;   // (hands kept back a moment: following them late - FollowNatural.cs)
        public double WantedLateDue;
        public int HoldPoseStep;   // (their count toward which way hands are held: /slappy cpose)
        public int LeashMode;   // (their leash mode: 0 pulled behind, 1 walked in front, 2 free)
        public float LeashClearance = float.NaN;   // (how far their chains keep off the leashed ones' bodies - not sent: as yours)
        public float LeashChainScale = 1f;         // (their chains' links bigger / smaller)
        public string KissTo = string.Empty;                 // (whom their lips are on, and which spot of that one's skin - Kiss.cs)
        public int KissVertex = -1;
        public Vector2 KissTilt;
        public readonly HashSet<string> KissAccepts = new(), KissDenies = new();   // (whose kisses they take, right now - and whose they've just said no to)
        public readonly HashSet<string> TouchDenies = new();   // (whose grabs and slaps they've turned off - HandConsent.cs)
        public bool KissCrouch = true;                       // (their legs take part in a kiss - on them, too: their own setting)
        public float Crouch;                                 // (how far down they've crouched by hand - Crouch.cs)
        public bool GrabCrouch;                              // (they crouch and kneel to reach what they grab - their own setting)
        public int KissSounds;
        public bool PhoneUp;                                 // (their selfie phone up - Phone.cs)
        public Vector3 PhoneOffset;
        public string PhoneLook = string.Empty;
        public PhonePose? PhoneHeld;                         // (how they hold it - their "Me"; null: an older plugin, yours used)
        public Vector3 PhoneOffsetShown = new(float.NaN);   // (where their phone's drawn - eased to PhoneOffset)
        public Vector3 PhoneGlideFrom = new(float.NaN);      // (a new spot from them: glided to from where it was drawn, over about the time since the last)
        public DateTime PhoneGlideAt, PhoneChangedAt;
        public float PhoneGlideTakes = 0.25f;
        public float[]? PhoneHeldShown;
        public int Sign;                                     // (the hand sign they're making - HandSigns.cs; 0: none)
        public SignPlace? SignHeld;
        public ushort Face;                                  // (the face pose they hold - Expressions.cs; 0: none)
        public int FacePlays;                      // (how their hold's drawn - eased to PhoneHeld, not snapped)
        public int PhoneHand;                                // (their phone hand: 0 left, 1 right - mirrored)
        public float PhoneSize = float.NaN;                  // (their phone's size; NaN: not said - yours used)
        public DateTime SlapSoundsFrom;                      // (their slaps' sounds this second - a few at most)
        public int SlapSounds;
        public DateTime YankedAt;
        public int UndressCount = -1, UndressWanted;         // (their asks to undress you: a new one - and the piece asked for, waiting for your answer)
        public DateTime UndressAskedAt;
        public int YankCount = -1;                           // (their yanks: a new one - played here too)                          // (walking them in front of them: their arms forward)          // ...found here (replaced whole: read by the bone update)
    }

    private readonly Dictionary<string, RemotePlayer> remotes = new();
    private readonly Dictionary<nint, (string Name, uint World, string Ident)> identCache = new();
    private readonly Dictionary<string, nint> byIdent = new();
    private string lastSentState = string.Empty;
    private const int MaxStateLength = 7900;   // (the relay takes 8 KB at most)
    private bool stateTooBigSaid;
    private DateTime lastStateAt;

    private bool RemoteHolds(nint actor) {
        foreach(var remote in remotes.Values)
            foreach(var hold in remote.Hands)
                if(hold != null && (hold.Actor == actor || remote.Owner == actor)) return true;
        return false;
    }

    // ------------------------------------------------------------------ who is who

    /// <summary>The players around, by their character hash (what pairs call each other by).</summary>
    private void RefreshIdents() {
        byIdent.Clear();
        foreach(var obj in Objects) {
            if(obj.ObjectIndex >= 200 || obj.ObjectKind != ObjectKind.Pc || obj is not IPlayerCharacter pc) continue;
            var name = pc.Name.TextValue;
            var world = pc.HomeWorld.RowId;
            if(!identCache.TryGetValue(pc.Address, out var known) || known.Name != name || known.World != world)
                identCache[pc.Address] = known = (name, world, CharacterIdent(name, world));
            byIdent[known.Ident] = pc.Address;
        }
        if(identCache.Count > 400) identCache.Clear();
    }

    // (your own: asked for every frame - worked out once per character, not hashed each time)
    private nint myIdentFor;
    private uint myIdentEntity;
    private string myIdent = string.Empty;
    private string MyIdent() {
        if(Objects.LocalPlayer is not { } me) return string.Empty;
        if(me.Address == myIdentFor && me.EntityId == myIdentEntity && myIdent.Length > 0) return myIdent;
        myIdent = CharacterIdent(me.Name.TextValue, me.HomeWorld.RowId);
        myIdentFor = me.Address;
        myIdentEntity = me.EntityId;
        return myIdent;
    }

    private string IdentOf(nint actor) {
        if(PairOfCopy(actor) is var real and not 0) actor = real;   // (a pair's copy: who it's a copy of)
        foreach(var obj in Objects) {
            if(obj.Address != actor) continue;
            if(obj.ObjectIndex >= 200 || obj is not IPlayerCharacter pc) return string.Empty;   // (GPose copies, NPCs: not shared)
            return CharacterIdent(pc.Name.TextValue, pc.HomeWorld.RowId);
        }
        return string.Empty;
    }

    // ------------------------------------------------------------------ sending yours

    private static string F(float v) => float.IsFinite(v) ? v.ToString("0.###", CultureInfo.InvariantCulture) : "0";   // (never "NaN": nobody could read the state)

    /// <summary>Your hands as the "state" message (empty list: holding nothing).</summary>
    private string HandsState() {
        var text = new StringBuilder("{\"v\":1,\"h\":[");
        var self = Objects.LocalPlayer;
        var first = true;
        if(self != null && !Client.IsGPosing)
            foreach(var hold in hands) {
                if(hold == null || hold.Releasing || hold.Test) continue;
                var to = hold.Actor == self.Address ? "self" : IdentOf(hold.Actor);
                if(to.Length == 0) continue;
                if(!first) text.Append(',');
                first = false;
                text.Append("{\"s\":").Append(hold.Side).Append(",\"to\":\"").Append(to).Append("\",\"z\":").Append(hold.Zone);
                if(hold.SlapId != 0) text.Append(",\"sl\":").Append(hold.SlapId).Append(hold.SlapGroup ? ",\"sg\":1" : string.Empty);   // (a slap by hand)
                if(hold.HasChain) text.Append(",\"g\":").Append(F(MathF.Round(hold.GripT * 50) / 50));
                if(hold.ClickedVertex >= 0 && hold.ClickedCloud is { } cloud && hold.ClickedVertex < cloud.Vertices.Count) {
                    var rest = cloud.Vertices[hold.ClickedVertex].Rest;
                    text.Append(",\"c\":[").Append(F(rest.X)).Append(',').Append(F(rest.Y)).Append(',').Append(F(rest.Z)).Append(']');
                }
                text.Append(",\"w\":").Append(F(HandDistanceLocked ? LockedHandDistance : config.HandDistance));
                if(hold.ElbowTwist != 0) text.Append(",\"e\":").Append(F(MathF.Round(hold.ElbowTwist)));
                if(bodies.TryGetValue(hold.Actor, out var body) && body.Springs[hold.Zone] is { } spring && !hold.Away) {
                    Vector3 o = spring.OffsetTarget, t = spring.TurnTarget;
                    text.Append(",\"p\":[").Append(F(o.X)).Append(',').Append(F(o.Y)).Append(',').Append(F(o.Z)).Append(',')
                        .Append(F(t.X)).Append(',').Append(F(t.Y)).Append(',').Append(F(t.Z)).Append(',').Append(F(spring.BulgeTarget)).Append(']');
                }
                text.Append('}');
            }
        text.Append(']');
        if(leashLines.Count > 0) {
            text.Append(",\"ll\":[");
            var firstLine = true;
            foreach(var line in leashLines) {
                var to = Objects.LocalPlayer is { } me && line.Actor == me.Address ? "self" : IsCompanion(line.Actor) && line.MinionRest != null ? "mself" : IdentOf(line.Actor);
                if(to.Length == 0) continue;   // (an NPC: nobody else sees them on it)
                if(!firstLine) text.Append(',');
                firstLine = false;
                text.Append("{\"to\":\"").Append(to).Append("\",\"s\":").Append(line.Side).Append(",\"n\":").Append(line.Slot)
                    .Append(",\"k\":\"").Append(line.Skin).Append('"');
                if(line.CuffFront) text.Append(",\"cf\":1");
                if(line.Length < 0.995f) text.Append(FormattableString.Invariant($",\"len\":{line.Length:0.##}"));
                if(to != "mself" && LeashAcceptedBy(line.Actor)) text.Append(",\"ok\":1");   // (they said yes: the others see it on them)
                if(to == "mself" && line.MinionRest is { } ms)
                    text.Append(FormattableString.Invariant($",\"ms\":[{ms.X:0.#####},{ms.Y:0.#####},{ms.Z:0.#####}]"));
                if(line.Crotch) text.Append(",\"cr\":1");
                if(line.SpotRest is { } sp) {
                    text.Append(FormattableString.Invariant($",\"sp\":[{sp.X:0.#####},{sp.Y:0.#####},{sp.Z:0.#####}]"));
                    if(line.SpotOut != 0) text.Append(FormattableString.Invariant($",\"so\":{line.SpotOut:0.####}"));
                }
                if(line.NippleRest is { } np)
                    text.Append(FormattableString.Invariant($",\"np\":[{np.X:0.#####},{np.Y:0.#####},{np.Z:0.#####}]"));
                if(line.NippleOut != 0) text.Append(FormattableString.Invariant($",\"no\":{line.NippleOut:0.####}"));
                text.Append('}');
            }
            text.Append(']');
            if(config.LeashMode is 1 or 2) text.Append(",\"lm\":").Append(config.LeashMode);
            text.Append(FormattableString.Invariant($",\"lkb\":{Math.Clamp(config.LeashClearance, 0f, 0.5f):0.###}"));   // (how far your chains keep off their bodies)
            if(MathF.Abs(config.LeashChainScale - 1) > 0.005f) text.Append(FormattableString.Invariant($",\"lsc\":{Math.Clamp(config.LeashChainScale, 0.5f, 2f):0.###}"));   // (your chains' links bigger / smaller)
            var tune = MyTune;   // (how your leashes sit - the others draw them so too)
            // (only if not as it comes - pairs have the defaults themselves)
            static bool Same(float a, float b) => MathF.Abs(a - b) < 1e-4f;
            var tuned = !(Same(tune.NippleOut, DefaultTune.NippleOut) && Same(tune.CrotchOut, DefaultTune.CrotchOut) && Same(tune.CrotchDown, DefaultTune.CrotchDown)
                          && Same(tune.RingAlong, DefaultTune.RingAlong) && Same(tune.RingSize, DefaultTune.RingSize) && Same(tune.MinionOut, DefaultTune.MinionOut) && Same(tune.Size, DefaultTune.Size));
            if(tuned) text.Append(FormattableString.Invariant($",\"lt\":[{tune.NippleOut:0.####},{tune.CrotchOut:0.####},{tune.CrotchDown:0.####},{tune.RingAlong:0.####},{tune.RingSize:0.###},{tune.MinionOut:0.####},{tune.Size:0.###}]"));
            if(yankCount > 0 && yankTo != 0 && IdentOf(yankTo) is { Length: > 0 } yanked)
                text.Append(",\"yk\":").Append(yankCount).Append(",\"ykt\":\"").Append(yanked).Append('"');
        }
        text.Append(CarryState());
        text.Append(KissState());
        text.Append(TouchState());
        if(!config.KissCrouch) text.Append(",\"kc\":0");   // (your legs take no part in a kiss on your lips)
        if(config.GrabCrouchOn) text.Append(",\"gc\":1");   // (you crouch and kneel to reach a grab: pairs see you do it)
        if(holdPoseStep != 0) text.Append(",\"hps\":").Append(holdPoseStep);   // (which way of holding hands: /slappy cpose)
        return text.Append(LeadState()).Append(",\"lc\":").Append(claimCount).Append(HandConsentState()).Append(LeashConsentState()).Append(",\"lg\":").Append(letGoCount).Append(leashCarry ? $",\"lo\":1,\"lks\":\"{leashCarrySkin}\"" : string.Empty).Append(SelfSpotState()).Append(PhoneState()).Append(SignState()).Append(FaceState()).Append(CrouchState()).Append(FollowState()).Append(UndressState()).Append(FightState()).Append(DpsState()).Append('}').ToString();
    }

    private void SendHands() {
        if(sync == null || syncUid.Length == 0) return;
        // at most ~10 a second (the last one always goes: it's built and sent once the wait is over)
        if((DateTime.UtcNow - lastStateAt).TotalSeconds < 0.1) return;
        var state = HandsState();
        if(state == lastSentState) return;
        if(state.Length > MaxStateLength) {
            if(!stateTooBigSaid) { stateTooBigSaid = true; Log.Warning($"[sync] what you hold is too much to send ({state.Length} characters) - not sent"); }
            return;
        }
        stateTooBigSaid = false;
        lastStateAt = DateTime.UtcNow;
        lastSentState = state;
        sync.Send("{\"t\":\"state\",\"d\":" + state + "}");
    }

    // ------------------------------------------------------------------ theirs

    private void ReceiveState(string uid, JsonElement root) {
        if(uid.Length == 0 || !root.TryGetProperty("d", out var d) || d.ValueKind != JsonValueKind.Object) return;
        if(!d.TryGetProperty("h", out var list) || list.ValueKind != JsonValueKind.Array) return;
        if(!remotes.TryGetValue(uid, out var remote)) remotes[uid] = remote = new RemotePlayer { Uid = uid };
        var wanted = new WantedHold?[2];
        foreach(var h in list.EnumerateArray()) {
            if(h.ValueKind != JsonValueKind.Object) continue;
            var side = Int(h, "s", -1);
            var zone = Int(h, "z", -1);
            if(side is < 0 or > 1 || zone < 0 || zone >= ZoneDef.All.Length) continue;
            var grip = Num(h, "g", float.NaN);
            var w = new WantedHold { Side = side, Zone = zone, To = Str(h, "to"), Grip = float.IsFinite(grip) ? Math.Clamp(grip, 0f, 1f) : float.NaN, Wheel = Num(h, "w", 0) };
            w.Wheel = Math.Clamp(w.Wheel, HandCloser, HandFurther);
            w.Elbow = Math.Clamp(Num(h, "e", 0), -150f, 150f);
            w.SlapId = Int(h, "sl", 0);
            w.SlapGroup = Int(h, "sg", 0) == 1;
            // (every number from a pair: finite and in range, or not taken - nothing they send can put a bone anywhere wild)
            if(h.TryGetProperty("c", out var c) && Vec(c, 0, 3) is { } clicked && clicked.Length() < 5) w.Clicked = clicked;
            if(h.TryGetProperty("p", out var p) && p.ValueKind == JsonValueKind.Array && p.GetArrayLength() == 7 &&
               Vec(p, 0, 7) is { } pullOffset && Vec(p, 3, 7) is { } pullTurn && Finite(p[6]) is { } bulge) {
                w.PullOffset = Vector3.Clamp(pullOffset, new Vector3(-0.5f), new Vector3(0.5f));
                w.PullTurn = Vector3.Clamp(pullTurn, new Vector3(-MathF.PI), new Vector3(MathF.PI));
                w.PullBulge = Math.Clamp(bulge, -1f, 1f);
            }
            if(w.To.Length > 0 && !HandsGrab(ZoneDef.All[zone])) continue;
            wanted[side] = w;
        }
        // (their hand holding yours changing over while you follow late: shown when you've got there too - FollowNatural.cs)
        var swapLate = HandSwapLate(remote, wanted);
        if(swapLate > 0 && remote.WantedLate == null) { remote.WantedLate = wanted; remote.WantedLateDue = Environment.TickCount64 / 1000.0 + swapLate; }
        else if(remote.WantedLate != null && Array.Exists(wanted, w => w != null && w.To == MyIdent() && ZoneDef.All[w.Zone].Kind == ZoneKind.Hand)) remote.WantedLate = wanted;   // (still waiting: the newest, when its moment comes)
        else { remote.Wanted = wanted; remote.WantedLate = null; }   // (...let go of meanwhile: at once)
        remote.LeashOut = Int(d, "lo", 0) == 1;
        var leashes = new List<WantedLeash>();
        remote.CarrySkin = KnownSkin(Str(d, "lks"));
        static Vector3? Spot(JsonElement l, string name) {
            if(!l.TryGetProperty(name, out var a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() != 3 ||
               !a[0].TryGetSingle(out var x) || !a[1].TryGetSingle(out var y) || !a[2].TryGetSingle(out var z)) return null;
            if(!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || MathF.Abs(x) >= 3 || MathF.Abs(y) >= 3 || MathF.Abs(z) >= 3) return null;
            return new Vector3(x, y, z);
        }
        if(d.TryGetProperty("ll", out var ll) && ll.ValueKind == JsonValueKind.Array)
            foreach(var l in ll.EnumerateArray()) {
                if(l.ValueKind != JsonValueKind.Object || leashes.Count >= LeashesPerHand * 2) continue;
                var to = Str(l, "to");
                if(to.Length == 0) continue;
                leashes.Add(new WantedLeash {
                    To = to, Side = Math.Clamp(Int(l, "s", 1), 0, 1), Slot = Math.Clamp(Int(l, "n", 0), 0, LeashesPerHand - 1), Skin = KnownSkin(Str(l, "k")),
                    CuffFront = Int(l, "cf", 0) == 1, Crotch = Int(l, "cr", 0) == 1, Ok = Int(l, "ok", 0) == 1, Nipple = Spot(l, "np"), Minion = Spot(l, "ms"),
                    NippleOut = l.TryGetProperty("no", out var no) && no.TryGetSingle(out var noValue) && float.IsFinite(noValue) ? Math.Clamp(noValue, -0.03f, 0.06f) : 0f,
                    Spot = Spot(l, "sp"),
                    SpotOut = l.TryGetProperty("so", out var so) && so.TryGetSingle(out var soValue) && float.IsFinite(soValue) ? Math.Clamp(soValue, -0.3f, 0.3f) : 0f,
                    Length = l.TryGetProperty("len", out var len) && len.TryGetSingle(out var lenValue) && float.IsFinite(lenValue) ? Math.Clamp(lenValue, 0.1f, 1f) : 1f,
                });
            }
        remote.WantedLeashes = leashes;
        remote.Tune = null;
        if(d.TryGetProperty("lt", out var lt) && lt.ValueKind == JsonValueKind.Array && lt.GetArrayLength() >= 7) {
            float V(int i, float lo, float hi, float fallback) => lt[i].TryGetSingle(out var v) && float.IsFinite(v) ? Math.Clamp(v, lo, hi) : fallback;
            remote.Tune = new LeashTune(V(0, -0.03f, 0.08f, DefaultTune.NippleOut), V(1, -0.2f, 0.3f, DefaultTune.CrotchOut), V(2, -0.2f, 0.3f, DefaultTune.CrotchDown),
                V(3, 0f, 1f, DefaultTune.RingAlong), V(4, 0.3f, 3f, DefaultTune.RingSize), V(5, -0.05f, 0.1f, DefaultTune.MinionOut), V(6, 0.5f, 3f, DefaultTune.Size));
        }
        remote.LeashMode = Int(d, "lm", 0);
        remote.HoldPoseStep = Math.Clamp(Int(d, "hps", 0), 0, 1000);
        remote.LeashClearance = d.TryGetProperty("lkb", out var lkb) && lkb.TryGetSingle(out var lkbValue) && float.IsFinite(lkbValue) ? Math.Clamp(lkbValue, 0f, 0.5f) : float.NaN;
        remote.LeashChainScale = d.TryGetProperty("lsc", out var lsc) && lsc.TryGetSingle(out var lscValue) && float.IsFinite(lscValue) ? Math.Clamp(lscValue, 0.5f, 2f) : 1f;
        remote.LeashFrontMode = remote.LeashMode == 1;
        ReceivePhone(remote, d);
        ReceiveSign(remote, d);
        ReceiveFace(remote, d);
        ReceiveCrouch(remote, d);
        ReceiveUndress(remote, d);
        try { ReceiveDps(remote, d); } catch(Exception) { }
        try { ReceiveCarry(remote, d); } catch(Exception) { }
        try { ReceiveKiss(remote, d); } catch(Exception) { }
        try { ReceiveTouch(remote, d); } catch(Exception) { }
        remote.GrabCrouch = Int(d, "gc", 0) == 1;
        remote.KissCrouch = Int(d, "kc", 1) != 0;
        try { ReceiveFight(remote, d); } catch(Exception) { }   // (a fight state that can't be read: not taken)
        var theirYanks = Int(d, "yk", 0);
        var yankTo = Str(d, "ykt");
        var yankMine = Objects.LocalPlayer is { } yankSelf ? IdentOf(yankSelf.Address) : string.Empty;
        var yankOk = leashes.Any(w => w.To == yankTo && (yankTo == yankMine ? IAcceptLeash(remote.Uid) : w.Ok));
        if(remote.YankCount >= 0 && theirYanks > remote.YankCount && remote.Owner != 0 && yankOk && byIdent.TryGetValue(yankTo, out var yankedHere) &&
           (DateTime.UtcNow - remote.YankedAt).TotalSeconds >= 0.35) {   // (as often as your own clicks can - not a stream of them)
            remote.YankedAt = DateTime.UtcNow;
            TriggerYank(remote.Owner, yankedHere);
        }
        remote.YankCount = theirYanks;
        // (they put you on their leash: your hand on theirs lets go - and your hold hands key with them goes off)
        if(remote.Owner != 0 && Objects.LocalPlayer is { } leashSelf && IdentOf(leashSelf.Address) is { Length: > 0 } mine)
            foreach(var w in leashes)
                if(w.To == mine && IAcceptLeash(remote.Uid)) {
                    var real = PairOfCopy(remote.Owner) is var lr and not 0 ? lr : remote.Owner;
                    if(IHoldHandOf(real)) { ReleaseHandsOn(remote.Owner); Log.Warning($"[leash] pair {remote.Uid} put you on their leash - your hand lets go"); }
                    if(holdHandsWith == real) { holdHandsMode.On = false; holdHandsWith = 0; }
                }
        ReceiveLead(remote, d);
        ReceiveHandConsent(remote, d);
        ReceiveLeashConsent(remote, d);
        // (where they really are - sent while they follow: the one leading them holds their character on screen, so the
        // game's own idea of it isn't it)
        if(d.TryGetProperty("me", out var me) && Vec(me, 0, 3) is { } at && at.Length() < 100000) { remote.SaysAt = at; remote.SaysAtTime = DateTime.UtcNow; }
        else remote.SaysAt = null;
        // (they pressed "let go of everything": your hands on them let go)
        var letGo = Int(d, "lg", -1);
        if(letGo >= 0) {
            if(remote.LetGoCount >= 0 && letGo > remote.LetGoCount && remote.Owner != 0) {
                ReleaseHandsOn(remote.Owner);
                // (your hold hands key on toggle, holding hands with them: off too)
                var real = PairOfCopy(remote.Owner) is var r and not 0 ? r : remote.Owner;
                if(holdHandsWith == real) { holdHandsMode.On = false; holdHandsWith = 0; }
                // (on your leash: they slipped off it)
                foreach(var line in leashLines.ToList())
                    if(RemoteFor(line.Actor) == remote) {
                        Chat.Print($"[Slappy & Grabby] {NameOf(line.Actor)} let go of everything - off your leash.");
                        TakeLeashOff(line, quiet: true);
                    }
                Log.Warning($"[let go] pair {remote.Uid} let go of everything - your hands on them let go");
            }
            remote.LetGoCount = letGo;
        }
        // (their presses: a new one - they take the lead; the first heard is only remembered)
        remote.Follows = Str(d, "fwt");
        var claims = Int(d, "lc", -1);
        if(claims >= 0) {
            if(remote.ClaimCount >= 0 && claims > remote.ClaimCount) remote.ClaimAt = DateTime.UtcNow;
            remote.ClaimCount = claims;
        }
    }

    private static int Int(JsonElement e, string name, int fallback) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : fallback;

    private static float Num(JsonElement e, string name, float fallback) =>
        e.TryGetProperty(name, out var v) && Finite(v) is { } f ? f : fallback;

    /// <summary>A number from a pair, if it's one and finite (not NaN / infinite / out of float's range).</summary>
    private static float? Finite(JsonElement v) =>
        v.ValueKind == JsonValueKind.Number && v.TryGetSingle(out var f) && float.IsFinite(f) ? f : null;

    /// <summary>Three numbers from a pair's array (from index <paramref name="at"/>, the array <paramref name="length"/>
    /// long) - all finite, or none.</summary>
    private static Vector3? Vec(JsonElement a, int at, int length) {
        if(a.ValueKind != JsonValueKind.Array || a.GetArrayLength() != length || at + 3 > length) return null;
        return Finite(a[at]) is { } x && Finite(a[at + 1]) is { } y && Finite(a[at + 2]) is { } z ? new Vector3(x, y, z) : null;
    }

    /// <summary>A pair left, unpaired or went elsewhere: their hands let go.</summary>
    private void DropRemote(string uid) {
        if(!remotes.Remove(uid, out var remote)) return;
        foreach(var hold in remote.Hands) ReleaseRemoteHold(hold);
    }

    private void DropAllRemotes() {
        foreach(var uid in new List<string>(remotes.Keys)) DropRemote(uid);
    }

    private void ReleaseRemoteHold(HandHold? hold) {
        if(hold == null || hold.Releasing) return;
        hold.Releasing = true;
        if(!hold.Away && HandOn(hold.Actor, hold.Zone) == null) LetPartGo(hold);
    }

    private static unsafe nint CompanionOf(nint actor) =>
        actor == 0 ? 0 : (nint)((FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)actor)->CompanionData.CompanionObject;

    /// <summary>Every frame (UI thread): each pair's hands onto what they hold, as they said.</summary>
    private void UpdateRemotes() {
        if(remotes.Count == 0) return;
        RefreshIdents();
        foreach(var (uid, remote) in remotes) {
            syncPeers.TryGetValue(uid, out var peer);
            remote.Owner = peer != null && peer.Online && byIdent.TryGetValue(peer.Ident, out var found0) ? found0 : 0;
            if(remote.Owner != 0 && !AutoCharacterOk(uid, remote.Owner)) remote.Owner = 0;   // (an auto pair: only the one really synced with you)
            var owner = remote.Owner;   // (the real one - their minion's theirs)
            // (walking with you as a copy on your screen: their hands drawn on the copy)
            if(remote.Owner != 0 && PairCopyOf(remote.Owner) is var copy and not 0) remote.Owner = copy;
            // their leashes: on whom, here
            var lines = new List<LeashLine>();
            var self = Objects.LocalPlayer?.Address ?? 0;
            if(remote.Owner != 0 && config.Enabled)
                foreach(var w in remote.WantedLeashes) {
                    // (their own minion: the real one's; you: only once you said yes; anyone else: once they did)
                    nint on;
                    if(w.To == "mself") on = w.Minion != null && owner != 0 ? CompanionOf(owner) : 0;
                    else if(w.To == "self") on = remote.Owner;
                    else on = byIdent.TryGetValue(w.To, out var found) ? found : 0;
                    if(on == 0 || on == remote.Owner) continue;
                    if(w.To != "mself" && (DrawnLalafell(on) || (owner != 0 && DrawnLalafell(owner)))) continue;   // (left out - whatever their side sends)
                    if(w.To != "mself" && (on == self ? !IAcceptLeash(remote.Uid) : !w.Ok)) continue;
                    lines.Add(new LeashLine { Actor = on, Side = w.Side, Slot = w.Slot, Skin = w.Skin, CuffFront = w.CuffFront, NippleRest = w.Nipple, NippleOut = w.NippleOut, Length = w.Length, SpotRest = w.To == "mself" ? null : w.Spot, SpotOut = w.SpotOut,
                        Crotch = w.Crotch, MinionRest = w.To == "mself" ? w.Minion : null });
                }
            remote.LeashLines = lines;
            for(var side = 0; side < 2; side++) {
                var hold = remote.Hands[side];
                var w = remote.Owner != 0 && config.Enabled ? remote.Wanted[side] : null;
                // (a new slap by hand: it goes, even with the last one's hand still on its way back)
                var newSlap = w is { SlapId: not 0 } && hold?.SlapId != w.SlapId;
                if(hold is { Releasing: true } && !newSlap) {
                    if(remote.Owner == 0) remote.Hands[side] = null;   // (their arm isn't here to blend back)
                    continue;
                }
                nint target = 0;
                if(w != null) target = w.To == "self" ? remote.Owner : byIdent.TryGetValue(w.To, out var found) ? found : 0;
                if(target != 0 && (DrawnLalafell(target) || (owner != 0 && DrawnLalafell(owner)))) target = 0;   // (left out - whatever their side sends)
                // (their Touch tick off: their grabs / slaps don't land on you - hand holding has its own asking)
                if(target != 0 && target == self && w != null && ZoneDef.All[w.Zone].Kind != ZoneKind.Hand && !PairTouchAllowed(remote.Uid)) target = 0;
                // (someone else's Touch off for this one: not shown here either)
                if(target != 0 && target != self && w != null && ZoneDef.All[w.Zone].Kind != ZoneKind.Hand && RemoteFor(target) is { } touched &&
                    IdentOf(remote.Owner) is { Length: > 0 } toucher && touched.TouchDenies.Contains(toucher)) target = 0;
                if(w == null || target == 0) {
                    ReleaseRemoteHold(hold);
                    continue;
                }
                if(hold == null || hold.Actor != target || hold.Zone != w.Zone || newSlap) {
                    // a new hold (or moved to another part): like yours start
                    ReleaseRemoteHold(hold);
                    Target t;
                    if(ZoneDef.All[w.Zone].Kind is ZoneKind.Skin or ZoneKind.Hand) {
                        // resting on the skin: lands on their spot (below) - till then, at the character
                        if(!Root(target, out var rootAt, out var rootTurn, out var rootScale)) { remote.Hands[side] = null; continue; }
                        t = new Target(target, w.Zone, rootAt + Vector3.UnitY, default, 0, Vector3.UnitZ, Vector3.UnitZ, 1f, rootTurn, rootScale, Vector3.Zero, Vector3.UnitY);
                    } else if(!TargetFor(target, w.Zone, out t)) { remote.Hands[side] = null; continue; }
                    hold = new HandHold {
                        Side = side, Actor = target, Zone = w.Zone, SurfaceWorld = t.Centre, HasTarget = true,
                        OutwardWorld = Vector3.Normalize(Vector3.Transform(t.Outward, t.RootRotation)),
                        UpWorld = Vector3.Normalize(Vector3.Transform(t.BodyUp, t.RootRotation)),
                        Weight = remote.Hands[side] is { } before && before.Actor == target ? before.Weight : 0, Size = t.Size,
                    };
                    if(w.SlapId != 0) {
                        // their slap: the swing played here too - the jolt and the sound when the hand lands
                        hold.Slap = true;
                        hold.SlapId = w.SlapId;
                        hold.SlapGroup = w.SlapGroup;
                        hold.Slapper = remote.Owner;
                        hold.Weight = 0;
                        var slapping = hold;
                        var by = remote;
                        hold.SlapImpact = () => RemoteSlapHit(by, slapping);
                    }
                    remote.Hands[side] = hold;
                    StartGrip(hold, t.Centre);
                    if(config.SnapToSkin) RequestSkin(remote.Owner);   // their hands' own skin
                    if(!float.IsNaN(w.Grip)) hold.GripT = Math.Clamp(w.Grip, GripMin, GripMax);
                } else if(!float.IsNaN(w.Grip) && MathF.Abs(w.Grip - hold.GripT) > 0.001f) {
                    hold.GripGoal = Math.Clamp(w.Grip, GripMin, GripMax);   // glides there (see RefreshHands)
                }
                hold.Wheel = w.Wheel;
                hold.ElbowTwist = w.Elbow;
                // the clicked spot: the nearest skin point of that part here (their skin and ours are the same models)
                if(w.Clicked != hold.ClickedRest) { hold.ClickedRest = w.Clicked; hold.ClickedCloud = null; hold.ClickedVertex = -1; }
                if(hold.ClickedRest is { } rest && hold.ClickedCloud == null && skins.TryGetValue(target, out var cloud) && cloud.Done) {
                    var kind = ZoneDef.All[hold.Zone].Kind;
                    var sideOfPart = SideOf(hold.Zone);
                    var best = -1;
                    var bestDistance = float.MaxValue;
                    foreach(var v in cloud.Vertices) {
                        if(kind == ZoneKind.Skin ? !ZoneDef.Touchable(v.Kind) : v.Kind != kind) continue;
                        if(sideOfPart >= 0 && !v.PartBone.EndsWith(sideOfPart == 0 ? "_l" : "_r", StringComparison.Ordinal)) continue;
                        var dist = Vector3.DistanceSquared(v.Rest, rest);
                        if(dist < bestDistance) { bestDistance = dist; best = v.Index; }
                    }
                    if(best >= 0) {
                        hold.ClickedVertex = best;
                        hold.ClickedCloud = cloud;
                        // land there, gliding over from where it was (the anchor kept: dropping it lost the old spot to
                        // glide from - every update jumped the hand straight over)
                        hold.AnchorWheel = float.NaN;
                    }
                }
                // the part pulled as they pull it (unless your own hand has it too: yours wins)
                if(!hold.Away && !hold.Slap && HandOn(target, w.Zone) == null) {   // (a slap: no pull - the jolt when it lands)
                    var spring = SpringFor(BodyFor(target), w.Zone);
                    spring.Held = true;
                    spring.OffsetTarget = w.PullOffset;
                    spring.TurnTarget = w.PullTurn;
                    spring.BulgeTarget = w.PullBulge;
                }
            }
        }
    }
}
