using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using GameCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace GrabbySlappy;

// Carrying a pair: /slappy carry (them targeted) picks them up - once they've said yes; the same again puts them down
// (or, carried: gets you down). /slappy cpose, carrying: the next way of carrying (CarryData.cs - bridal, piggyback,
// lifted in front, over the shoulder, under the arm, by the legs, dragged, sat on the shoulders).
//   - The carried one's whole body is posed from the simulation's numbers and hung on the carrier's chest - where the
//     load is, and what the holding arms hang from: as the pose has their hips against it, moving with it every
//     frame. Wherever their character really stands (close by) doesn't show.
//   - Whatever the two sizes: bridal and piggyback are placed by where they're held - the spots the carrier's hands
//     hold put on those hands (the carrier's reach is the carrier's body, the rest the carried one's own) - and in
//     every way the two trunks are kept from sinking into each other.
//   - Bridal (the first done this way): the holding hands are put on the other's actual skin. The one who carries
//     works out where once - for each hand, the skin nearest where the pose has the palm, on the carried one's back
//     and thigh, on their own shoulder - and sends it with the carry (each spot: from its joint, in that joint's own
//     axes); everyone, they too, then just bends each arm to its spot every frame. The carried one is seated by the
//     same spots: put so their held skin lies on the carrier's palms.
//   - The carrier keeps their own legs and hips (they walk) and their own head; their spine keeps moving as it's
//     animated, the pose's lean added on top; shoulders, arms and holding fingers are the pose's (against the chest).
//   - What hangs loose on the carried one dangles (which limbs, how loosely: by the way they're carried): each is
//     a weight on a spring toward where the pose has it, left behind as what it hangs from speeds up, slows, bobs.
//   - Dragged by the leg isn't hung on anything: the carried one lies on the ground, pulled along behind the ankle
//     they hold - a trailer: it only moves when that ankle gets further off than their reach - turned toward it.
//   - The carried one really walks along too - their keys don't move them: led to a spot of their own round the carrier
//     (in front, front left, front right, behind - apart from each other), facing them (so that's where they stand once
//     put down - not inside the carrier, nor each other), and a moment behind (as "Delayed random following" does,
//     whatever their own setting: about half a second, each place a little later than the last - not all moving as one).
//   - Far from the camera nothing dangles: the poses as they are.
// Each side sends whom it carries, how and in which place ("cys"), whose carrying it accepts ("cyk") and whom it just said no to ("cyn").
// Up to four at once (/slappy carries: the list - a name clicked: the next way of carrying that one; the carrier's
// arms hold the first) - and someone carried can carry others in turn. Never in a duty, PvP or GPose; players:
// only pairs who said yes; NPCs: anyone with a person's body (on your screen only).
public sealed partial class Plugin {
    private sealed class CarrySide {
        public readonly List<(string To, int Kind, int Slot, CarryFit? Fit)> Carries = new();   // whom they carry (each: that character's hash), how, and in which place round them
        public bool Said;                                   // (you're one of them, and you've been told)
        public readonly HashSet<string> Accepts = new();    // whose carrying they accept, right now
        public readonly HashSet<string> Denies = new();

        public bool Has(string ident) {
            foreach(var c in Carries) if(c.To == ident) return true;
            return false;
        }
    }

    /// <summary>Where the holding hands go, for one carry - worked out once by the one who carries (the spots found on
    /// the other's actual skin) and sent along, so nobody else has to: each spot by the joint of the body it's on, from
    /// that joint in the joint's own turned axes (that body's own units), and which way the skin faces there.
    /// 0, 1: the carrier's left / right hand, on the carried one. 2, 3: the carried one's left / right, on the carrier.</summary>
    private sealed class CarryFit {
        public int Kind = -1;
        public bool Near;          // (the joints: as solved the same size - else: as solved with the bigger carrier)
        public bool Snapped;       // (found on the skin - not just the pose's own spots)
        public float T;
        public nint Carrier, Carried;
        public long TriedAt;
        public Vector3 Nudge;      // (the carried one moved off where the way of carrying has them: to the carrier's left, up, forward - metres; as the carrier set it)
        public readonly string[] Joint = { string.Empty, string.Empty, string.Empty, string.Empty };
        public readonly Vector3[] At = new Vector3[4], Out = new Vector3[4];
    }

    /// <summary>The pose's own spot for one holding hand (0-3 as CarryFit): the joint, and the palm from it in metres of the pose's.</summary>
    private static (string Joint, Vector3 At) CarryNominal(int kind, int spot, bool near, float t) {
        var same = CarryData.Poses[kind][0];
        var tall = CarryData.Poses[kind][1];
        var (joints0, at0, joints1, at1) = spot < 2 ? (same.HoldJoint, same.HoldAt, tall.HoldJoint, tall.HoldAt) : (same.RestJoint, same.RestAt, tall.RestJoint, tall.RestAt);
        var side = spot & 1;
        // (lifted in front by a carrier a good deal bigger: their back's too broad to get the arms round - the carried
        // one's hands go on top of the carrier's shoulders instead, each on the one in front of it)
        if(kind == CarryData.InFront && spot >= 2 && !near) return (side == 0 ? "j_ude_a_r" : "j_ude_a_l", new Vector3(side == 0 ? 0.02f : -0.02f, 0.05f, 0f));
        if(side >= joints0.Length || side >= joints1.Length || side >= at0.Length || side >= at1.Length) return (string.Empty, default);
        var joint = near ? joints0[side] : joints1[side];
        if(joint.Length == 0) return (string.Empty, default);
        // (solved on the same joint at both sizes: in between - else the nearer size's as it is)
        return (joint, joints0[side] == joints1[side] ? Vector3.Lerp(at0[side], at1[side], t) : near ? at0[side] : at1[side]);
    }

    /// <summary>Your carry's hands, fitted (again when the way of carrying, the sizes or the bodies change - and till both
    /// skins have been read).</summary>
    private void CarryFitUpdate(CarryOne one, CarryEase e) {
        if(!CarryData.ByGrab[one.Kind]) { one.Fit = null; return; }
        var fit = one.Fit;
        var now = Environment.TickCount64;
        var stale = fit == null || fit.Kind != one.Kind || fit.Carrier != e.Carrier || fit.Carried != e.Carried || MathF.Abs(fit.T - e.T) > 0.12f;
        if(!stale && (fit!.Snapped || now - fit.TriedAt < 500)) return;
        var made = new CarryFit { Kind = one.Kind, Near = e.T < 0.5f, T = e.T, Carrier = e.Carrier, Carried = e.Carried, TriedAt = now, Snapped = true };
        for(var spot = 0; spot < 4; spot++) {
            var (joint, nominal) = CarryNominal(one.Kind, spot, made.Near, e.T);
            if(joint.Length == 0) continue;
            var on = spot < 2 ? e.Carried : e.Carrier;            // (whose body the spot is on)
            var at = nominal * (spot < 2 ? e.DUnit : e.KUnit);    // (in that body's own units)
            var facing = SafeNormal(at, Vector3.UnitZ);
            if(skins.TryGetValue(on, out var cloud) && cloud.Done && cloud.Vertices.Count > 0 && cloud.Rest.TryGetValue(joint, out var rest)) {
                // the skin nearest where the pose has the palm (the body at rest: the joint's turned axes are the model's own there)
                var want = rest.At + at;
                var best = float.MaxValue;
                SkinVertex? found = null;
                foreach(var v in cloud.Vertices) {
                    var far = Vector3.DistanceSquared(v.Rest, want);
                    if(far < best) { best = far; found = v; }
                }
                // (only skin right by where the pose has the palm: further off it's some other part - the pose's own spot stays)
                var near = 0.06f * (spot < 2 ? e.DUnit : e.KUnit);
                var moved = MathF.Sqrt(best);
                var took = found != null && moved < near;
                Log.Warning($"[carry] fit {CarryData.Names[one.Kind]} spot {spot} on {joint}: pose ({at.X:0.000}, {at.Y:0.000}, {at.Z:0.000}), nearest skin {moved:0.000} off{(took ? " - taken" : " - too far, pose's kept")}");
                if(took) { at = found!.Rest - rest.At; facing = SafeNormal(found.RestNormal, facing); }
            } else {
                made.Snapped = false;
                RequestSkin(on);
                if(fit == null || stale) Log.Warning($"[carry] fit {CarryData.Names[one.Kind]} spot {spot} on {joint}: no skin read yet - the pose's own spot for now");
            }
            made.Joint[spot] = joint;
            made.At[spot] = at;
            made.Out[spot] = facing;
        }
        one.Fit = made;
    }

    /// <summary>One you carry (or have asked to).</summary>
    private sealed class CarryOne {
        public nint Target;
        public string To = string.Empty;     // (a pair: their character's hash - empty: an NPC, your test copy)
        public string Name = string.Empty;
        public int Kind, Slot;               // (Slot: their place round you - where their own character keeps, and how late it follows)
        public bool WasOn, On;               // (WasOn: they'd said yes - their yes gone again is them getting down)
        public double FarSince = -1;
        public CarryFit? Fit;                // (where the holding hands go - CarryFitUpdate)
    }

    private const int CarryMost = 4;
    // (the way each next one is carried to begin with: all four fit on one carrier, more or less)
    private static readonly int[] CarryFirstKind = { 0, 1, 3, 4 };
    private readonly List<CarryOne> carries = new();
    private nint carriedByOwner;              // the pair carrying you, agreed: you walk with them (WalkWithPair.cs)
    private int carriedSlot;                  // (...and which of theirs you are)
    private readonly HashSet<string> carryOnce = new();
    private readonly Dictionary<string, DateTime> carryDenied = new();
    private string carryAsking = string.Empty;

    private readonly record struct CarryPair(nint Carrier, nint Carried, int Kind, float Weight, float T, float Size, bool Drag, Vector3 DragAt, Quaternion DragTurn, bool Loose, CarryFit? Fit);
    private CarryPair[] carryNow = Array.Empty<CarryPair>();
    private sealed class CarryEase { public int Kind; public float W, DragFloor, DragYaw, T, KUnit, DUnit; public nint Carrier, Carried; public bool DragOn, DragYawOn; public Vector3 DragAt; public CarryFit? Fit; }
    private readonly Dictionary<(nint, nint), CarryEase> carryEase = new();

    private const float CarryLooseWithin = 18f;   // (metres from the camera)
    private const float CarryPickUpWithin = 2f;   // (how close you have to stand to pick someone up)

    /// <summary>The one of yours this character is (them, or their copy).</summary>
    private CarryOne? CarryOf(nint actor) {
        if(actor == 0 || carries.Count == 0) return null;
        var real = PairOfCopy(actor) is var r and not 0 ? r : actor;
        foreach(var c in carries) if(c.Target == actor || c.Target == real || (PairOfCopy(c.Target) is var other and not 0 && other == real)) return c;
        return null;
    }

    private bool ICarry(RemotePlayer remote) {
        foreach(var c in carries) if(c.On && c.To.Length > 0 && RemoteFor(c.Target) == remote) return true;
        return false;
    }

    private bool CarriesMe(RemotePlayer remote) => carriedByOwner != 0 && remote.Owner == carriedByOwner;

    /// <summary>You're carrying someone (agreed).</summary>
    private bool CarryingNow {
        get {
            foreach(var c in carries) if(c.On) return true;
            return false;
        }
    }

    /// <summary>(LeadWalk.cs) The ones you carry: led - their own characters keep round you.</summary>
    private void CarryLed(HashSet<nint> holding) {
        foreach(var c in carries) if(c.On && ObjectAlive(c.Target)) holding.Add(LedKey(c.Target));
    }

    /// <summary>(LeadWalk.cs) Which place round you this led one has, carried by you (-1: not carried).</summary>
    private int CarrySlotOf(nint who) => CarryOf(who) is { On: true } c && LedKey(c.Target) == who ? c.Slot : -1;

    /// <summary>Where each one's own character keeps, round the carrier: in front, front left, front right, behind -
    /// apart from each other, and each facing the carrier (so that's where they stand once put down).</summary>
    private static float CarryAngle(int slot) => slot switch { 1 => 1.05f, 2 => -1.05f, 3 => MathF.PI, _ => 0f };

    // ---------------------------------------------------------------- the commands

    /// <summary>/slappy carry: your target picked up (a pair: asked first; up to four at once) - one you carry targeted:
    /// put down. Carried yourself (and not carrying, or your carrier targeted): you get down. Nobody targeted, carrying:
    /// the list.</summary>
    internal void CarryCommand(int wantSlot = -1) {
        if(Objects.LocalPlayer is not { } self) return;
        var who = Targets.Target is { } target && target.Address != self.Address ? (PairOfCopy(target.Address) is var real and not 0 ? real : target.Address) : 0;
        if(who != 0 && CarryOf(who) is { } held) { CarryStopOne(held, "put down."); return; }
        var onCarrier = who != 0 && carriedByOwner != 0 && (who == carriedByOwner || RemoteFor(who) is { } aimed && aimed.Owner == carriedByOwner);
        if(carriedByOwner != 0 && (onCarrier || (who == 0 && carries.Count == 0)) && RemoteFor(carriedByOwner) is { } by) {
            carryDenied[by.Uid] = DateTime.UtcNow.AddSeconds(20);
            carryOnce.Remove(by.Uid);
            Chat.Print("[Slappy & Grabby] you got down - they can't pick you up again for 20 seconds.");
            return;
        }
        if(who == 0) {
            if(carries.Count > 0) carryWindow.IsOpen = true;
            else Chat.Print("[Slappy & Grabby] target who to carry first.");
            return;
        }
        if(carries.Count >= CarryMost) { Chat.Print($"[Slappy & Grabby] you carry {CarryMost} already - put someone down first (/slappy carries)."); return; }
        if(!config.Enabled) { Chat.Print("[Slappy & Grabby] the plugin is off."); return; }
        if(NoFollowHere || Client.IsGPosing) { Chat.Print("[Slappy & Grabby] no carrying in a duty, PvP or GPose."); return; }
        if(SelfRiding()) { Chat.Print("[Slappy & Grabby] not from a mount."); return; }
        if(Root(self.Address, out var here, out _, out _) && Root(who, out var there, out _, out _) && Vector3.Distance(here, there) > CarryPickUpWithin) {
            Chat.Print("[Slappy & Grabby] too far away - stand right by them to pick them up.");
            return;
        }
        if(who == testClone && testClone != 0) {
            var copy = CarryStart(who, string.Empty, wantSlot);
            Chat.Print($"[Slappy & Grabby] carrying your copy: {CarryData.Names[copy.Kind]}. /slappy cpose: another way. /slappy carry on them: put down.");
            return;
        }
        // an NPC: just picked up (nobody to ask) - on your screen only, like one led by the hand
        if(!IsPlayer(who)) {
            if(IsCompanion(who) || !CarryBodyOk(who)) { Chat.Print("[Slappy & Grabby] that one can't be carried (it needs a person's body)."); return; }
            var npc = CarryStart(who, string.Empty, wantSlot);
            Chat.Print($"[Slappy & Grabby] carrying {npc.Name}: {CarryData.Names[npc.Kind]}. /slappy cpose: another way. /slappy carry on them: put down.");
            return;
        }
        if(IdentOf(who) is not { Length: > 0 } ident) { Chat.Print("[Slappy & Grabby] other players: only your pairs can be carried."); return; }
        if(RemoteFor(who) is not { } remote) {
            if(PairUidHere(ident, out var why) is not { } uid) { Chat.Print($"[Slappy & Grabby] can't carry {NameOf(who)}: {why}"); return; }
            if(!remotes.ContainsKey(uid)) remotes[uid] = new RemotePlayer { Uid = uid };
            remote = remotes[uid];
        }
        if(remote.Carry.Has(MyIdent())) { Chat.Print($"[Slappy & Grabby] {NameOf(who)} is asking to carry you - answer that first."); return; }
        var asked = CarryStart(who, ident, wantSlot);
        Chat.Print($"[Slappy & Grabby] asked {asked.Name} - once they accept you carry them. /slappy carry on them again: never mind.");
    }

    private CarryOne CarryStart(nint who, string ident, int wantSlot = -1) {
        var slot = 0;
        while(slot < CarryMost - 1 && carries.Any(c => c.Slot == slot)) slot++;
        if(wantSlot >= 0 && wantSlot < CarryMost && !carries.Any(c => c.Slot == wantSlot)) slot = wantSlot;   // (the place clicked in the list)
        var one = new CarryOne { Target = who, To = ident, Name = NameOf(who), Slot = slot, Kind = CarryFirstKind[Math.Clamp(slot, 0, CarryFirstKind.Length - 1)] };
        carries.Add(one);
        // (a hand of yours on them: let go - your arms are the carry's)
        foreach(var h in hands) if(h is { Releasing: false } && (h.Actor == who || PairOfCopy(h.Actor) == who)) h.Releasing = true;
        carryWindow.IsOpen = true;
        return one;
    }

    private void CarryStopOne(CarryOne one, string why) {
        if(!carries.Remove(one)) return;
        if(why.Length > 0) Chat.Print($"[Slappy & Grabby] {one.Name}: {why}");
    }

    /// <summary>Everyone you carry: put down.</summary>
    internal void CarryStop(string why) {
        if(carries.Count == 0) return;
        carries.Clear();
        if(why.Length > 0) Chat.Print($"[Slappy & Grabby] carrying: {why}");
    }

    /// <summary>All of it over (let go of everything): whom you carry is put down, and you get down.</summary>
    internal void CarryStopAll() {
        CarryStop(string.Empty);
        var mine = MyIdent();
        foreach(var remote in remotes.Values) {
            if(!remote.Carry.Has(mine)) continue;
            carryDenied[remote.Uid] = DateTime.UtcNow.AddSeconds(20);
            carryOnce.Remove(remote.Uid);
        }
    }

    private void CarryNext(CarryOne one) {
        var place = Array.IndexOf(CarryData.Order, one.Kind);
        one.Kind = CarryData.Order[(place + 1) % CarryData.Order.Length];
        Chat.Print($"[Slappy & Grabby] {one.Name}: {CarryData.Names[one.Kind]}.");
    }

    /// <summary>/slappy cpose, carrying: the next way of carrying - the one of yours you've targeted, else the first.
    /// False: no carrying going on.</summary>
    private bool NextCarryPose() {
        if(carries.Count == 0) {
            if(carriedByOwner == 0) return false;
            Chat.Print("[Slappy & Grabby] the one carrying you picks how (/slappy carry gets you down).");
            return true;
        }
        CarryNext(Targets.Target is { } target && CarryOf(target.Address) is { } aimed ? aimed : carries.OrderBy(c => c.Slot).First());
        return true;
    }

    private bool CarryWhitelisted(string uid) => ConsentFor(uid, static p => p.CarryOk, static a => a.CarryOk, config.DefCarryOk);

    /// <summary>What you've set for someone: a pair's own ticks - an auto pair's - and for anyone you've set nothing for
    /// yet, your default (the cog's Consent tab).</summary>
    private bool ConsentFor(string uid, Func<SyncPair, bool> pair, Func<AutoPairPref, bool> auto, bool unset) {
        foreach(var p in config.SyncPairs) if(p.Uid == uid) return pair(p);
        return AutoPrefForUid(uid) is { } known ? auto(known) : unset;
    }
    private bool CarryAccepted(string uid) => !(carryDenied.TryGetValue(uid, out var until) && until > DateTime.UtcNow) && (carryOnce.Contains(uid) || CarryWhitelisted(uid));

    // ---------------------------------------------------------------- the list (/slappy carries)

    internal Window carryWindow = null!;

    private sealed class CarryWindow : Window {
        private readonly Plugin plugin;

        public CarryWindow(Plugin plugin) : base("Carrying###GrabbySlappyCarry", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse) {
            this.plugin = plugin;
        }

        public override void Draw() {
            var scale = ImGuiHelpers.GlobalScale;
            if(plugin.carries.Count == 0) { IsOpen = false; return; }
            // four places, like the leashes' window: someone there - their name (a click: the next way of carrying
            // them) and a red x beside it (put down); nobody - a click picks your target up into it
            var width = 170 * scale;
            var height = 26 * scale;
            CarryOne? down = null;
            if(ImGui.BeginTable("##carried", 2, ImGuiTableFlags.SizingFixedFit)) {
                ImGui.TableSetupColumn("##a", ImGuiTableColumnFlags.WidthFixed, width);
                ImGui.TableSetupColumn("##b", ImGuiTableColumnFlags.WidthFixed, width);
                for(var slot = 0; slot < CarryMost; slot++) {
                    if(slot % 2 == 0) ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    CarryOne? one = null;
                    foreach(var c in plugin.carries) if(c.Slot == slot) one = c;
                    var label = $"{slot + 1}.  {(one != null ? (one.Name.Length > 0 ? one.Name : "?") + (one.On ? string.Empty : "  (asking)") : "-")}##carry{slot}";
                    if(one == null) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.2f, 0.2f, 0.2f, 0.35f));
                    var clicked = ImGui.Button(label, new Vector2(one != null ? width - height - 3 * scale : width, height));
                    if(one == null) ImGui.PopStyleColor();
                    if(one == null) {
                        if(ImGui.IsItemHovered()) ImGui.SetTooltip("Free. A click: your target is picked up into this place (stand right by them).");
                        if(clicked) plugin.CarryCommand(slot);
                        ImGui.TextDisabled(" ");
                        continue;
                    }
                    if(ImGui.IsItemHovered()) ImGui.SetTooltip($"{CarryData.Names[Math.Clamp(one.Kind, 0, CarryData.Names.Length - 1)]}\nA click: the next way of carrying them (the same as /slappy cpose with them targeted).");
                    if(clicked) plugin.CarryNext(one);
                    ImGui.SameLine(0, 3 * scale);
                    ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.62f, 0.12f, 0.12f, 0.9f));
                    ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.82f, 0.18f, 0.18f, 1f));
                    ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.95f, 0.25f, 0.25f, 1f));
                    if(ImGui.Button($"x##down{slot}", new Vector2(height, height))) down = one;
                    ImGui.PopStyleColor(3);
                    if(ImGui.IsItemHovered()) ImGui.SetTooltip($"Put {one.Name} down");
                    ImGui.TextDisabled(CarryData.Names[Math.Clamp(one.Kind, 0, CarryData.Names.Length - 1)]);
                }
                ImGui.EndTable();
            }
            if(down != null) plugin.CarryStopOne(down, "put down.");
            if(plugin.carries.Count > 1 && ImGui.Button("Put everyone down")) plugin.CarryStop("everyone put down.");
            plugin.CarryDevDraw();
        }
    }

    // (dev: the carried one moved off where a way of carrying has them - metres, to the carrier's left / up / forward of the
    // carrier; on this screen only, never sent, gone on a reload - for finding what each build of body needs)
    private Vector3[]? carryNudges;   // (X: left, Y: up, Z: forward - per way of carrying; kept in your settings, sent with what you carry)
    private Vector3[] CarryNudges {
        get {
            if(carryNudges != null) return carryNudges;
            carryNudges = new Vector3[CarryMost * CarryData.Poses.Length];   // (by place round you, then by way of carrying)
            var kept = config.CarryNudges;
            if(kept != null)
                for(var i = 0; i < carryNudges.Length && i * 3 + 2 < kept.Length; i++) {
                    var v = new Vector3(kept[i * 3], kept[i * 3 + 1], kept[i * 3 + 2]);
                    if(float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z)) carryNudges[i] = Vector3.Clamp(v, new Vector3(-0.5f), new Vector3(0.5f));
                }
            return carryNudges;
        }
    }

    private static int CarryNudgeAt(int slot, int kind) => slot >= 0 && slot < CarryMost && kind >= 0 && kind < CarryData.Poses.Length ? slot * CarryData.Poses.Length + kind : -1;

    private void CarryNudgesKeep() {
        var all = CarryNudges;
        var kept = new float[all.Length * 3];
        for(var i = 0; i < all.Length; i++) { kept[i * 3] = all[i].X; kept[i * 3 + 1] = all[i].Y; kept[i * 3 + 2] = all[i].Z; }
        config.CarryNudges = kept;
        Save();
    }

    private int carryNudgeSlot = -1;   // (which of the ones you carry the sliders move)

    private void CarryDevDraw() {
        CarryOne? one = null, first = null;
        var count = 0;
        foreach(var c in carries) {
            if(!c.On) continue;
            count++;
            if(first == null || c.Slot < first.Slot) first = c;
            if(c.Slot == carryNudgeSlot) one = c;
        }
        one ??= first;
        if(one == null || CarryNudgeAt(one.Slot, one.Kind) is not (>= 0 and var at)) return;
        carryNudgeSlot = one.Slot;
        ImGui.Separator();
        if(count > 1)
            foreach(var c in carries.OrderBy(c => c.Slot)) {
                if(!c.On) continue;
                if(ImGui.RadioButton($"{c.Slot + 1}. {(c.Name.Length > 0 ? c.Name : "?")}##carrynudge{c.Slot}", c.Slot == carryNudgeSlot)) carryNudgeSlot = c.Slot;
                ImGui.SameLine();
            }
        if(count > 1) ImGui.NewLine();
        var keep = false;
        ref var off = ref CarryNudges[at];
        ImGui.SetNextItemWidth(220 * ImGuiHelpers.GlobalScale);
        ImGui.SliderFloat("left / right##carrydevx", ref off.X, -0.5f, 0.5f, "%.3f m");
        keep |= ImGui.IsItemDeactivatedAfterEdit();
        ImGui.SetNextItemWidth(220 * ImGuiHelpers.GlobalScale);
        ImGui.SliderFloat("up / down##carrydevy", ref off.Y, -0.5f, 0.5f, "%.3f m");
        keep |= ImGui.IsItemDeactivatedAfterEdit();
        ImGui.SetNextItemWidth(220 * ImGuiHelpers.GlobalScale);
        ImGui.SliderFloat("forward / back##carrydevz", ref off.Z, -0.5f, 0.5f, "%.3f m");
        keep |= ImGui.IsItemDeactivatedAfterEdit();
        off = Vector3.Clamp(off, new Vector3(-0.5f), new Vector3(0.5f));
        if(ImGui.Button("Reset##carrydev")) { off = default; keep = true; }
        if(keep) CarryNudgesKeep();
    }

    // ---------------------------------------------------------------- every frame (UI)

    private void UpdateCarry() {
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0.001f, 0.1f);
        var now = clock.Elapsed.TotalSeconds;
        var active = new List<(nint Carrier, nint Carried, int Kind, CarryFit? Fit)>();
        nint by = 0;
        var bySlot = 0;
        var asking = string.Empty;
        if(Objects.LocalPlayer is not { } self) {
            carriedByOwner = 0; carryAsking = string.Empty;
            foreach(var c in carries) c.On = false;
            carryNow = Array.Empty<CarryPair>(); carryEase.Clear();
            return;
        }
        var mine = MyIdent();
        var off = !config.Enabled || NoFollowHere || Client.IsGPosing;
        if(off && carries.Count > 0) CarryStop("everyone put down.");

        // yours: each one - gone, or far off for a while: over; a pair: once they've said yes
        foreach(var one in carries.OrderBy(c => c.Slot).ToArray()) {   // (by place: your arms hold the lowest-numbered one)
            one.On = false;
            if(!ObjectAlive(one.Target) || (one.To.Length > 0 && RemoteFor(one.Target) == null)) { CarryStopOne(one, "gone - not carried any more."); continue; }
            if(Root(self.Address, out var here, out _, out _) && Root(one.Target, out var there, out _, out _)) {
                if(Vector3.Distance(here, there) > 20f) {
                    if(one.FarSince < 0) one.FarSince = now;
                    else if(now - one.FarSince > 2) { CarryStopOne(one, "too far apart - not carried any more."); continue; }
                } else one.FarSince = -1;
            }
            if(one.To.Length == 0) one.On = true;   // (an NPC, your test copy: nobody to ask)
            else if(RemoteFor(one.Target) is { } theirs) {
                if(theirs.Carry.Accepts.Contains(mine)) {
                    if(!one.WasOn) Chat.Print($"[Slappy & Grabby] {one.Name} said yes - you carry them: {CarryData.Names[one.Kind]}. /slappy cpose (them targeted) or their name in /slappy carries: another way.");
                    one.WasOn = true;
                    one.On = true;
                } else if(one.WasOn) { CarryStopOne(one, "got down."); continue; }
                else if(theirs.Carry.Denies.Contains(mine)) { CarryStopOne(one, "said no."); continue; }
            }
            if(one.On) active.Add((self.Address, one.Target, one.Kind, one.Fit));
        }

        // the pairs': each one's carrying you (if you said yes) or other pairs (if those did)
        if(!off)
            foreach(var remote in remotes.Values) {
                var side = remote.Carry;
                if(remote.Owner == 0 || side.Carries.Count == 0) { side.Said = false; continue; }
                var withMe = false;
                foreach(var (to, kind, slot, theirFit) in side.Carries) {
                    if(kind < 0 || kind >= CarryData.Poses.Length) continue;
                    if(to == mine) {
                        withMe = true;
                        if(CarryOf(remote.Owner) != null) continue;   // (one you carry: not carrying you at the same time)
                        if(!CarryAccepted(remote.Uid)) {
                            if(!(carryDenied.TryGetValue(remote.Uid, out var until) && until > DateTime.UtcNow) && asking.Length == 0) asking = remote.Uid;
                            continue;
                        }
                        if(by != 0) continue;   // (carried by one at a time)
                        by = remote.Owner;
                        bySlot = slot;
                        active.Add((remote.Owner, self.Address, kind, theirFit));
                        if(!side.Said) {
                            side.Said = true;
                            Chat.Print($"[Slappy & Grabby] {NameOf(remote.Owner)} carries you. /slappy carry gets you down.");
                        }
                        continue;
                    }
                    if(!byIdent.TryGetValue(to, out var whom) || whom == 0) continue;
                    if(RemoteFor(whom) is not { } other || other == remote || other.Owner == 0 || IdentOf(remote.Owner) is not { Length: > 0 } from || !other.Carry.Accepts.Contains(from)) continue;
                    active.Add((remote.Owner, other.Owner, kind, theirFit));
                }
                if(!withMe) side.Said = false;
            }
        // (whoever stopped asking: their "yes" is used up)
        if(carryOnce.Count > 0) carryOnce.RemoveWhere(uid => !remotes.TryGetValue(uid, out var r) || !r.Carry.Has(mine));
        carriedByOwner = by;
        carriedSlot = bySlot;
        carryAsking = asking;
        if(carryAsking.Length > 0 && handsAsking.Length == 0 && leashAsking.Length == 0) DrawCarryPrompt();
        else if(kissAsking.Length > 0 && carryAsking.Length == 0 && handsAsking.Length == 0 && leashAsking.Length == 0) DrawKissPrompt();

        // who's posed, and how far into it: eased in once they're close, out as it ends - one way of carrying eased out
        // before the next comes in
        var next = new List<CarryPair>(active.Count);
        foreach(var (carrier, carried, kind, fit) in active) {
            var key = (carrier, carried);
            if(!carryEase.TryGetValue(key, out var e)) carryEase[key] = e = new CarryEase { Kind = kind };
            e.Fit = fit != null && fit.Kind == kind ? fit : null;
            e.Carrier = CarryShown(carrier);
            e.Carried = CarryShown(carried);
            // (picked up from close by; once carried, their own character may be a good way behind - it follows a moment late)
            var near = Root(e.Carrier, out var a, out _, out _) && Root(e.Carried, out var b, out _, out _) && Vector3.Distance(a, b) < (e.W > 0 ? 14f : 4f);
            if(e.Kind != kind) { e.W -= dt / 0.2f; if(e.W <= 0) { e.W = 0; e.Kind = kind; } }
            else e.W = Math.Clamp(e.W + (near ? dt / 0.45f : -dt / 0.3f), 0f, 1f);
            if(e.W > 0 && CarryMeasure(e, dt, out var made)) next.Add(made);
        }
        if(carryEase.Count > active.Count)
            foreach(var key in carryEase.Keys.ToArray()) {
                if(active.Any(x => x.Carrier == key.Item1 && x.Carried == key.Item2)) continue;
                var e = carryEase[key];
                e.W -= dt / 0.3f;
                if(e.W <= 0 || !ObjectAlive(e.Carrier) || !ObjectAlive(e.Carried)) { carryEase.Remove(key); continue; }
                if(CarryMeasure(e, dt, out var made)) next.Add(made);
            }
        // (for the log, while a carry's hands reach for spots: how far each had to go, every couple of seconds)
        if(carryNow.Length > 0 && now - carryLoggedAt > 2 && (carryReachOff[0] + carryReachOff[1] + carryReachOff[2] + carryReachOff[3] + carrySeatMoved) > 0) {
            carryLoggedAt = now;
            Log.Warning($"[carry] reach: seat moved {carrySeatMoved:0.000}; carrier L {carryReachOff[0]:0.000} R {carryReachOff[1]:0.000}; carried L {carryReachOff[2]:0.000} R {carryReachOff[3]:0.000} (model units; over {CarryReachMost} of an arm: not reached for)");
            Array.Clear(carryReachOff);
            carrySeatMoved = 0;
        }
        // (yours: where the holding hands go, worked out here - once - and sent along)
        foreach(var one in carries)
            if(one.On && carryEase.TryGetValue((self.Address, one.Target), out var mineEase) && mineEase.W > 0) {
                CarryFitUpdate(one, mineEase);
                if(one.Fit != null && CarryNudgeAt(one.Slot, one.Kind) is >= 0 and var nudgeAt) one.Fit.Nudge = CarryNudges[nudgeAt];
            }
            else if(!one.On) one.Fit = null;
        // (someone carried who carries someone else: posed as carried first - what they carry hangs on them as they end up)
        if(next.Count > 1) {
            int Depth(CarryPair pair) {
                var depth = 0;
                var who = pair.Carrier;
                for(var n = 0; n < 4; n++) {
                    var above = next.FindIndex(q => q.Carried == who);
                    if(above < 0) break;
                    depth++;
                    who = next[above].Carrier;
                }
                return depth;
            }
            var ordered = next.Select(pair => (pair, Depth(pair))).OrderBy(x => x.Item2).Select(x => x.pair).ToList();
            next = ordered;
        }
        carryNow = next.Count > 0 ? next.ToArray() : Array.Empty<CarryPair>();
    }

    /// <summary>One pair as it's to be posed this frame: how much bigger the carrier is (between the two solved sizes), the
    /// carrier's size against the pose's - and, dragged, where on the ground the carried one lies now.</summary>
    private unsafe bool CarryMeasure(CarryEase e, float dt, out CarryPair made) {
        made = default;
        var kPose = Pose(e.Carrier, out _);
        var dPose = Pose(e.Carried, out _);
        if(kPose == null || dPose == null || kPose->Skeleton == null || dPose->Skeleton == null) return false;
        if(!Root(e.Carrier, out var kAt, out var kTurn, out var kScale) || !Root(e.Carried, out _, out _, out var cScale)) return false;
        int kHara = BoneIndex(BodyFor(e.Carrier), kPose, "n_hara"), dHara = BoneIndex(BodyFor(e.Carried), dPose, "n_hara");
        if(kHara < 0 || dHara < 0 || kHara >= kPose->Skeleton->ReferencePose.Length || dHara >= dPose->Skeleton->ReferencePose.Length) return false;
        // (by where each one's hips stand)
        var kHigh = kPose->Skeleton->ReferencePose[kHara].Translation.Y;
        var dHigh = dPose->Skeleton->ReferencePose[dHara].Translation.Y;
        if(!(kHigh > 0.05f) || !(dHigh > 0.05f)) return false;
        var kSize = kHigh / CarryData.CarrierHipsHigh;                      // (the carrier's own units per metre of the pose's)
        var dSize = dHigh / CarryData.CarriedHipsHigh * cScale.Y;           // (the carried one, world, against the pose's)
        var t = Math.Clamp((kSize * kScale.Y / dSize - 1) / 0.3f, 0f, 1f);
        if(!float.IsFinite(t) || !float.IsFinite(dSize)) return false;
        e.T = t; e.KUnit = kSize; e.DUnit = dHigh / CarryData.CarriedHipsHigh;
        var drag = e.Kind == CarryData.Dragged;
        Vector3 dragAt = default;
        var dragTurn = Quaternion.Identity;
        if(!drag) { e.DragOn = false; e.DragYawOn = false; }
        else {
            var same = CarryData.Poses[e.Kind][0];
            var tall = CarryData.Poses[e.Kind][1];
            var grip = Vector3.Lerp(same.Grip, tall.Grip, t) * dSize;
            var reach = MathF.Max(0.2f, MathF.Sqrt(grip.X * grip.X + grip.Z * grip.Z));
            // the ankle they hold (the carrier's right), as it moves
            var ankle = ModelPoint(e.Carrier, BodyFor(e.Carrier), "j_asi_d_r", out var ankleAt) ? kAt + Vector3.Transform(ankleAt * kScale, kTurn) : kAt;
            if(!e.DragOn || Vector3.Distance(e.DragAt, ankle) > 5f) {
                // (to begin with: straight out behind the carrier)
                e.DragAt = ankle + SafeNormal(Horizontal(Vector3.Transform(-Vector3.UnitZ, kTurn)), -Vector3.UnitZ) * reach;
                e.DragFloor = kAt.Y;
                e.DragOn = true;
                e.DragYawOn = false;
            }
            // a trailer: pulled along only once the ankle is further off than they reach - and pushed back, not walked
            // through, when the carrier backs onto them
            var away = Horizontal(e.DragAt - ankle);
            var far = away.Length();
            // (not snapped there: hauled, quickly - their arms take up the difference)
            var hauled = e.DragAt;
            if(far > reach) hauled = ankle + away / far * reach;
            else if(far < reach * 0.6f) hauled = ankle + (far > 0.01f ? away / far : SafeNormal(Horizontal(Vector3.Transform(-Vector3.UnitZ, kTurn)), -Vector3.UnitZ)) * reach * 0.6f;
            e.DragAt += Horizontal(hauled - e.DragAt) * (1 - MathF.Exp(-dt * 16));
            // (never left further behind than their arms can make up)
            var left = Horizontal(e.DragAt - ankle);
            if(left.Length() > reach * 1.12f) e.DragAt = ankle + left / left.Length() * reach * 1.12f;
            // on the ground under them (eased over steps)
            var floor = FloorUnder(new Vector3(e.DragAt.X, kAt.Y, e.DragAt.Z), kAt.Y) is { } ground && MathF.Abs(ground - kAt.Y) < 1.5f ? ground : kAt.Y;
            e.DragFloor += (floor - e.DragFloor) * (1 - MathF.Exp(-dt * 10));
            dragAt = new Vector3(e.DragAt.X, e.DragFloor + (same.HipsHigh + (tall.HipsHigh - same.HipsHigh) * t) * dSize, e.DragAt.Z);
            // turned so the way from their hips to their grip points at the ankle
            var toAnkle = Horizontal(ankle - e.DragAt);
            var yaw = toAnkle.Length() > 0.01f ? MathF.Atan2(toAnkle.X, toAnkle.Z) - MathF.Atan2(grip.X, grip.Z) : e.DragYaw;
            // (swung round to it, not snapped: the body's long, and on the ground)
            e.DragYaw = e.DragYawOn ? e.DragYaw + WrapAngle(yaw - e.DragYaw) * (1 - MathF.Exp(-dt * 9)) : yaw;
            e.DragYawOn = true;
            yaw = e.DragYaw;
            dragTurn = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw) * Quaternion.Slerp(same.HipsTurn, tall.HipsTurn, t));
            if(!float.IsFinite(dragAt.X) || !float.IsFinite(dragAt.Y) || !float.IsFinite(dragAt.Z) || !float.IsFinite(dragTurn.W)) return false;
        }
        // (what hangs loose only swings near the camera - further off, the pose as it is)
        var loose = !CameraPosition(out var camera) || Vector3.Distance(camera, kAt) < CarryLooseWithin;
        made = new CarryPair(e.Carrier, e.Carried, e.Kind, SmoothStep(e.W), t, kSize, drag, dragAt, dragTurn, loose, e.Fit);
        return true;
    }

    /// <summary>A body the poses fit: a person's skeleton (hips, a chest, arms).</summary>
    private unsafe bool CarryBodyOk(nint actor) {
        var pose = Pose(actor, out _);
        if(pose == null || pose->Skeleton == null) return false;
        var body = BodyFor(actor);
        return BoneIndex(body, pose, "n_hara") >= 0 && BoneIndex(body, pose, "j_sebo_c") >= 0 && BoneIndex(body, pose, "j_ude_a_l") >= 0 && BoneIndex(body, pose, "j_asi_a_l") >= 0;
    }

    /// <summary>An NPC you carry swapped for its copy (LeadWalk.cs: taken out of range, the real one would vanish): the copy is the one carried now.</summary>
    private void CarryRetarget(nint from, nint to) {
        if(CloneOf(to) is not { Pair: false }) return;
        foreach(var c in carries) if(c.Target == from) c.Target = to;
        foreach(var key in carryEase.Keys.ToArray())
            if(key.Item2 == from) { carryEase[(key.Item1, to)] = carryEase[key]; carryEase.Remove(key); }
    }

    /// <summary>The one drawn for a character: the copy standing in for them (a pair led by the hand, the one leading you), else them.</summary>
    private nint CarryShown(nint actor) {
        var real = PairOfCopy(actor) is var r and not 0 ? r : actor;
        foreach(var c in npcClones) if(c.Swapped && c.Original == real && c.Clone != 0) return c.Clone;
        return real;
    }

    private void DrawCarryPrompt() {
        if(!remotes.TryGetValue(carryAsking, out var remote) || remote.Owner == 0) return;
        var name = NameOf(remote.Owner);
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.Pos + viewport.Size / 2, ImGuiCond.Always, new Vector2(0.5f, 0.5f));
        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse;
        if(!ImGui.Begin("##carryprompt", flags)) { ImGui.End(); return; }
        ImGui.TextColored(new Vector4(1f, 0.6f, 0.85f, 1f), name);
        ImGui.SameLine(0, 4);
        ImGui.TextUnformatted("wants to pick you up and carry you - carried, they move your character (/slappy carry gets you down).");
        ImGui.Spacing();
        var width = 120 * ImGuiHelpers.GlobalScale;
        var row = width * 3 + ImGui.GetStyle().ItemSpacing.X * 2;
        var free = ImGui.GetContentRegionAvail().X - row;
        if(free > 0) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + free / 2);
        if(ImGui.Button("Accept Always", new Vector2(width, 0))) {
            // (a pair: its Carry tick; an auto pair: theirs - in the Auto-Pairs list)
            if(config.SyncPairs.FirstOrDefault(p => p.Uid == carryAsking) is { } pair) pair.CarryOk = true;
            else if(AutoPrefMakeForUid(carryAsking, name) is { } auto) auto.CarryOk = true;
            else carryOnce.Add(carryAsking);
            Save();
            Log.Warning($"[carry] {remote.Uid}: accepted always");
            carryAsking = string.Empty;
        }
        ImGui.SameLine();
        if(ImGui.Button("Accept Once", new Vector2(width, 0))) {
            carryOnce.Add(carryAsking);
            Log.Warning($"[carry] {remote.Uid}: accepted");
            carryAsking = string.Empty;
        }
        ImGui.SameLine();
        if(ImGui.Button("Deny", new Vector2(width, 0))) {
            carryDenied[carryAsking] = DateTime.UtcNow.AddSeconds(20);
            Log.Warning($"[carry] {remote.Uid}: denied");
            carryAsking = string.Empty;
        }
        ImGui.End();
    }

    // ---------------------------------------------------------------- sync

    private string CarryState() {
        var text = new StringBuilder();
        var first = true;
        foreach(var c in carries) {
            if(c.To.Length == 0) continue;
            text.Append(first ? ",\"cys\":[[\"" : ",[\"").Append(c.To).Append("\",").Append(c.Kind).Append(',').Append(c.Slot);
            // (where the holding hands go: found on the skin here, so nobody else has to - near/tall, then each spot's place and facing)
            if(c.Fit is { } fit && fit.Kind == c.Kind) {
                text.Append(",[").Append(fit.Near ? 1 : 0);
                for(var spot = 0; spot < 4; spot++) {
                    static string N(float v) => MathF.Round(v, 4).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    text.Append(',').Append(N(fit.At[spot].X)).Append(',').Append(N(fit.At[spot].Y)).Append(',').Append(N(fit.At[spot].Z))
                        .Append(',').Append(N(fit.Out[spot].X)).Append(',').Append(N(fit.Out[spot].Y)).Append(',').Append(N(fit.Out[spot].Z));
                }
                text.Append(',').Append(N2(fit.Nudge.X)).Append(',').Append(N2(fit.Nudge.Y)).Append(',').Append(N2(fit.Nudge.Z));
                text.Append(']');
                static string N2(float v) => MathF.Round(v, 3).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            text.Append(']');
            first = false;
        }
        if(!first) text.Append(']');
        var mine = MyIdent();
        var now = DateTime.UtcNow;
        List<string>? yes = null, no = null;
        foreach(var remote in remotes.Values) {
            if(remote.Owner == 0 || !remote.Carry.Has(mine) || IdentOf(remote.Owner) is not { Length: > 0 } ident) continue;
            if(CarryAccepted(remote.Uid) && CarryOf(remote.Owner) == null) (yes ??= new()).Add(ident);
            else if(carryDenied.TryGetValue(remote.Uid, out var until) && until > now) (no ??= new()).Add(ident);
        }
        if(yes != null) text.Append(",\"cyk\":[").Append(string.Join(',', yes.Select(i => $"\"{i}\""))).Append(']');
        if(no != null) text.Append(",\"cyn\":[").Append(string.Join(',', no.Select(i => $"\"{i}\""))).Append(']');
        return text.ToString();
    }

    private void ReceiveCarry(RemotePlayer remote, JsonElement d) {
        var side = remote.Carry;
        side.Carries.Clear();
        side.Accepts.Clear();
        side.Denies.Clear();
        if(d.TryGetProperty("cys", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach(var cy in list.EnumerateArray()) {
                if(side.Carries.Count >= CarryMost) break;
                if(cy.ValueKind == JsonValueKind.Array && cy.GetArrayLength() is 3 or 4 && cy[0].ValueKind == JsonValueKind.String &&
                   cy[1].ValueKind == JsonValueKind.Number && cy[1].TryGetInt32(out var kind) && kind >= 0 && kind < CarryData.Poses.Length &&
                   cy[2].ValueKind == JsonValueKind.Number && cy[2].TryGetInt32(out var slot) && cy[0].GetString() is { Length: > 0 and <= 96 } to && !side.Has(to)) {
                    CarryFit? fit = null;
                    if(cy.GetArrayLength() == 4 && cy[3].ValueKind == JsonValueKind.Array && cy[3].GetArrayLength() is 25 or 28) {
                        var ok = true;
                        var numbers = cy[3].GetArrayLength();
                        Span<float> n = stackalloc float[28];
                        for(var i = 0; i < numbers; i++) {
                            if(cy[3][i].ValueKind != JsonValueKind.Number || !cy[3][i].TryGetSingle(out n[i]) || !float.IsFinite(n[i]) || MathF.Abs(n[i]) > 2f) { ok = false; break; }
                        }
                        if(ok) {
                            fit = new CarryFit { Kind = kind, Near = n[0] > 0.5f, Snapped = true };
                            if(numbers == 28) fit.Nudge = Vector3.Clamp(new Vector3(n[25], n[26], n[27]), new Vector3(-0.5f), new Vector3(0.5f));
                            for(var spot = 0; spot < 4; spot++) {
                                fit.Joint[spot] = CarryNominal(kind, spot, fit.Near, fit.Near ? 0f : 1f).Joint;
                                fit.At[spot] = new Vector3(n[1 + spot * 6], n[2 + spot * 6], n[3 + spot * 6]);
                                fit.Out[spot] = SafeNormal(new Vector3(n[4 + spot * 6], n[5 + spot * 6], n[6 + spot * 6]), Vector3.UnitZ);
                            }
                        }
                    }
                    side.Carries.Add((to, kind, Math.Clamp(slot, 0, CarryMost - 1), fit));
                }
            }
        static void Idents(JsonElement d, string name, HashSet<string> into) {
            if(!d.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array) return;
            foreach(var one in list.EnumerateArray())
                if(one.ValueKind == JsonValueKind.String && one.GetString() is { Length: > 0 and <= 96 } ident && into.Count < 8) into.Add(ident);
        }
        Idents(d, "cyk", side.Accepts);
        Idents(d, "cyn", side.Denies);
    }

    // ---------------------------------------------------------------- the poses (the render hook)

    private sealed class CarrySkeleton {
        public int Count, Hara = -1, Kosi = -1, Chest = -1;
        public readonly Dictionary<string, int> Named = new();
        public readonly (int Bone, int Tip)[][] Dangle = new (int Bone, int Tip)[CarryDangles.Length][];   // (per way of carrying: the bones that dangle, and what each one's end is)
        public readonly int[][] DangleSlot = new int[CarryDangles.Length][];
        public readonly bool[]?[] PhoneKeep = new bool[]?[2];   // (left, right: that arm, and the neck and head - what a phone in that hand poses)
        public readonly bool[]?[] Arm = new bool[]?[2];   // (left, right: the bones of that arm)
        public bool[]? FreeLeftArm, FreeRightArm;   // (the carrier's arm that holds nothing, under the arm)
        public readonly bool[][] Free = new bool[CarryDangles.Length][];   // (per way of carrying: the carried one's bones left to the game)
        public int[] Data = Array.Empty<int>(), Finger = Array.Empty<int>(), Hand = Array.Empty<int>();
        public byte[] Side = Array.Empty<byte>();
        public bool[] Rest = Array.Empty<bool>(), Upper = Array.Empty<bool>(), Head = Array.Empty<bool>(), Spine = Array.Empty<bool>(), Chain = Array.Empty<bool>();
    }

    private readonly Dictionary<nint, CarrySkeleton> carrySkeletons = new();

    private unsafe CarrySkeleton CarrySkeletonOf(hkaPose* pose, int count) {
        var key = (nint)pose->Skeleton;
        if(carrySkeletons.TryGetValue(key, out var known) && known.Count == count) return known;
        if(carrySkeletons.Count > 32) carrySkeletons.Clear();
        var made = new CarrySkeleton { Count = count, Data = new int[count], Finger = new int[count], Hand = new int[count], Side = new byte[count],
            Rest = new bool[count], Upper = new bool[count], Head = new bool[count], Spine = new bool[count], Chain = new bool[count] };
        var bones = pose->Skeleton->Bones;
        var parents = pose->Skeleton->ParentIndices;
        var wrists = new[] { -1, -1 };
        for(var i = 0; i < count; i++) {
            var name = bones[i].Name.String ?? string.Empty;
            int parent = parents[i];
            made.Named[name] = i;
            made.Data[i] = Array.IndexOf(CarryData.Bones, name);
            made.Side[i] = name.EndsWith("_l", StringComparison.Ordinal) ? (byte)0 : name.EndsWith("_r", StringComparison.Ordinal) ? (byte)1 : (byte)255;
            made.Finger[i] = made.Side[i] != 255 ? Array.IndexOf(CarryData.Fingers, name[..^2]) : -1;
            if(name == "j_te_l") wrists[0] = i;
            if(name == "j_te_r") wrists[1] = i;
            if(name == "n_hara") made.Hara = i;
            if(name == "j_kosi") made.Kosi = i;
            foreach(var rest in FightRestBones) if(name.StartsWith(rest, StringComparison.Ordinal)) made.Rest[i] = true;
            made.Upper[i] = name == "j_sebo_a" || (parent >= 0 && parent < i && made.Upper[parent]);
            made.Head[i] = name is "j_kubi" or "j_kao";
            made.Spine[i] = name is "j_sebo_a" or "j_sebo_b" or "j_sebo_c";
            made.Chain[i] = made.Spine[i] || name is "n_hara" or "j_kosi";
            if(name == "j_sebo_c") made.Chest = i;
        }
        for(var i = 0; i < count; i++) made.Hand[i] = made.Finger[i] >= 0 ? wrists[made.Side[i]] : -1;
        return carrySkeletons[key] = made;
    }

    private sealed class CarryScratch {
        public hkQsTransformf[] Starts = Array.Empty<hkQsTransformf>();
        public Quaternion[] Rest = Array.Empty<Quaternion>(), StartTurn = Array.Empty<Quaternion>(), StartDelta = Array.Empty<Quaternion>(),
            NewDelta = Array.Empty<Quaternion>(), NewTurn = Array.Empty<Quaternion>(), PureDelta = Array.Empty<Quaternion>();
        public Vector3[] NewAt = Array.Empty<Vector3>(), PureAt = Array.Empty<Vector3>();
        public bool PureOk;   // (the carrier: hips and spine as the pose alone has them - what the carried one's place was measured against)
        public readonly Dictionary<int, hkQsTransformf> Before = new();
        public readonly HashSet<int> Touched = new();
        public hkQsTransformf[] Was = Array.Empty<hkQsTransformf>();   // (each bone as it was found - before it was put back to what the game had)
        public bool[]? Kept;       // (the arm with the phone in its hand: left as it is, riding along)
        public int KeptHand = -1;

        public void Ensure(int count) {
            if(Starts.Length >= count) return;
            Starts = new hkQsTransformf[count]; Was = new hkQsTransformf[count];
            Rest = new Quaternion[count]; StartTurn = new Quaternion[count]; StartDelta = new Quaternion[count];
            NewDelta = new Quaternion[count]; NewTurn = new Quaternion[count]; PureDelta = new Quaternion[count];
            NewAt = new Vector3[count]; PureAt = new Vector3[count];
        }
    }

    private readonly CarryScratch carryScratchCarrier = new(), carryScratchCarried = new();

    // ---- what dangles
    /// <summary>A bone that hangs loose: what its end is, how hard it's pulled back to the pose (higher: stiffer), how
    /// fast its swinging dies down, how far it may swing off the pose (degrees).</summary>
    private readonly record struct DangleSpec(string Bone, string Tip, float Stiff, float Damp, float Most, float Fall = 0f, bool Kept = false);   // (Fall: pulled straight down this hard, whatever the pose - Kept: kept out of both bodies)

    private static DangleSpec[] Both(string bone, string tip, float stiff, float damp, float most) =>
        new[] { new DangleSpec(bone + "_l", tip + "_l", stiff, damp, most), new DangleSpec(bone + "_r", tip + "_r", stiff, damp, most) };

    private static DangleSpec[] Join(params DangleSpec[][] sets) => sets.SelectMany(s => s).ToArray();

    private static readonly DangleSpec[] DangleHead = { new("j_kubi", "j_kao", 70f, 5f, 18f) };

    // the carried one's tail: the animation has it standing off the hips whichever way up they are - here it just
    // hangs (barely held to the pose, pulled down), each link kept out of the carrier and of their own body
    private static readonly DangleSpec[] DangleTail = {
        new("n_sippo_a", "n_sippo_b", 10f, 3.5f, 120f, 9f, true), new("n_sippo_b", "n_sippo_c", 7f, 3f, 110f, 9f, true),
        new("n_sippo_c", "n_sippo_d", 6f, 3f, 100f, 9f, true), new("n_sippo_d", "n_sippo_e", 6f, 3f, 100f, 9f, true),
    };

    // (in CarryData's order)
    private static readonly DangleSpec[][] CarryDangles = {
        // bridal: the lower legs hang over the arm (the head rests on the carrier's arm: still)
        Join(Both("j_asi_b", "j_asi_d", 85f, 5.5f, 14f), DangleTail),   // (stiff, and never far: they flopped about)
        // piggyback: the lower legs swing from the held thighs
        Join(Both("j_asi_b", "j_asi_d", 45f, 3f, 30f), DangleTail),
        // lifted in front: legs wrapped round - they barely give
        Join(Both("j_asi_b", "j_asi_d", 140f, 8f, 10f), DangleTail),
        // over the shoulder: arms and head hang down the back, the lower legs kick a little in front
        Join(Both("j_ude_a", "j_ude_b", 26f, 2.2f, 45f), Both("j_ude_b", "j_te", 34f, 2.6f, 40f), DangleHead, Both("j_asi_b", "j_asi_d", 70f, 4.5f, 18f), DangleTail),
        // under the arm: everything off the middle hangs - arms, head, the legs from the hips
        Join(Both("j_ude_a", "j_ude_b", 26f, 2.2f, 45f), Both("j_ude_b", "j_te", 34f, 2.6f, 40f), DangleHead, Both("j_asi_a", "j_asi_b", 55f, 3.5f, 22f), Both("j_asi_b", "j_asi_d", 34f, 2.5f, 35f), DangleTail),
        // by the legs, down the back: the whole body hangs from the knees - the back sways, arms and head hang
        Join(new[] { new DangleSpec("j_sebo_a", "j_kubi", 48f, 3.2f, 14f) }, Both("j_ude_a", "j_ude_b", 26f, 2.2f, 45f), Both("j_ude_b", "j_te", 34f, 2.6f, 40f), DangleHead, DangleTail),
        // dragged: flat on the ground - the legs trail a little wide of the pull as it turns, the head bobs
        Join(Both("j_asi_a", "j_asi_b", 42f, 4f, 12f), Both("j_asi_b", "j_asi_d", 36f, 3.5f, 14f), new[] { new DangleSpec("j_kubi", "j_kao", 90f, 6f, 12f) }, DangleTail),
        // on the shoulders: the legs are held against the chest - only the tail hangs
        DangleTail,
        // under the left arm: as under the right
        Join(Both("j_ude_a", "j_ude_b", 26f, 2.2f, 45f), Both("j_ude_b", "j_te", 34f, 2.6f, 40f), DangleHead, Both("j_asi_a", "j_asi_b", 55f, 3.5f, 22f), Both("j_asi_b", "j_asi_d", 34f, 2.5f, 35f), DangleTail),
    };

    // What of the carried one's body each way of carrying leaves to the game (bone names starting so): the head where
    // it should still turn to look at a target; sat on the shoulders, the neck, arms and hands too.
    private static readonly string[] FreeHead = { "j_kao" };
    private static readonly string[][] CarryFree = {
        FreeHead, FreeHead, FreeHead, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
        new[] { "j_kao", "j_kubi", "j_sako_", "j_ude_", "j_te_", "n_hkata_", "n_hhiji_", "n_hte_" },
        Array.Empty<string>(),
    };

    /// <summary>Which bones this way of carrying leaves alone on the carried one (by bone).</summary>
    private unsafe bool[] CarryFreeOf(hkaPose* pose, CarrySkeleton info, int kind, int count) {
        if(kind < 0 || kind >= info.Free.Length || kind >= CarryFree.Length) return Array.Empty<bool>();
        var free = info.Free[kind];
        if(free != null && free.Length == count) return free;
        free = new bool[count];
        var bones = pose->Skeleton->Bones;
        for(var i = 0; i < count; i++) {
            var name = bones[i].Name.String ?? string.Empty;
            foreach(var start in CarryFree[kind]) if(name.StartsWith(start, StringComparison.Ordinal)) free[i] = true;
        }
        return info.Free[kind] = free;
    }

    private static readonly string[] LeftArm = { "j_sako_l", "j_ude_a_l", "j_ude_b_l", "j_te_l", "n_hkata_l", "n_hhiji_l", "n_hte_l" };

    /// <summary>The carrier's bones a way of carrying leaves to the game: under the arm, the left arm - it holds nothing.</summary>
    private unsafe bool[]? CarryCarrierFreeOf(hkaPose* pose, CarrySkeleton info, int kind, int count) {
        if(kind != CarryData.UnderArm && kind != CarryData.UnderArmLeft) return null;
        var right = kind == CarryData.UnderArmLeft;   // (held under the left: the right arm's the free one)
        var free = right ? info.FreeRightArm : info.FreeLeftArm;
        if(free != null && free.Length == count) return free;
        free = new bool[count];
        var bones = pose->Skeleton->Bones;
        for(var i = 0; i < count; i++) {
            var name = bones[i].Name.String ?? string.Empty;
            foreach(var start in LeftArm) if(name.StartsWith(right ? start[..^1] + "r" : start, StringComparison.Ordinal)) free[i] = true;
        }
        return right ? info.FreeRightArm = free : info.FreeLeftArm = free;
    }

    private struct Dangle { public Vector3 At, Speed, Goal; public bool On; }

    private sealed class DangleRun {
        public int Kind = -1;
        public double Seen;
        public Dangle[] Parts = Array.Empty<Dangle>();
        // (this frame)
        public (int Bone, int Tip)[] Bones = Array.Empty<(int, int)>();
        public int[] Slot = Array.Empty<int>();
        public Vector3 RootAt, RootScale;
        public readonly (Vector3 From, Vector3 To, float Wide)[] Bodies = new (Vector3, Vector3, float)[4];   // (what's kept out of: body parts as rods this wide, world)
        public int BodyCount;
        public float Floor = float.NaN;
        public Quaternion RootTurn = Quaternion.Identity;
        public float Dt;
    }

    private readonly Dictionary<nint, DangleRun> carryDangles = new();

    /// <summary>What dangles on this carried one, this way of being carried - ready for this frame.</summary>
    private DangleRun? CarryDangleFor(nint actor, CarrySkeleton info, int kind, int count, Vector3 rootAt, Quaternion rootTurn, Vector3 rootScale) {
        if(kind < 0 || kind >= CarryDangles.Length || CarryDangles[kind].Length == 0) return null;
        var specs = CarryDangles[kind];
        var bones = info.Dangle[kind];
        var slot = info.DangleSlot[kind];
        if(bones == null || slot == null || slot.Length != count) {
            bones = new (int Bone, int Tip)[specs.Length];
            slot = new int[count];
            Array.Fill(slot, -1);
            for(var j = 0; j < specs.Length; j++) {
                var bone = info.Named.TryGetValue(specs[j].Bone, out var b) ? b : -1;
                var tip = info.Named.TryGetValue(specs[j].Tip, out var e) ? e : -1;
                bones[j] = (bone, tip);
                if(bone >= 0 && bone < count && tip >= 0 && tip < count) slot[bone] = j;
            }
            info.Dangle[kind] = bones;
            info.DangleSlot[kind] = slot;
        }
        var now = clock.Elapsed.TotalSeconds;
        if(!carryDangles.TryGetValue(actor, out var run)) {
            if(carryDangles.Count > 16) carryDangles.Clear();
            carryDangles[actor] = run = new DangleRun();
        }
        // (another way of being carried, or not carried a moment: everything hangs still to begin with)
        if(run.Kind != kind || run.Parts.Length != specs.Length || now - run.Seen > 0.5) { run.Kind = kind; run.Parts = new Dangle[specs.Length]; }
        run.Seen = now;
        run.Bones = bones;
        run.Slot = slot;
        run.RootAt = rootAt; run.RootTurn = rootTurn; run.RootScale = rootScale;
        run.Dt = Math.Clamp(lastDt, 0.001f, 0.05f);
        return run;
    }

    /// <summary>One loose part, a frame on: a weight on a spring toward where the pose has its end (world), kept its own
    /// length from what it hangs on. Where that weight is now.</summary>
    private static Vector3 DangleStep(ref Dangle part, in DangleSpec spec, Vector3 pivot, Vector3 goal, float length, float dt, DangleRun run) {
        if(!part.On || Vector3.Distance(part.At, goal) > length * 2.5f + 0.3f || !float.IsFinite(part.At.X) || !float.IsFinite(part.Speed.X)) {
            part = new Dangle { At = goal, Goal = goal, On = true };
            return goal;
        }
        // (how the pose's own spot moves: only what it does differently from that swings it - walking steadily, nothing trails)
        var goalSpeed = (goal - part.Goal) / dt;
        if(goalSpeed.Length() > 25f) goalSpeed = Vector3.Zero;
        part.Goal = goal;
        const int steps = 2;
        var h = dt / steps;
        for(var n = 0; n < steps; n++) {
            var pull = (goal - part.At) * spec.Stiff - (part.Speed - goalSpeed) * spec.Damp;
            pull.Y -= spec.Fall;
            part.Speed += pull * h;
            part.At += part.Speed * h;
            if(spec.Kept) {
                // (out of the bodies: to the nearest spot on each one's surface - and not through the floor)
                for(var b = 0; b < run.BodyCount; b++) {
                    var (from, to, wide) = run.Bodies[b];
                    var along = to - from;
                    var u = along.LengthSquared() > 1e-8f ? Math.Clamp(Vector3.Dot(part.At - from, along) / along.LengthSquared(), 0f, 1f) : 0f;
                    var off = part.At - (from + along * u);
                    var gap = off.Length();
                    if(gap < wide && gap > 1e-5f) {
                        var outward = off / gap;
                        part.At += outward * (wide - gap);
                        var into = Vector3.Dot(part.Speed, outward);
                        if(into < 0) part.Speed -= outward * into;
                    }
                }
                if(float.IsFinite(run.Floor) && part.At.Y < run.Floor) { part.At.Y = run.Floor; if(part.Speed.Y < 0) part.Speed.Y = 0; }
            }
            var arm = part.At - pivot;
            var far = arm.Length();
            if(far > 1e-4f) part.At = pivot + arm / far * length;
        }
        return part.At;
    }

    /// <summary>Every frame (render): the carriers and the carried, posed.</summary>
    private double carryLoggedAt;
    private readonly HashSet<nint> carryPosed = new();   // (posed as carried already this frame: posed again - as a carrier - on top of that)
    private readonly HashSet<nint> carryCarriers = new();   // (posed as a carrier already this frame: their arms hold the first one they carry)

    private readonly Dictionary<nint, int> carryFirstKinds = new();   // (how each carrier carries the first one - the one their pose is for)
    private readonly HashSet<nint> carryBothArms = new();             // (one under each arm: the second arm's taken too)

    /// <summary>One arm of a body, shoulder to fingertips (by bone).</summary>
    private unsafe bool[] CarryArmOf(hkaPose* pose, CarrySkeleton info, int side, int count) {
        var arm = info.Arm[side];
        if(arm != null && arm.Length == count) return arm;
        arm = new bool[count];
        var bones = pose->Skeleton->Bones;
        var parents = pose->Skeleton->ParentIndices;
        var root = "j_sako_" + SideName[side];
        for(var i = 0; i < count; i++) {
            int parent = parents[i];
            arm[i] = (bones[i].Name.String ?? string.Empty) == root || (parent >= 0 && parent < i && arm[parent]);
        }
        return info.Arm[side] = arm;
    }

    /// <summary>Which hand of theirs has a phone in it just now (the phone's got that arm): 0, 1 - or -1.</summary>
    private int CarryPhoneSide(nint actor) => phoneWeight.TryGetValue(actor, out var w) && w > 0 ? PhoneSideOf(actor) : -1;

    /// <summary>The phone in a hand that carrying has just moved: taken along with that hand.</summary>
    private unsafe void CarryPhoneAlong(nint actor, hkaPose* pose, CarryScratch s, Vector3 rootAt, Quaternion rootTurn, Vector3 rootScale) {
        if(s.KeptHand < 0 || !phonePlaced.TryGetValue(actor, out var placed) || !Read(pose, s.KeptHand, out var nowAt, out var nowTurn)) return;
        var was = s.Was[s.KeptHand];
        var wasTurn = Quaternion.Normalize(new Quaternion(was.Rotation.X, was.Rotation.Y, was.Rotation.Z, was.Rotation.W));
        var wasWorld = rootAt + Vector3.Transform(ToVector(was.Translation) * rootScale, rootTurn);
        var nowWorld = rootAt + Vector3.Transform(nowAt * rootScale, rootTurn);
        var turned = Quaternion.Normalize(rootTurn * nowTurn * Quaternion.Inverse(wasTurn) * Quaternion.Inverse(rootTurn));
        var at = nowWorld + Vector3.Transform(placed.At - wasWorld, turned);
        if(!float.IsFinite(at.X) || !float.IsFinite(at.Y) || !float.IsFinite(at.Z) || !float.IsFinite(turned.W)) return;
        PlacePhone(placed.Phone, actor, at, Quaternion.Normalize(turned * placed.Turn));
    }

    private unsafe void ApplyCarry() {
        var pairs = carryNow;
        carryPosed.Clear();
        carryCarriers.Clear();
        carryFirstKinds.Clear();
        carryBothArms.Clear();
        foreach(var c in pairs) {
            if(c.Weight <= 0.001f || c.Kind < 0 || c.Kind >= CarryData.Poses.Length || c.Carrier == c.Carried) continue;
            if(!Root(c.Carrier, out var kAt, out var kTurn, out var kScale) || !Root(c.Carried, out var cAt, out var cTurn, out var cScale)) continue;
            if(Vector3.Distance(kAt, cAt) > 15f) continue;   // (never drawn stretched far off their own spot)
            var same = CarryData.Poses[c.Kind][0];
            var tall = CarryData.Poses[c.Kind][1];
            var t = c.T;
            Vector3 hipsWorld;
            Quaternion turnWorld;
            // (the carrier's body, for what's kept out of it: trunk and head, hips and thighs - rods, world)
            Vector3 trunkFrom = default, trunkTo = default, seatTo = default;
            var trunk = false;
            // (the carrier's palms as posed, world - where the carried one's held spots go; not for one carried on top of another)
            Vector3 palmLeft = default, palmRight = default;
            bool hasLeft = false, hasRight = false;
            // (where the holding hands go, found on the skin by the one who carries - if this way of carrying has it so)
            var fit = c.Fit != null && c.Fit.Kind == c.Kind && CarryData.ByGrab[c.Kind] ? c.Fit : null;
            var k = carryScratchCarrier;
            hkaPose* kPose = null;
            Body kBody = null!;
            CarrySkeleton kInfo = null!;
            var kCount = 0;
            bool kMore = false, kPosed = false, kArm = false, kFirst = false;
            // (sat on the shoulders: the carrier's neck and the pose's spot for the hips, as the pose alone has them)
            var astride = false;
            Vector3 astrideNeck = default, astrideHips = default;
            var astrideChest = -1;
            if(c.Drag) {
                // (dragged: the carrier strides on as animated - the carried one lies where they've been pulled to)
                hipsWorld = c.DragAt;
                turnWorld = c.DragTurn;
            } else {
                var again = carryPosed.Contains(c.Carrier);
                // (carrying more than one: their arms and lean are the first one's - for the rest, only where their chest is)
                var more = !carryCarriers.Add(c.Carrier);
                if(!more) carryFirstKinds[c.Carrier] = c.Kind;
                // (someone under one arm already, and this one goes under the other: that arm - free till now - holds them)
                var otherArm = more && carryFirstKinds.TryGetValue(c.Carrier, out var firstKind) &&
                    ((firstKind == CarryData.UnderArm && c.Kind == CarryData.UnderArmLeft) || (firstKind == CarryData.UnderArmLeft && c.Kind == CarryData.UnderArm)) && carryBothArms.Add(c.Carrier);
                var kPhone = CarryPhoneSide(c.Carrier);
                if(otherArm && kPhone == (c.Kind == CarryData.UnderArmLeft ? 0 : 1)) otherArm = false;   // (that arm's got the phone)
                if(!CarryPrepare(c.Carrier, k, out kPose, out kBody, out kCount, out kInfo, again || more, kPhone)) continue;
                kFirst = !again && !more;
                if(kInfo.Hara < 0 || kInfo.Kosi < 0) continue;
                CarryApply(kPose, k, kInfo, kCount, true, same, tall, t, c.Weight, default, Quaternion.Identity, null, more, CarryCarrierFreeOf(kPose, kInfo, c.Kind, kCount),
                    otherArm ? CarryArmOf(kPose, kInfo, c.Kind == CarryData.UnderArmLeft ? 0 : 1, kCount) : null);
                if(!more) CarryFinish(c.Carrier, kPose, kBody, k, kCount, again);
                else if(otherArm) CarryFinish(c.Carrier, kPose, kBody, k, kCount, true);
                kMore = more;
                kArm = otherArm;
                kPosed = true;
                // the carried one's hips: as the pose has them against the carrier's chest - where that is now, turned as it is now
                var hipsPose = ToVector(k.Starts[kInfo.Hara].Translation) + Vector3.Lerp(same.Hips, tall.Hips, t) * c.Size;
                var turnPose = Quaternion.Slerp(same.HipsTurn, tall.HipsTurn, t);
                Vector3 hipsModel;
                Quaternion turnModel;
                var chest = kInfo.Chest;
                if(chest >= 0 && k.PureOk) {
                    var back = Quaternion.Inverse(k.PureDelta[chest]);
                    hipsModel = k.NewAt[chest] + Vector3.Transform(Vector3.Transform(hipsPose - k.PureAt[chest], back), k.NewDelta[chest]);
                    turnModel = k.NewDelta[chest] * back * turnPose;
                } else {
                    // (no chest to go by: against the hips, turned as they sway)
                    var sway = k.StartDelta[kInfo.Kosi];
                    hipsModel = ToVector(k.Starts[kInfo.Hara].Translation) + Vector3.Transform(hipsPose - ToVector(k.Starts[kInfo.Hara].Translation), sway);
                    turnModel = sway * turnPose;
                }
                hipsWorld = kAt + Vector3.Transform(hipsModel * kScale, kTurn);
                turnWorld = kTurn * turnModel;
                if(c.Kind == CarryData.Astride && chest >= 0 && k.PureOk && kInfo.Named.TryGetValue("j_kubi", out var kNeck) && kNeck < kCount && kPose->Skeleton->ParentIndices[kNeck] == chest) {
                    var along = Vector3.Transform(ToVector(k.Starts[kNeck].Translation) - ToVector(k.Starts[chest].Translation), Quaternion.Inverse(k.StartTurn[chest]));
                    astrideNeck = k.PureAt[chest] + Vector3.Transform(along, Quaternion.Normalize(k.PureDelta[chest] * k.Rest[chest]));
                    astrideHips = hipsPose;
                    astrideChest = chest;
                    astride = true;
                }
                if(kInfo.Named.TryGetValue("j_kao", out var kHead) && kHead < kCount) {
                    trunk = true;
                    trunkFrom = kAt + Vector3.Transform(k.NewAt[kInfo.Kosi] * kScale, kTurn);
                    trunkTo = kAt + Vector3.Transform(k.NewAt[kHead] * kScale, kTurn);
                    seatTo = kAt + Vector3.Transform((k.NewAt[kInfo.Kosi] - Vector3.UnitY * 0.45f * c.Size) * kScale, kTurn);
                }
                if(!more && CarryData.ByContact[c.Kind]) {   // (kMore, a line up)
                    for(var side = 0; side < 2; side++) {
                        if(!kInfo.Named.TryGetValue("j_te_" + SideName[side], out var wrist) || !kInfo.Named.TryGetValue("j_naka_a_" + SideName[side], out var knuckle) || wrist >= kCount || knuckle >= kCount) continue;
                        // (the palm: 0.6 of the way from the wrist to the middle finger's knuckle)
                        var palm = kAt + Vector3.Transform((k.NewAt[wrist] + (k.NewAt[knuckle] - k.NewAt[wrist]) * 0.6f) * kScale, kTurn);
                        if(side == 0) { palmLeft = palm; hasLeft = true; } else { palmRight = palm; hasRight = true; }
                    }
                }
            }
            var d = carryScratchCarried;
            if(!CarryPrepare(c.Carried, d, out var dPose, out var dBody, out var dCount, out var dInfo, false, CarryPhoneSide(c.Carried)) || dInfo.Hara < 0) continue;
            var toModel = Quaternion.Inverse(cTurn);
            var hipsTurn = Quaternion.Normalize(toModel * turnWorld);
            var dUnit = dPose->Skeleton->ReferencePose[dInfo.Hara].Translation.Y / CarryData.CarriedHipsHigh;   // (their own units per metre of the pose's)
            var dWide = dUnit * cScale.Y;
            // sat on the shoulders: how far behind and above the carrier's neck the hips are is mostly the rider's own
            // build (their seat, their thighs) - only a little of it the carrier's neck: not all grown with the carrier
            if(astride) {
                var kWide = c.Size * kScale.Y;
                var mix = kWide > 0.01f ? Math.Clamp((0.3f * kWide + 0.7f * dWide) / kWide, 0.4f, 1.6f) : 1f;
                var back = Quaternion.Inverse(k.PureDelta[astrideChest]);
                var model = k.NewAt[astrideChest] + Vector3.Transform(Vector3.Transform(astrideNeck + (astrideHips - astrideNeck) * mix - k.PureAt[astrideChest], back), k.NewDelta[astrideChest]);
                if(float.IsFinite(model.X) && float.IsFinite(model.Y) && float.IsFinite(model.Z)) hipsWorld = kAt + Vector3.Transform(model * kScale, kTurn);
            }
            // by where they're held: put so the spots the carrier's hands hold are on those hands - the carrier's part
            // of the way there is the carrier's own body, theirs is their own (whatever the two sizes)
            if((hasLeft || hasRight) && same.HoldJoint.Length >= 2 && same.HoldAt.Length >= 2 && tall.HoldAt.Length >= 2) {
                var sum = Vector3.Zero;
                var held = 0;
                for(var side = 0; side < 2; side++) {
                    // (the spot held: found on their skin if it was, the palm just off it - else the pose's own)
                    var holdJoint = fit != null ? fit.Joint[side] : same.HoldJoint[side];
                    var holdAt = fit != null ? fit.At[side] + fit.Out[side] * (CarryPalmDeep * dUnit) : Vector3.Lerp(same.HoldAt[side], tall.HoldAt[side], t) * dUnit;
                    if(!(side == 0 ? hasLeft : hasRight) || holdJoint.Length == 0 || !dInfo.Named.TryGetValue(holdJoint, out var joint) || joint >= dCount) continue;
                    if(!CarryPosedJoint(dPose, d, dInfo, joint, same, tall, t, hipsTurn, out var jointFrom, out var jointTurned)) continue;
                    var spot = jointFrom + Vector3.Transform(holdAt, jointTurned);
                    sum += (side == 0 ? palmLeft : palmRight) - Vector3.Transform(spot * cScale, cTurn);
                    held++;
                }
                if(held > 0) {
                    var shift = sum / held - hipsWorld;
                    var most = 0.15f * MathF.Max(dWide, 0.3f);   // (never thrown far off the pose's own spot by a hand that's somewhere odd)
                    carrySeatMoved = shift.Length();
                    if(shift.Length() > most) shift *= most / shift.Length();
                    if(float.IsFinite(shift.X) && float.IsFinite(shift.Y) && float.IsFinite(shift.Z)) hipsWorld += shift;
                }
            }
            // (their trunk as it'll lie: from the hips to the neck)
            var neckWorld = hipsWorld;
            var hasNeck = false;
            if(dInfo.Named.TryGetValue("j_kubi", out var dNeck) && dNeck < dCount) {
                var spine = ToVector(d.Starts[dNeck].Translation) - ToVector(d.Starts[dInfo.Hara].Translation);
                var lies = Vector3.Transform(Vector3.Transform(spine, Quaternion.Inverse(d.StartDelta[dInfo.Hara])), hipsTurn);
                neckWorld = hipsWorld + Vector3.Transform(lies * cScale, cTurn);
                hasNeck = float.IsFinite(neckWorld.X) && float.IsFinite(neckWorld.Y) && float.IsFinite(neckWorld.Z);
            }
            // never sunk into the carrier: the two trunks kept at least so far apart (a little less than they'd just
            // touch at - the poses rest on each other), the carried one moved straight out of the carrier
            if(trunk && hasNeck && CarryData.KeepApart[c.Kind]) {
                CarryNearest(trunkFrom, trunkTo, hipsWorld, neckWorld, out var onCarrier, out var onCarried);
                var apart = onCarried - onCarrier;
                var gap = apart.Length();
                var least = 0.75f * (0.12f * c.Size * kScale.Y + 0.10f * dWide);
                if(gap < least && float.IsFinite(gap)) {
                    var away = gap > 0.01f ? apart / gap : SafeNormal(Horizontal(hipsWorld - trunkFrom), Vector3.Transform(Vector3.UnitZ, kTurn));
                    var push = away * MathF.Min(least - gap, 0.25f * MathF.Max(dWide, 0.3f));
                    hipsWorld += push;
                    neckWorld += push;
                }
            }
            if(!c.Drag && fit != null && fit.Nudge != default) {
                var nudge = Vector3.Transform(fit.Nudge, kTurn);
                hipsWorld += nudge;
                neckWorld += nudge;
            }
            var hipsAt = Vector3.Transform(hipsWorld - cAt, toModel) / cScale;
            if(!float.IsFinite(hipsAt.X) || !float.IsFinite(hipsAt.Y) || !float.IsFinite(hipsAt.Z) || !float.IsFinite(hipsTurn.W)) continue;
            var loose = c.Loose ? CarryDangleFor(c.Carried, dInfo, c.Kind, dCount, cAt, cTurn, cScale) : null;
            if(loose != null) {
                loose.BodyCount = 0;
                loose.Floor = kAt.Y + 0.03f;
                if(trunk) {
                    var wide = 0.165f * c.Size * kScale.Y;
                    loose.Bodies[loose.BodyCount++] = (trunkFrom, trunkTo, wide);
                    loose.Bodies[loose.BodyCount++] = (trunkFrom, seatTo, wide);
                }
                // (their own trunk)
                var own = 0.125f * dWide;
                if(hasNeck && float.IsFinite(own) && own > 0.02f) loose.Bodies[loose.BodyCount++] = (hipsWorld, neckWorld, own);
            }
            CarryApply(dPose, d, dInfo, dCount, false, same, tall, t, c.Weight, hipsAt, hipsTurn, loose, false, CarryFreeOf(dPose, dInfo, c.Kind, dCount));
            if(c.Drag) CarryGrip(c.Carrier, kAt, kTurn, kScale, c.Size, dPose, dBody, d, dInfo, dCount, cAt, cTurn, cScale, same, tall, t, c.Weight);
            // the holding hands, each reaching for its spot on the other's skin (near the camera - further off, the pose's own arms)
            if(fit != null && kPosed && (!kMore || kArm) && !c.Drag && c.Loose) {
                // the carrier's, onto the carried one - as that one lies now
                var toCarrier = Quaternion.Inverse(kTurn);
                var reached = false;
                for(var side = 0; side < 2; side++) {
                    if(fit.Joint[side].Length == 0 || !dInfo.Named.TryGetValue(fit.Joint[side], out var on) || on >= dCount) continue;
                    if(k.Kept != null && CarryPhoneSide(c.Carrier) == side) continue;   // (the phone's in that hand)
                    var skin = d.NewAt[on] + Vector3.Transform(fit.At[side] + fit.Out[side] * (CarryPalmDeep * dUnit), d.NewDelta[on]);
                    var world = cAt + Vector3.Transform(skin * cScale, cTurn);
                    var faces = Vector3.Transform(Vector3.Transform(Vector3.Transform(fit.Out[side], d.NewDelta[on]), cTurn), toCarrier);   // (the skin's facing there, in the carrier's own axes)
                    CarryReach(kPose, kBody, k, kInfo, kCount, side, Vector3.Transform(world - kAt, toCarrier) / kScale, faces, c.Weight, side);
                    reached = true;
                }
                if(reached) CarryFinish(c.Carrier, kPose, kBody, k, kCount, true);
                // the carried one's, onto the carrier - as the carrier is now, arms moved and all
                for(var side = 0; side < 2; side++) {
                    var which = 2 + side;
                    if(fit.Joint[which].Length == 0 || !kInfo.Named.TryGetValue(fit.Joint[which], out var on) || on >= kCount) continue;
                    if(d.Kept != null && CarryPhoneSide(c.Carried) == side) continue;
                    if(!Read(kPose, on, out var onAt, out var onTurn)) continue;
                    var turned = Quaternion.Normalize(onTurn * Quaternion.Inverse(k.Rest[on]));
                    var skin = onAt + Vector3.Transform(fit.At[which] + fit.Out[which] * (CarryRestDeep * c.Size), turned);
                    var world = kAt + Vector3.Transform(skin * kScale, kTurn);
                    var faces = Vector3.Transform(Vector3.Transform(Vector3.Transform(fit.Out[which], turned), kTurn), toModel);
                    // (onto the shoulders, a long way from where the pose has the arms - round the back: let to go all that way)
                    CarryReach(dPose, dBody, d, dInfo, dCount, side, Vector3.Transform(world - cAt, toModel) / cScale, faces, c.Weight, which, CarryReachMost);
                }
            }
            CarryFinish(c.Carried, dPose, dBody, d, dCount);
            carryPosed.Add(c.Carried);
            // (phones up: each taken along with the hand it's in, as that's ended up)
            CarryPhoneAlong(c.Carried, dPose, d, cAt, cTurn, cScale);
            if(kPosed && kFirst) CarryPhoneAlong(c.Carrier, kPose, k, kAt, kTurn, kScale);
        }
    }

    private const float CarryPalmDeep = 0.018f;   // (how far off the skin the middle of a holding palm sits, metres of the pose's)
    private const float CarryRestDeep = 0.03f;    // (...and of the carried one's hands resting on the carrier: a little more room - they sank in)
    private const float CarryReachMost = 4f;    // (of the arm's length: further than this from where the pose has the hand, a spot isn't reached for)
    private readonly float[] carryReachOff = new float[4];   // (for the log: how far each hand's spot was from where the pose had it - 0, 1 the carrier's, 2, 3 the carried one's)
    private float carrySeatMoved;

    /// <summary>One arm of a body just posed, reaching for a spot on skin (that body's own model axes): bent and swung
    /// till the palm's middle is there, the hand turned so the palm lies on the skin (facing against the skin's own
    /// facing), and the palm put back on the spot. A hand only ever has a little way to go from where the pose has it -
    /// the body's been seated on the hands already: a spot a long way off is a wrong one, and that hand stays as it is.</summary>
    private unsafe void CarryReach(hkaPose* pose, Body body, CarryScratch s, CarrySkeleton info, int count, int side, Vector3 palmTo, Vector3 skinOut, float w, int slot = -1, float most = CarryReachMost) {
        var n = SideName[side];
        if(!info.Named.TryGetValue("j_ude_a_" + n, out var upper) || !info.Named.TryGetValue("j_ude_b_" + n, out var fore) || !info.Named.TryGetValue("j_te_" + n, out var hand)) return;
        if(upper >= count || fore >= count || hand >= count) return;
        if(!Read(pose, upper, out var shoulder, out _) || !Read(pose, fore, out var elbow, out _) || !Read(pose, hand, out var wrist, out _)) return;
        if(!PalmNormal(body, pose, side, out _, out _, out var palmNow)) return;
        var off = palmTo - palmNow;
        if(slot >= 0 && slot < carryReachOff.Length) carryReachOff[slot] = off.Length();
        var arm = Vector3.Distance(shoulder, elbow) + Vector3.Distance(elbow, wrist);
        if(!float.IsFinite(off.X) || !float.IsFinite(off.Y) || !float.IsFinite(off.Z) || arm < 0.05f || off.Length() > most * arm) return;
        w = Math.Clamp(w, 0f, 1f);
        var goal = palmNow + off * w;
        CarryReachOnce(pose, body, s, upper, fore, hand, side, goal);
        // the palm turned onto the skin - never round by more than 75 degrees (a facing that far out is a wrong one)
        if(skinOut.LengthSquared() > 0.25f && PalmNormal(body, pose, side, out var facing, out _, out _) && Read(pose, hand, out var wristNow, out _)) {
            var onto = -Vector3.Normalize(skinOut);
            var angle = MathF.Acos(Math.Clamp(Vector3.Dot(facing, onto), -1f, 1f));
            const float mostTurn = 75f * MathF.PI / 180;
            if(angle > 0.02f && float.IsFinite(angle)) {
                var turn = Quaternion.Slerp(Quaternion.Identity, FromTo(facing, onto), w * MathF.Min(1f, mostTurn / angle));
                if(float.IsFinite(turn.W) && float.IsFinite(turn.X)) {
                    RotateSubtree(body, pose, hand, wristNow, turn, s.Touched);
                    CarryReachOnce(pose, body, s, upper, fore, hand, side, goal);   // (...which took the palm's middle off its spot: back onto it)
                }
            }
        }
    }

    /// <summary>The arm as it is now, bent at the elbow and swung from the shoulder so the palm's middle is at a spot.</summary>
    private unsafe void CarryReachOnce(hkaPose* pose, Body body, CarryScratch s, int upper, int fore, int hand, int side, Vector3 palmTo) {
        if(!Read(pose, upper, out var shoulder, out _) || !Read(pose, fore, out var elbow, out _) || !Read(pose, hand, out var wrist, out _)) return;
        if(!PalmNormal(body, pose, side, out _, out _, out var palmNow)) return;
        var goal = wrist + (palmTo - palmNow);   // (the wrist goes where that puts the palm)
        float upperLong = Vector3.Distance(shoulder, elbow), foreLong = Vector3.Distance(elbow, wrist);
        if(upperLong < 0.02f || foreLong < 0.02f || !float.IsFinite(goal.X) || !float.IsFinite(goal.Y) || !float.IsFinite(goal.Z)) return;
        // (a spot out of the arm's reach: the arm straight out at it, as far as it goes)
        var far = Math.Clamp(Vector3.Distance(shoulder, goal), MathF.Abs(upperLong - foreLong) + 0.01f, (upperLong + foreLong) * 0.995f);
        var bendTo = MathF.Acos(Math.Clamp((upperLong * upperLong + foreLong * foreLong - far * far) / (2 * upperLong * foreLong), -1f, 1f));
        Vector3 toShoulder = shoulder - elbow, toWrist = wrist - elbow;
        var bendNow = MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(toShoulder), Vector3.Normalize(toWrist)), -1f, 1f));
        var hinge = Vector3.Cross(toShoulder, toWrist);
        if(hinge.LengthSquared() > 1e-10f && float.IsFinite(bendTo) && float.IsFinite(bendNow)) {
            var bend = Quaternion.CreateFromAxisAngle(Vector3.Normalize(hinge), bendTo - bendNow);
            RotateSubtree(body, pose, fore, elbow, bend, s.Touched);
            wrist = elbow + Vector3.Transform(toWrist, bend);
        }
        if((wrist - shoulder).LengthSquared() > 1e-8f && (goal - shoulder).LengthSquared() > 1e-8f) {
            var swing = FromTo(wrist - shoulder, goal - shoulder);
            if(float.IsFinite(swing.W) && float.IsFinite(swing.X)) RotateSubtree(body, pose, upper, shoulder, swing, s.Touched);
        }
    }

    /// <summary>Where one of the carried one's joints will be once posed (from their hips, their own model axes) and how
    /// it'll be turned from its rest - worked out down the few bones from the hips to it, as CarryApply will pose them.</summary>
    private unsafe bool CarryPosedJoint(hkaPose* pose, CarryScratch s, CarrySkeleton info, int joint, CarryData.Pose same, CarryData.Pose tall, float t, Quaternion hipsTurn,
        out Vector3 from, out Quaternion turned) {
        from = default; turned = Quaternion.Identity;
        var parents = pose->Skeleton->ParentIndices;
        Span<int> chain = stackalloc int[16];
        var length = 0;
        for(var i = joint; i != info.Hara; i = parents[i]) {
            if(i < 0 || length >= chain.Length) return false;   // (not under the hips, or too deep)
            chain[length++] = i;
        }
        var delta = hipsTurn;
        var at = Vector3.Zero;
        for(var n = length - 1; n >= 0; n--) {
            var bone = chain[n];
            int parent = parents[bone];
            var was = Quaternion.Normalize(Quaternion.Inverse(s.StartDelta[parent]) * s.StartDelta[bone]);
            var own = info.Data[bone];
            var to = own >= 0 && own < same.Carried.Length && own < tall.Carried.Length && !float.IsNaN(same.Carried[own].W) && !float.IsNaN(tall.Carried[own].W)
                ? Quaternion.Slerp(same.Carried[own], tall.Carried[own], t) : info.Rest[bone] ? Quaternion.Identity : was;
            var off = Vector3.Transform(ToVector(s.Starts[bone].Translation) - ToVector(s.Starts[parent].Translation), Quaternion.Inverse(s.StartTurn[parent]));
            at += Vector3.Transform(off, Quaternion.Normalize(delta * s.Rest[parent]));
            delta = Quaternion.Normalize(delta * to);
        }
        from = at;
        turned = delta;
        return float.IsFinite(at.X) && float.IsFinite(at.Y) && float.IsFinite(at.Z) && float.IsFinite(delta.W);
    }

    /// <summary>The nearest two points of two straight pieces (each from its first point to its second).</summary>
    private static void CarryNearest(Vector3 a0, Vector3 a1, Vector3 b0, Vector3 b1, out Vector3 onA, out Vector3 onB) {
        Vector3 u = a1 - a0, v = b1 - b0, w = a0 - b0;
        float uu = Vector3.Dot(u, u), uv = Vector3.Dot(u, v), vv = Vector3.Dot(v, v), uw = Vector3.Dot(u, w), vw = Vector3.Dot(v, w);
        var den = uu * vv - uv * uv;
        var s = den > 1e-8f ? Math.Clamp((uv * vw - vv * uw) / den, 0f, 1f) : 0f;
        var r = vv > 1e-8f ? Math.Clamp((uv * s + vw) / vv, 0f, 1f) : 0f;
        s = uu > 1e-8f ? Math.Clamp((uv * r - uw) / uu, 0f, 1f) : 0f;
        onA = a0 + u * s;
        onB = b0 + v * r;
    }

    /// <summary>Dragged: the carried one's hands kept on the carrier's leg as it moves - each arm bent and swung (elbow,
    /// then shoulder) till its palm is at its place by the ankle / the calf, as the pose has it against that joint.</summary>
    private unsafe void CarryGrip(nint carrier, Vector3 kAt, Quaternion kTurn, Vector3 kScale, float kSize, hkaPose* pose, Body body, CarryScratch s, CarrySkeleton info, int count,
        Vector3 cAt, Quaternion cTurn, Vector3 cScale, CarryData.Pose same, CarryData.Pose tall, float t, float w) {
        if(same.GripJoint.Length < 2 || same.GripAt.Length < 2 || tall.GripAt.Length < 2) return;
        var kPose = Pose(carrier, out _);
        if(kPose == null || kPose->ModelInSync == 0 || kPose->Skeleton == null) return;
        var kBody = HandBody(carrier);
        var toModel = Quaternion.Inverse(cTurn);
        for(var side = 0; side < 2; side++) {
            var joint = BoneIndex(kBody, kPose, same.GripJoint[side]);
            if(joint < 0 || !Read(kPose, joint, out var jointAt, out var jointTurn)) continue;
            // (that joint's turn from its rest: the axes the palm's place was measured in)
            var turned = Quaternion.Normalize(jointTurn * Quaternion.Inverse(RestTransform(kPose, joint).Turn));
            var palmFrom = Vector3.Lerp(same.GripAt[side], tall.GripAt[side], t) * kSize;
            var palmWorld = kAt + Vector3.Transform((jointAt + Vector3.Transform(palmFrom, turned)) * kScale, kTurn);
            var palmTo = Vector3.Transform(palmWorld - cAt, toModel) / cScale;
            var n = SideName[side];
            if(!info.Named.TryGetValue("j_ude_a_" + n, out var upper) || !info.Named.TryGetValue("j_ude_b_" + n, out var fore) ||
               !info.Named.TryGetValue("j_te_" + n, out var hand) || !info.Named.TryGetValue("j_naka_a_" + n, out var knuckle)) continue;
            if(upper >= count || fore >= count || hand >= count || knuckle >= count) continue;
            Vector3 shoulder = s.NewAt[upper], elbow = s.NewAt[fore], wrist = s.NewAt[hand];
            // (the palm: 0.6 of the way from the wrist to the middle finger's knuckle - the wrist goes where that puts the palm)
            var palmNow = wrist + (s.NewAt[knuckle] - wrist) * 0.6f;
            var goal = Vector3.Lerp(wrist, palmTo - (palmNow - wrist), Math.Clamp(w, 0f, 1f));
            float upperLong = Vector3.Distance(shoulder, elbow), foreLong = Vector3.Distance(elbow, wrist);
            if(upperLong < 0.02f || foreLong < 0.02f || !float.IsFinite(goal.X) || !float.IsFinite(goal.Y) || !float.IsFinite(goal.Z)) continue;
            // the elbow bent as far as the distance takes
            var far = Math.Clamp(Vector3.Distance(shoulder, goal), MathF.Abs(upperLong - foreLong) + 0.01f, (upperLong + foreLong) * 0.995f);
            var bendTo = MathF.Acos(Math.Clamp((upperLong * upperLong + foreLong * foreLong - far * far) / (2 * upperLong * foreLong), -1f, 1f));
            Vector3 toShoulder = shoulder - elbow, toWrist = wrist - elbow;
            var bendNow = MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(toShoulder), Vector3.Normalize(toWrist)), -1f, 1f));
            var hinge = Vector3.Cross(toShoulder, toWrist);
            if(hinge.LengthSquared() > 1e-10f && float.IsFinite(bendTo) && float.IsFinite(bendNow)) {
                var bend = Quaternion.CreateFromAxisAngle(Vector3.Normalize(hinge), bendTo - bendNow);
                RotateSubtree(body, pose, fore, elbow, bend, s.Touched);
                wrist = elbow + Vector3.Transform(toWrist, bend);
            }
            // ...then the whole arm swung from the shoulder, so the wrist is there
            if((wrist - shoulder).LengthSquared() > 1e-8f && (goal - shoulder).LengthSquared() > 1e-8f) {
                var swing = FromTo(wrist - shoulder, goal - shoulder);
                if(float.IsFinite(swing.W) && float.IsFinite(swing.X)) RotateSubtree(body, pose, upper, shoulder, swing, s.Touched);
            }
        }
    }

    /// <summary>A body about to be posed: every bone back as the game has it (not as we left it last frame), and each
    /// one's turn from its rest worked out.</summary>
    private unsafe bool CarryPrepare(nint actor, CarryScratch s, out hkaPose* pose, out Body body, out int count, out CarrySkeleton info, bool again = false, int keepSide = -1) {
        body = null!; count = 0; info = null!;
        s.Kept = null; s.KeptHand = -1;
        pose = Pose(actor, out _);
        if(pose == null || pose->ModelInSync == 0 || pose->Skeleton == null) return false;
        body = HandBody(actor);
        BoneIndex(body, pose, "j_kao");   // (first: a new skeleton forgets what was written on the old one)
        count = Math.Min(Math.Min(pose->Skeleton->Bones.Length, pose->ModelPose.Length), Math.Min(pose->LocalPose.Length, pose->Skeleton->ReferencePose.Length));
        if(count <= 0 || count > 4096) return false;
        s.Ensure(count);
        s.Before.Clear();
        s.Touched.Clear();
        for(var i = 0; i < count; i++) {
            var bone = BoneAt(pose, i, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) return false;
            // (posed once already this frame - carried, and now carrying: from that pose, as it is)
            s.Was[i] = *bone;
            s.Starts[i] = again ? *bone : StartOf(body, i, *bone);
            *bone = s.Starts[i];
            // (what the game had - posed once already: still that, not the first pose. The face's and hair's skeletons are
            // moved from there to where the bone ends up; from the first pose, they were left behind by it)
            s.Before[i] = again && body.Last.TryGetValue(i, out var had) && had.Valid ? had.Base : s.Starts[i];
        }
        info = CarrySkeletonOf(pose, count);
        // (a phone in a hand: that arm, and the head turned to look at it, stay as the phone has them - found so, left so)
        if(keepSide is 0 or 1 && info.Named.TryGetValue("j_te_" + SideName[keepSide], out var keptHand) && keptHand < count) {
            var arm = info.PhoneKeep[keepSide];
            if(arm == null || arm.Length != count) {
                arm = (bool[])CarryArmOf(pose, info, keepSide, count).Clone();
                // (the neck, the head - and all that's on them: the ears, whatever else hangs there)
                var above = pose->Skeleton->ParentIndices;
                for(var i = 0; i < count; i++) { int up = above[i]; if(info.Head[i] || (up >= 0 && up < i && arm[up] && !CarryArmOf(pose, info, keepSide, count)[up])) arm[i] = true; }
                info.PhoneKeep[keepSide] = arm;
            }
            for(var i = 0; i < count; i++) {
                if(!arm[i]) continue;
                var bone = BoneAt(pose, i, hkaPose.PropagateOrNot.DontPropagate);
                if(bone == null) continue;
                s.Starts[i] = s.Was[i];
                *bone = s.Was[i];
            }
            s.Kept = arm;
            s.KeptHand = keptHand;
        }
        var parents = pose->Skeleton->ParentIndices;
        var reference = pose->Skeleton->ReferencePose;
        for(var i = 0; i < count; i++) {
            int parent = parents[i];
            var local = reference[i].Rotation;
            var localTurn = Quaternion.Normalize(new Quaternion(local.X, local.Y, local.Z, local.W));
            s.Rest[i] = parent >= 0 && parent < i ? Quaternion.Normalize(s.Rest[parent] * localTurn) : localTurn;
            var start = s.Starts[i].Rotation;
            s.StartTurn[i] = Quaternion.Normalize(new Quaternion(start.X, start.Y, start.Z, start.W));
            s.StartDelta[i] = Quaternion.Normalize(s.StartTurn[i] * Quaternion.Inverse(s.Rest[i]));
        }
        return true;
    }

    /// <summary>The pose put on: each bone's turn against its parent from what the animation has to the pose's, the
    /// bones kept as far from their parents as they were. The carrier: from the spine up only. The carried: all of
    /// it, the hips put where they hang on the carrier.</summary>
    private unsafe void CarryApply(hkaPose* pose, CarryScratch s, CarrySkeleton info, int count, bool carrier, CarryData.Pose same, CarryData.Pose tall, float t, float w,
        Vector3 hipsAt, Quaternion hipsTurn, DangleRun? dangle = null, bool measureOnly = false, bool[]? free = null, bool[]? only = null) {
        var parents = pose->Skeleton->ParentIndices;
        var data0 = carrier ? same.Carrier : same.Carried;
        var data1 = carrier ? tall.Carrier : tall.Carried;
        var fingers0 = carrier ? same.CarrierFingers : same.CarriedFingers;
        var fingers1 = carrier ? tall.CarrierFingers : tall.CarriedFingers;
        var lean = Quaternion.Slerp(same.CarrierHips, tall.CarrierHips, t);
        s.PureOk = carrier && info.Hara >= 0 && info.Chest >= 0;
        for(var i = 0; i < count; i++) {
            int parent = parents[i];
            var startAt = ToVector(s.Starts[i].Translation);
            s.NewDelta[i] = s.StartDelta[i]; s.NewTurn[i] = s.StartTurn[i]; s.NewAt[i] = startAt;
            if(parent < 0 || parent >= i || !float.IsFinite(s.StartTurn[i].W)) continue;
            // (the carrier's hips and spine as the pose alone has them, standing still: what the carried one's place
            // was measured against - each bone as far from its parent as it is now)
            if(carrier && info.Chain[i]) {
                if(i == info.Hara) { s.PureDelta[i] = lean; s.PureAt[i] = startAt; }
                else if(info.Chain[parent]) {
                    var own = info.Data[i];
                    var poseTurn = info.Spine[i] && own >= 0 && own < data0.Length && own < data1.Length ? Quaternion.Slerp(data0[own], data1[own], t) : Quaternion.Identity;
                    s.PureDelta[i] = Quaternion.Normalize(s.PureDelta[parent] * poseTurn);
                    var along = Vector3.Transform(startAt - ToVector(s.Starts[parent].Translation), Quaternion.Inverse(s.StartTurn[parent]));
                    s.PureAt[i] = s.PureAt[parent] + Vector3.Transform(along, Quaternion.Normalize(s.PureDelta[parent] * s.Rest[parent]));
                } else s.PureOk = false;
            }
            if(measureOnly && !(only != null && i < only.Length && only[i])) continue;   // (posed already: only where things are - but for the one arm that's still to hold someone)
            // (the arm with the phone: as it is against what it hangs on - carried along, nothing more)
            if(s.Kept != null && i < s.Kept.Length && s.Kept[i]) {
                var keptDelta = Quaternion.Normalize(s.NewDelta[parent] * Quaternion.Normalize(Quaternion.Inverse(s.StartDelta[parent]) * s.StartDelta[i]));
                var keptTurn = Quaternion.Normalize(keptDelta * s.Rest[i]);
                var keptAt = s.NewAt[parent] + Vector3.Transform(Vector3.Transform(startAt - ToVector(s.Starts[parent].Translation), Quaternion.Inverse(s.StartTurn[parent])), s.NewTurn[parent]);
                if(!float.IsFinite(keptTurn.W) || !float.IsFinite(keptAt.X) || !float.IsFinite(keptAt.Y) || !float.IsFinite(keptAt.Z)) continue;
                s.NewDelta[i] = keptDelta; s.NewTurn[i] = keptTurn; s.NewAt[i] = keptAt;
                var keptBone = BoneAt(pose, i, hkaPose.PropagateOrNot.DontPropagate);
                if(keptBone == null) continue;
                keptBone->Translation.X = keptAt.X; keptBone->Translation.Y = keptAt.Y; keptBone->Translation.Z = keptAt.Z;
                keptBone->Rotation.X = keptTurn.X; keptBone->Rotation.Y = keptTurn.Y; keptBone->Rotation.Z = keptTurn.Z; keptBone->Rotation.W = keptTurn.W;
                s.Touched.Add(i);
                continue;
            }
            if(carrier && !info.Upper[i]) {
                // (the hips: left as they walk - but what hangs on them above leans as the pose's hips do)
                if(i == info.Kosi) {
                    s.NewDelta[i] = Quaternion.Normalize(Quaternion.Slerp(s.StartDelta[i], s.StartDelta[i] * lean, w));
                    s.NewTurn[i] = Quaternion.Normalize(s.NewDelta[i] * s.Rest[i]);
                }
                continue;
            }
            var from = Quaternion.Normalize(Quaternion.Inverse(s.StartDelta[parent]) * s.StartDelta[i]);
            var at = info.Data[i];
            Quaternion to;
            // (a joint the pose says nothing of - NaN: left as the game has it)
            var left = free != null && i < free.Length && free[i];   // (left to the game: as animated against its parent - a look at a target still turns the head)
            if(left) to = from;
            else if(at >= 0 && at < data0.Length && at < data1.Length && !(carrier && info.Head[i]) && !float.IsNaN(data0[at].W) && !float.IsNaN(data1[at].W)) {
                to = Quaternion.Slerp(data0[at], data1[at], t);
                // (the carrier's spine: still moving as it's animated - breathing, the sway of a walk - the pose's lean on top)
                if(carrier && info.Spine[i]) to = Quaternion.Normalize(from * to);
            }
            else to = info.Rest[i] && info.Finger[i] < 0 ? Quaternion.Identity : from;
            var delta = Quaternion.Normalize(s.NewDelta[parent] * Quaternion.Slerp(from, to, w));
            // (the fingers of a hand that holds on: as the pose has them against that hand)
            var finger = info.Finger[i];
            int hand = info.Hand[i], side = info.Side[i];
            if(finger >= 0 && hand >= 0 && hand < i && side < 2 && side < fingers0.Length && fingers0[side] is { } f0 && finger < f0.Length) {
                var f1 = side < fingers1.Length && fingers1[side] is { } other && finger < other.Length ? other : f0;
                var held = Quaternion.Normalize(s.NewDelta[hand] * Quaternion.Slerp(f0[finger], f1[finger], t));
                delta = Quaternion.Normalize(Quaternion.Slerp(Quaternion.Normalize(s.NewDelta[parent] * from), held, w));
            }
            var hips = !carrier && i == info.Hara;
            if(hips) delta = Quaternion.Normalize(Quaternion.Slerp(s.StartDelta[i], hipsTurn, w));
            var turn = Quaternion.Normalize(delta * s.Rest[i]);
            // (its place: as far from its parent as it was - the body's own lengths - turned with the parent)
            var off = Vector3.Transform(startAt - ToVector(s.Starts[parent].Translation), Quaternion.Inverse(s.StartTurn[parent]));
            var newAt = hips ? Vector3.Lerp(startAt, hipsAt, w) : s.NewAt[parent] + Vector3.Transform(off, s.NewTurn[parent]);
            // (hanging loose: swung off the pose to where its weight has got to)
            var slot = dangle != null && i < dangle.Slot.Length ? dangle.Slot[i] : -1;
            if(dangle != null && slot >= 0 && slot < dangle.Parts.Length && slot < dangle.Bones.Length) {
                var tip = dangle.Bones[slot].Tip;
                var posed = Vector3.Transform(Vector3.Transform(ToVector(s.Starts[tip].Translation) - startAt, Quaternion.Inverse(s.StartTurn[i])), turn);
                var pivot = dangle.RootAt + Vector3.Transform(newAt * dangle.RootScale, dangle.RootTurn);
                var goal = dangle.RootAt + Vector3.Transform((newAt + posed) * dangle.RootScale, dangle.RootTurn);
                var length = Vector3.Distance(pivot, goal);
                if(length > 0.02f && float.IsFinite(length)) {
                    var spec = CarryDangles[dangle.Kind][slot];
                    var hangs = DangleStep(ref dangle.Parts[slot], spec, pivot, goal, length, dangle.Dt, dangle);
                    var swung = Vector3.Transform(hangs - pivot, Quaternion.Inverse(dangle.RootTurn));
                    if(swung.LengthSquared() > 1e-8f && posed.LengthSquared() > 1e-8f) {
                        var cos = Math.Clamp(Vector3.Dot(Vector3.Normalize(posed), Vector3.Normalize(swung)), -1f, 1f);
                        var angle = MathF.Acos(cos);
                        var most = spec.Most * MathF.PI / 180;
                        if(angle > 0.002f && float.IsFinite(angle)) {
                            var swing = Quaternion.Slerp(Quaternion.Identity, FromTo(posed, swung), Math.Clamp(w, 0f, 1f) * MathF.Min(1f, most / angle));
                            if(float.IsFinite(swing.W) && float.IsFinite(swing.X)) {
                                delta = Quaternion.Normalize(swing * delta);
                                turn = Quaternion.Normalize(swing * turn);
                            }
                        }
                    }
                }
            }
            if(!float.IsFinite(turn.W) || !float.IsFinite(turn.X) || !float.IsFinite(newAt.X) || !float.IsFinite(newAt.Y) || !float.IsFinite(newAt.Z)) continue;
            s.NewDelta[i] = delta; s.NewTurn[i] = turn; s.NewAt[i] = newAt;
            var bone = BoneAt(pose, i, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            bone->Translation.X = newAt.X; bone->Translation.Y = newAt.Y; bone->Translation.Z = newAt.Z;
            bone->Rotation.X = turn.X; bone->Rotation.Y = turn.Y; bone->Rotation.Z = turn.Z; bone->Rotation.W = turn.W;
            s.Touched.Add(i);
        }
    }

    private unsafe void CarryFinish(nint actor, hkaPose* pose, Body body, CarryScratch s, int count, bool again = false) {
        foreach(var index in s.Touched) {
            if(index < 0 || index >= count) continue;
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            // (what the game had: on a second pose in one frame, the first one's - not that first pose)
            var basis = (again || (s.Kept != null && index < s.Kept.Length && s.Kept[index])) && body.Last.TryGetValue(index, out var first) && first.Valid ? first.Base : s.Starts[index];
            body.Last[index] = new Written { Valid = true, Base = basis, Result = *bone };
        }
        // (the face's, the hair's, a hat's skeleton: carried along with the bone each hangs on)
        MoveHungSkeletons(actor, pose, s.Before);
    }
}
