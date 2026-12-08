using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface.Utility;
using SceneCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Camera;
using SceneCameraManager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;

namespace GrabbySlappy;

// Holding the key: circles over the parts in reach; click = slap, hold = grab and pull.
public sealed partial class Plugin {
    /// <summary>A part's circle this frame.</summary>
    private readonly record struct Target(nint Actor, int Zone, Vector3 Centre, Vector2 Screen, float Pixels,
        Vector3 Outward, Vector3 SpinAxis, float Size, Quaternion RootRotation, Vector3 RootScale,
        Vector3 SlapWay,    // model space: which way a slap pushes it (zero: away from the camera)
        Vector3 BodyUp,     // model space: the body's up (for the penis's up / down limits)
        float Along = float.NaN,   // an ear / the tail: how far along it this circle is (0 base .. 1 tip) - a hand holds it there
        float Lever = 0);          // an ear / the tail: how far out from its base (model units) - a pull there turns it that much

    private sealed class Press {
        public Target Target;
        public Vector2 StartMouse;
        public double StartTime;
        public bool Grabbing;
        public Target? Pair;          // group grab: the other cheek / breast, moved along with it
        public bool Hands;            // grabbed with your character's hand(s), not by dragging
        public ImGuiMouseButton Button;   // left click: your left hand; right click: your right hand
        public int Vertex = -1;           // the skin point clicked (the hand goes there), -1: by circle
        public HandHold? Touch;           // a hand resting on the skin (anywhere): it slides along under the mouse
        public bool Approaching;          // too far for your hand: walking over to them (the button still held) - grabbed once in reach
        public DateTime ApproachAt;
        public DateTime? ArrivedAt;       // (got there and the hand still doesn't reach: a moment more, then the normal grab)
        public bool Closer;               // (got there and still not: stepping right up to them)
        public Vector3 ActorAtPress;      // (where they stood when it started: the part moves on with them)
    }

    private Press? press;

    /// <summary>Your hand(s) just took hold for this press: where they started (to stroke / drag from), the skin touch.</summary>
    private void HandsStarted(Press p) {
        if(HandOn(p.Target.Actor, p.Target.Zone, p.Button == ImGuiMouseButton.Right ? 1 : 0) is { } started) {
            started.StartT = started.GripT;
            started.StartBend = started.BendWorld;
        }
        if(p.Target.Zone == ZoneDef.SkinZone)
            foreach(var h in hands) if(h is { Releasing: false } && h.Zone == ZoneDef.SkinZone && h.Actor == p.Target.Actor && h.ClickedVertex == p.Vertex) p.Touch = h;
    }
    private double wheelSaveAt;   // when to save a hand distance changed with the wheel
    private readonly List<Target> targets = new();
    private readonly List<(Vector2 At, float Pixels, double Time)> slapRings = new();
    // the strength slider's 100% is 2x the parts' own push (it used to be the 200% setting)
    private float Strength => config.Strength * 2f;
    internal int CapturingKey;      // 0 = no, 1 = the hold key, 2 = the group key

    // a body on the bind pose of the example character: hip to knee is 0.356 m
    private const float ThighLength = 0.356f;

    private static unsafe bool CameraPosition(out Vector3 position) {
        position = default;
        var manager = SceneCameraManager.Instance();
        if(manager == null) return false;
        SceneCamera* camera = manager->CurrentCamera;
        if(camera == null) return false;
        position = ((SceneObject*)camera)->Position;
        return float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z);
    }

    /// <summary>In a duty or PvP: nobody moves you there - no following, no leash holding your keys, no /follow, no hops.</summary>
    private static bool NoFollowHere => InDuty || Client.IsPvP;

    private static bool InDuty =>
        Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.BoundByDuty] ||
        Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.BoundByDuty56] ||
        Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.BoundByDuty95];

    /// <summary>Cutscenes always work (a duty's cutscene too).</summary>
    private static bool InCutscene =>
        Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.OccupiedInCutSceneEvent] ||
        Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.WatchingCutscene] ||
        Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.WatchingCutscene78];

    // (a mouse button: straight from the mouse - the game's key state doesn't have them all; only with the game in front)
    private static bool MouseKey(VirtualKey key) => key is VirtualKey.LBUTTON or VirtualKey.RBUTTON or VirtualKey.MBUTTON or VirtualKey.XBUTTON1 or VirtualKey.XBUTTON2;
    private static bool MouseKeyDown(VirtualKey key) => (GetAsyncKeyState((int)key) & 0x8000) != 0 && GameInFront();
    private static bool KeyDown(VirtualKey key) => MouseKey(key) ? MouseKeyDown(key) : Keys.IsVirtualKeyValid(key) && Keys[key];

    // ---- the two hands' buttons: the left and the right mouse button, unless set to something else
    private readonly bool[] handDown = new bool[2], handWas = new bool[2], handClicked = new bool[2];

    private bool slideDown;   // (the slide button: the hand - or the mouth - follows the mouse over the skin; the middle mouse button, unless changed)

    private void UpdateHandButtons() {
        slideDown = CapturingKey == 0 && ComboDown(config.SlideKey);
        for(var side = 0; side < 2; side++) {
            handWas[side] = handDown[side];
            handDown[side] = CapturingKey == 0 && ComboDown(side == 0 ? config.LeftHandKey : config.RightHandKey);
            handClicked[side] = handDown[side] && !handWas[side];
        }
    }

    private void UpdateInteraction() {
        var now = clock.Elapsed.TotalSeconds;
        UpdateHandLock();
        UpdateUpDownMirror();
        DrawLockNote();
        UpdateHandButtons();
        var group = CapturingKey == 0 && ComboDown(config.GroupKey);
        var grabOn = ComboDown(config.Key);
        var kissKey = CapturingKey == 0 && config.KissKey != 0 && ComboDown(config.KissKey);
        var held = config.Enabled && renderHook != null && renderHook.IsEnabled && CapturingKey == 0 &&
            Client.IsLoggedIn && (grabOn || group || kissKey) && !SelfLalafell &&
            !Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat] && !Client.IsPvP &&   // never in combat / PvP
            (config.InGpose || !Client.IsGPosing) && (config.InDuty || !InDuty || InCutscene);
        // (the kiss key held - or, kissing on, the group key: the mouse is the lips'; the grab key still grabs)
        {
            var lips = held && (kissKey || (kissMode && group));
            if(lips || !(grabOn || group)) held = false;
            UpdateKissInput(lips);
        }
        grabOverlayUp = held;
        if(!held) {
            if(press != null) {
                Log.Warning($"[hands] let go: the grab key's off / not allowed now (enabled {config.Enabled}, render {renderHook?.IsEnabled}, combat {Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat]}, duty {InDuty})");
                Release(now);
            }
            targets.Clear();
            DrawRings(ImGui.GetForegroundDrawList(), now);
            return;
        }
        FindTargets();
        // a see-through window over the whole screen, so clicks go to us and not to the game
        var viewport = ImGuiHelpers.MainViewport;
        ImGui.SetNextWindowPos(viewport.Pos);
        ImGui.SetNextWindowSize(viewport.Size);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        var open = ImGui.Begin("##GrabbySlappyOverlay", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground |
            ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing |
            ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoNav);
        ImGui.PopStyleVar();
        if(!open) { ImGui.End(); return; }
        var mouse = ImGui.GetMousePos();
        var draw = ImGui.GetWindowDrawList();
        var hovered = -1;
        var best = float.MaxValue;
        // (circles over each other - a part and the one on the far side of the body, seen side on: the nearer to the
        // camera wins, not just the one whose middle is nearer the mouse)
        var haveCamera = CameraPosition(out var circleCamera);
        var nearestCircle = float.MaxValue;
        if(haveCamera)
            for(var i = 0; i < targets.Count; i++)
                if(Vector2.Distance(mouse, targets[i].Screen) <= targets[i].Pixels) nearestCircle = MathF.Min(nearestCircle, Vector3.Distance(circleCamera, targets[i].Centre));
        for(var i = 0; i < targets.Count; i++) {
            var distance = Vector2.Distance(mouse, targets[i].Screen);
            if(distance > targets[i].Pixels) continue;
            var score = distance / targets[i].Pixels + (haveCamera ? (Vector3.Distance(circleCamera, targets[i].Centre) - nearestCircle) * 8f : 0);
            if(score < best) { best = score; hovered = i; }
        }
        // on the body itself: the part whose real skin is under the mouse (its circle only where the skin isn't known)
        var meshVertex = -1;
        // ears / tail (no skin dots of their own yet): their circle under the mouse wins over the skin round them (hair, butt)
        var looseHovered = hovered >= 0 && ZoneDef.All[targets[hovered].Zone].Kind is ZoneKind.Ears or ZoneKind.Tail;
        if(config.MeshPick && !looseHovered && CameraPosition(out var pickCamera)) {
            var actors = new List<nint>();
            foreach(var t in targets) if(!actors.Contains(t.Actor)) actors.Add(t.Actor);
            bool picked;
            int pickedVertex, pickedSide;
            nint pickedActor;
            ZoneKind pickedKind;
            // (the mouse resting: what's under it a moment ago still is - looked for again only ~20 times a second, or
            // as soon as the mouse moves)
            var pickNow = DateTime.UtcNow;
            if(Vector2.Distance(mouse, lastPickMouse) < 1f && (pickNow - lastPickAt).TotalSeconds < 0.05 && lastPick is { } again &&
                actors.Contains(again.Actor)) {
                picked = true;
                (pickedActor, pickedKind, pickedSide, pickedVertex) = again;
            } else {
                using(Time("interaction: mesh pick")) picked = MeshPick(mouse, pickCamera, actors, out pickedActor, out pickedKind, out pickedSide, out pickedVertex);
                lastPick = picked ? (pickedActor, pickedKind, pickedSide, pickedVertex) : null;
                lastPickMouse = mouse;
                lastPickAt = pickNow;
            }
            if(picked && pickedKind != ZoneKind.Hand && TouchRefused(pickedActor)) picked = false;   // (their Touch off for you: nothing of theirs to grab)
            if(picked) {
                meshVertex = pickedVertex;
                // middle mouse held: the hand already on that part slides to this spot (the group key: both, mirrored)
                if(slideDown) MoveHandTo(pickedActor, pickedKind, pickedSide, pickedVertex, group);
                if(HoldsHandsWith(pickedActor) && pickedKind == ZoneKind.Hand) {
                    // someone's hand: hold it
                    hovered = -1;
                    if(HandTarget(pickedActor, pickedSide, out var handTarget)) { targets.Add(handTarget); hovered = targets.Count - 1; }
                } else if(config.UseHands && ZoneDef.Touchable(pickedKind)) {
                    // anywhere else on the body (with hands): the hand rests there - and slides along while held
                    hovered = -1;
                    if(SkinTarget(pickedActor, pickedVertex, out var skinTarget)) { targets.Add(skinTarget); hovered = targets.Count - 1; }
                    if(press is { Grabbing: true, Touch: { Releasing: false } touching } && touching.Actor == pickedActor &&
                        touching.ClickedVertex != pickedVertex && skins.TryGetValue(pickedActor, out var touchCloud) && SlideDue(touching)) {
                        touching.ClickedVertex = pickedVertex;
                        touching.ClickedCloud = touchCloud;
                        touching.AnchorWheel = float.NaN;   // lands again there, gliding over
                    }
                } else if(pickedKind is ZoneKind.Ears or ZoneKind.Tail) {
                    // an ear / the tail: the circle (of its bones) nearest the mouse
                    hovered = -1;
                    var nearest = float.MaxValue;
                    for(var i = 0; i < targets.Count; i++) {
                        var t = targets[i];
                        if(t.Actor != pickedActor || ZoneDef.All[t.Zone].Kind != pickedKind || (pickedSide >= 0 && SideOf(t.Zone) != pickedSide)) continue;
                        var d = Vector2.Distance(mouse, t.Screen);
                        if(d < nearest) { nearest = d; hovered = i; }
                    }
                } else
                hovered = targets.FindIndex(t => t.Actor == pickedActor && ZoneDef.All[t.Zone].Kind == pickedKind &&
                    (pickedSide < 0 || SideOf(t.Zone) == pickedSide));
            } else if(hovered >= 0 && SkinCovers(targets[hovered].Actor, ZoneDef.All[targets[hovered].Zone].Kind)) hovered = -1;
        }
        if(hovered >= 0 && ZoneDef.All[targets[hovered].Zone].Kind != ZoneKind.Hand && TouchRefused(targets[hovered].Actor)) hovered = -1;
        ImGui.InvisibleButton("##GrabbySlappyArea", viewport.Size, ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight);
        // group: the other cheek / breast of the same character goes with it (belly and thighs stay solo)
        var pair = -1;
        if(group && hovered >= 0 && ZoneDef.All[targets[hovered].Zone].Kind is ZoneKind.Butt or ZoneKind.Breasts or ZoneKind.Balls) {
            var other = PartnerZone(targets[hovered].Zone);
            pair = targets.FindIndex(t => t.Actor == targets[hovered].Actor && t.Zone == other);
        }
        if((handClicked[0] || handClicked[1]) && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) && hovered >= 0 && press == null)
            press = new Press {
                Target = targets[hovered], StartMouse = mouse, StartTime = now, Pair = pair >= 0 ? targets[pair] : null,
                Button = handClicked[1] || (handDown[1] && !handDown[0])   // (which hand - kept as the mouse button it's by default)
                    ? ImGuiMouseButton.Right : ImGuiMouseButton.Left,
                Vertex = meshVertex,
            };
        if(press != null) {
            if(!handDown[press.Button == ImGuiMouseButton.Right ? 1 : 0]) {
                if(press.Grabbing) Log.Warning($"[hands] let go: the {press.Button} mouse button's not held any more (as ImGui sees it - wants mouse {ImGui.GetIO().WantCaptureMouse})");
                Release(now);
            }
            else if(!press.Grabbing && (now - press.StartTime > config.ClickTime || Vector2.Distance(mouse, press.StartMouse) > 8 * ImGuiHelpers.GlobalScale)) {
                press.Grabbing = true;
                // with hands on: your hand(s) take it, if they reach - otherwise the normal grab
                // (one part: the hand of the button you clicked with - the other hand stays where it is)
                press.Hands = (config.UseHands || (ZoneDef.All[press.Target.Zone].Kind == ZoneKind.Hand && IsPair(press.Target.Actor))) &&
                    TryStartHands(press.Target, press.Pair,
                    press.Pair == null ? (press.Button == ImGuiMouseButton.Right ? 1 : 0) : null, press.Vertex);
                if(press.Hands) HandsStarted(press);
                if(!press.Hands && SelfActor() is { } why)
                    Log.Warning($"[hands] no hand on {NameOf(press.Target.Actor)}'s {ZoneDef.All[press.Target.Zone].Name}: hands {config.UseHands}, walk over {config.GrabApproach}, " +
                        $"movement hook {(walkHook != null)}, hands grab it {HandsGrab(ZoneDef.All[press.Target.Zone])}, riding {SelfRiding()}, " +
                        $"{FlatDistance(ActorAt(press.Target.Actor), why.Position):0.0} m away - {handsMissWhy}");
                // too far for your hand (someone else - not far off): you walk over to them, and it's grabbed once in reach
                if(!press.Hands && config.UseHands && config.GrabApproach && walkHook != null && SelfActor() is { } approacher && press.Target.Actor != approacher.Address &&
                        HandsGrab(ZoneDef.All[press.Target.Zone]) && !SelfRiding() &&
                        FlatDistance(ActorAt(press.Target.Actor), approacher.Position) < 12f) {
                    press.Approaching = true;
                    press.ApproachAt = DateTime.UtcNow;
                    press.ActorAtPress = ActorAt(press.Target.Actor);
                    Log.Warning($"[hands] out of reach - walking over to {NameOf(press.Target.Actor)}");
                }
                foreach(var t in press.Pair is { } both ? new[] { press.Target, both } : new[] { press.Target }) {
                    var spring = SpringFor(BodyFor(t.Actor), t.Zone);
                    spring.Held = true;
                    spring.BulgeTarget = -spring.Zone.Squeeze * Strength;
                }
            }
            // (with hands too: the part follows the mouse and the hand follows the part - except the penis in a hand:
            // there the hand moves, strokes along it and pulls it about)
            // walking over to them: the hand tries again as you go - in reach, it takes hold
            if(press is { Grabbing: true, Approaching: true } walking) {
                // (where the part is now - it may have moved: its circle as found this frame)
                foreach(var t in targets) if(t.Actor == walking.Target.Actor && t.Zone == walking.Target.Zone) { walking.Target = t; walking.ActorAtPress = ActorAt(t.Actor); break; }
                // (a little inside your reach - 10% - not at its very edge; got there and still not: as far as it does reach)
                var factor = walking.ArrivedAt is { } got && (DateTime.UtcNow - got).TotalSeconds > 0.6 ? 1f : 0.9f;
                if(TryStartHands(walking.Target, walking.Pair, walking.Pair == null ? (walking.Button == ImGuiMouseButton.Right ? 1 : 0) : null, walking.Vertex, factor)) {
                    walking.Hands = true;
                    walking.Approaching = false;
                    HandsStarted(walking);
                    Log.Warning("[hands] in reach now - grabbed");
                } else if(walking.ArrivedAt is { } there && (DateTime.UtcNow - there).TotalSeconds > 1.2 && !walking.Closer) {
                    walking.Closer = true;   // (there and still not: right up to them)
                    walking.ArrivedAt = null;
                    Log.Warning($"[hands] there, but still not in reach ({handsMissWhy}) - stepping closer");
                } else if(walking.ArrivedAt is { } close && (DateTime.UtcNow - close).TotalSeconds > 1.2 || (DateTime.UtcNow - walking.ApproachAt).TotalSeconds > 8) {
                    walking.Approaching = false;   // (right up to them and still not: the normal grab)
                    Log.Warning($"[hands] can't reach it from here ({handsMissWhy}) - the normal grab");
                }
            }
            if(press is { Grabbing: true, Approaching: false }) {
                if(press.Hands && HandOn(press.Target.Actor, press.Target.Zone, press.Button == ImGuiMouseButton.Right ? 1 : 0) is { HasChain: true } gripHold)
                    DragGrip(gripHold, press.Target, mouse, press.StartMouse);
                else if(press.Target.Zone != ZoneDef.SkinZone) Drag(press, mouse);   // (resting on the skin: nothing to pull)
            }
        }
        // the mouse wheel (with the key held - no click needed): turns that hand's elbow round
        var wheelTurn = ImGui.GetIO().MouseWheel;
        if(wheelTurn != 0) {
            // which hand: the mouse button held (left = your left hand, right = your right), else the hand nearest the
            // mouse on screen
            HandHold? focus = null;
            if(handDown[0] && hands[0] is { Releasing: false } heldLeft) focus = heldLeft;
            else if(handDown[1] && hands[1] is { Releasing: false } heldRight) focus = heldRight;
            if(focus == null) {
                var nearest = float.MaxValue;
                foreach(var h in hands) {
                    if(h is not { Releasing: false }) continue;
                    var at = h.IntendedPalm != Vector3.Zero ? h.IntendedPalm : h.SurfaceWorld;
                    var distance = GameGui.WorldToScreen(at, out var onScreen) ? Vector2.Distance(onScreen, mouse) : 1e6f;
                    if(distance < nearest) { nearest = distance; focus = h; }
                }
            }
            if(focus != null) {
                // the penis without its skin known: the wheel sets how thick it is (the hand wraps round it)
                if(ZoneDef.All[focus.Zone].Kind == ZoneKind.Penis && !(config.SnapToSkin && SkinReady(focus.Actor, ZoneKind.Penis))) {
                    if(MeasuredRadius(focus.Actor) > 0)
                        config.PenisFit = Math.Clamp(config.PenisFit - wheelTurn * 0.03f, 0.5f, 2f);
                    else config.PenisRadius = Math.Clamp(config.PenisRadius - wheelTurn * 0.001f, 0.006f, 0.06f);
                }
                // an ear / the tail: the wheel sets how thick it is (the fingers wrap round it)
                else if(ZoneDef.All[focus.Zone].Kind == ZoneKind.Tail) config.TailRadius = Math.Clamp(config.TailRadius - wheelTurn * 0.002f, 0.005f, 0.1f);
                else if(ZoneDef.All[focus.Zone].Kind == ZoneKind.Ears) config.EarRadius = Math.Clamp(config.EarRadius - wheelTurn * 0.001f, 0.003f, 0.05f);
                // otherwise: the elbow turned round (to correct the arm) - the hand stays where it is
                else {
                    focus.ElbowTwist = Math.Clamp(focus.ElbowTwist + wheelTurn * 6f, -150f, 150f);
                    // a group grab (both breasts / both cheeks - one hand on each): both elbows turned alike (mirrored,
                    // as the arms are) - not just the one the mouse is nearest
                    if(ZoneDef.All[focus.Zone].Kind is ZoneKind.Breasts or ZoneKind.Butt && PartnerZone(focus.Zone) is var partner and >= 0)
                        foreach(var other in hands)
                            if(other is { Releasing: false } && other != focus && other.Actor == focus.Actor && other.Zone == partner)
                                other.ElbowTwist = focus.ElbowTwist;
                }
                wheelSaveAt = now + 1;   // (saved once you stop scrolling)
            }
        }
        if(wheelSaveAt > 0 && now > wheelSaveAt) { wheelSaveAt = 0; Save(); }
        // the circles
        var pink = ImGui.GetColorU32(new Vector4(1f, 0.45f, 0.75f, 0.9f));
        var pinkFill = ImGui.GetColorU32(new Vector4(1f, 0.45f, 0.75f, 0.18f));
        var gold = ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.35f, 0.95f));
        for(var i = 0; i < targets.Count; i++) {
            var t = targets[i];
            if(!config.ShowCircles) continue;
            var active = press != null && press.Target.Actor == t.Actor &&
                (press.Target.Zone == t.Zone || press.Pair is { } p && p.Zone == t.Zone);
            if(i == hovered || i == pair || active) draw.AddCircleFilled(t.Screen, t.Pixels, pinkFill, 32);
            draw.AddCircle(t.Screen, t.Pixels, active ? gold : pink, 32, active ? 3f : 1.5f);
        }
        if(press is { Grabbing: true, Hands: false } && config.ShowCircles) draw.AddLine(press.StartMouse, mouse, gold, 2f);
        DrawRings(draw, now);
        ImGui.End();
    }

    private void DrawRings(ImDrawListPtr draw, double now) {
        for(var i = slapRings.Count - 1; i >= 0; i--) {
            var (at, pixels, time) = slapRings[i];
            var age = (float)(now - time) / 0.3f;
            if(age >= 1) { slapRings.RemoveAt(i); continue; }
            draw.AddCircle(at, pixels * (1 + age), ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.4f, 1 - age)), 32, 3f);
        }
    }

    /// <summary>The circles of every part in reach: on screen, not too far from the camera, sized to the character.</summary>
    private void FindTargets() {
        targets.Clear();
        if(!CameraPosition(out var camera)) return;
        var self = Objects.LocalPlayer;
        foreach(var obj in Objects) {
            if(!Allowed(obj)) continue;
            // in GPose the world's characters stay behind, hidden, under the GPose copies: only the copies count
            if(Client.IsGPosing && obj.ObjectIndex < 200) continue;
            if(HiddenForClone(obj.Address)) continue;   // (an NPC hidden while its copy walks with you)
            var isSelf = self != null && (obj.Address == self.Address || (Client.IsGPosing && obj.ObjectIndex >= 200 && obj.Name.TextValue == self.Name.TextValue));
            if(isSelf ? !config.Self : !config.Others) continue;
            // other players: only your pairs (GPose's own copies aside); NPCs: anyone
            if(!isSelf && obj is Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter &&
               !(Client.IsGPosing && obj.ObjectIndex >= 200) && !IsPair(obj.Address) && !StrangersTest && obj.Address != testClone) continue;   // (test: anyone; your test copy)
            if(Vector3.Distance(camera, obj.Position) > config.MaxDistance * 2.5f + 2) continue;
            AddTargets(obj.Address, camera, targets);
        }
    }

    private void AddTargets(nint actor, Vector3 camera, List<Target> into, bool everything = false) {
        if(!Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return;
        var body = BodyFor(actor);
        try {
            if(!ModelPoint(actor, body, "j_kosi", out var pelvis) || !ModelPoint(actor, body, "j_sebo_a", out var waist) ||
                !ModelPoint(actor, body, "j_sebo_b", out var chest) || !ModelPoint(actor, body, "j_sebo_c", out var upperChest) ||
                !ModelPoint(actor, body, "j_asi_a_l", out var hipL) || !ModelPoint(actor, body, "j_asi_a_r", out var hipR) ||
                !ModelPoint(actor, body, "j_asi_b_l", out var kneeL) || !ModelPoint(actor, body, "j_asi_b_r", out var kneeR)) return;
            // how big the character is, from the length of the thigh (doesn't change with the pose)
            var size = Math.Clamp((Vector3.Distance(hipL, kneeL) + Vector3.Distance(hipR, kneeR)) / 2 / ThighLength * rootScale.Y, 0.3f, 3f);
            // the body's own directions, so circles stay on the right side however it's posed
            var up = SafeNormal(upperChest - pelvis, Vector3.UnitY);
            var left = SafeNormal(hipL - hipR, Vector3.UnitX);
            var forward = SafeNormal(Vector3.Cross(left, up), Vector3.UnitZ);
            var chestUp = SafeNormal(upperChest - chest, up);
            var chestForward = forward;
            if(ModelPoint(actor, body, "j_mune_l", out var muneL) && ModelPoint(actor, body, "j_mune_r", out var muneR))
                chestForward = SafeNormal(Vector3.Cross(SafeNormal(muneL - muneR, left), chestUp), forward);
            void AddCircle(int z, ZoneDef zone, Vector3 centre, Vector3 outward, Vector3 spin, Vector3 slapWay, float alongAt = float.NaN, float lever = 0) {
                var world = rootAt + Vector3.Transform(centre * rootScale, rootTurn);
                if(!everything && Vector3.Distance(camera, world) > config.MaxDistance * Math.Max(0.6f, size)) return;
                if(!GameGui.WorldToScreen(world, out var screen)) return;
                // the circle's size on screen: its radius, side-on to the camera
                var view = SafeNormal(world - camera, Vector3.UnitZ);
                var side = SafeNormal(Vector3.Cross(view, Vector3.UnitY), Vector3.UnitX);
                if(!GameGui.WorldToScreen(world + side * zone.Radius * size, out var edge)) return;
                var pixels = Math.Clamp(Vector2.Distance(screen, edge), 6f, 400f);
                into.Add(new Target(actor, z, world, screen, pixels, outward, spin, size, rootTurn, rootScale, slapWay, up, alongAt, lever));
            }
            for(var z = 0; z < ZoneDef.All.Length; z++) {
                var zone = ZoneDef.All[z];
                if(!everything && !config.ZoneOn(zone.Kind)) continue;
                if(zone.Kind is ZoneKind.Skin or ZoneKind.Hand) continue;   // (by the skin itself, no circle)
                if(zone.Chains != null) {
                    // one circle, near the tip of the first chain the skeleton has (the erect one; the flaccid one if
                    // there's no erect one) - the other chain's bones sit somewhere you can't see; grabbing bends both
                    var loose = zone.Kind is ZoneKind.Ears or ZoneKind.Tail;   // (in the other skeletons: face, tail...)
                    if(loose) {
                        // an ear / the tail: a circle on each of its bones (near each one's end), so it can be taken
                        // anywhere along it
                        if(!LooseLine(actor, zone, looseLine)) {
                            if(looseSaid.Add($"circle {zone.Name}")) Log.Warning($"[zones] {zone.Name}: none of its bones found - no circle");
                            continue;
                        }
                        var total = 0f;
                        for(var k = 1; k < looseLine.Count; k++) total += Vector3.Distance(looseLine[k - 1], looseLine[k]);
                        if(total < 1e-4f) continue;
                        var sofar = 0f;
                        for(var k = 1; k < looseLine.Count; k++) {
                            var piece = Vector3.Distance(looseLine[k - 1], looseLine[k]);
                            var share = looseLine.Count == 2 ? 0.7f : 0.8f;   // (a single-bone ear: a bit in from its tip)
                            var at = sofar + piece * share;
                            var dirHere = SafeNormal(looseLine[k] - looseLine[k - 1], forward);
                            AddCircle(z, zone, looseLine[k - 1] + dirHere * piece * share, dirHere, dirHere, Vector3.Zero, at / total, at);
                            sofar += piece;
                        }
                        if(looseSaid.Add($"circle {zone.Name}")) Log.Warning($"[zones] {zone.Name}: {looseLine.Count - 1} circles");
                        continue;
                    }
                    var placed = false;
                    foreach(var chain in zone.Chains) {
                        Vector3 chainBase, chainTip;
                        if(!ModelPoint(actor, body, chain[0], out chainBase) || !ModelPoint(actor, body, chain[^1], out chainTip)) continue;
                        var along = SafeNormal(chainTip - chainBase, forward);
                        AddCircle(z, zone, Vector3.Lerp(chainBase, chainTip, 0.85f), along, along, Vector3.Zero);
                        placed = true;
                        break;
                    }
                    _ = placed;
                    continue;
                }
                Vector3 centre, outward, spin;
                var slapWay = Vector3.Zero;
                switch(zone.Kind) {
                    case ZoneKind.Butt:
                        if(!ModelPoint(actor, body, zone.Bone, out var cheek)) continue;
                        outward = -forward;
                        centre = cheek + outward * 0.06f * size - up * 0.01f * size;
                        spin = outward;
                        // a butt slap: from the outside of the cheek in - into the body and toward the middle
                        var toMiddle = zone.Bone.EndsWith("_l", StringComparison.Ordinal) ? -left : left;
                        slapWay = SafeNormal(-outward + toMiddle * 0.6f, -outward);
                        break;
                    case ZoneKind.Breasts:
                        if(!ModelPoint(actor, body, zone.Bone, out var breast)) continue;
                        outward = chestForward;
                        centre = breast + outward * 0.08f * size - chestUp * 0.01f * size;
                        spin = outward;
                        break;
                    case ZoneKind.Balls:
                        if(!ModelPoint(actor, body, zone.Bone, out var ball)) continue;
                        outward = SafeNormal(forward - up, forward);
                        centre = ball + outward * 0.025f * size - up * 0.015f * size;
                        spin = up;
                        break;
                    case ZoneKind.Belly:
                        outward = forward;
                        centre = waist + forward * 0.11f * size - up * 0.03f * size;
                        spin = up;
                        break;
                    default:
                        var leftSide = zone.Bone.EndsWith("_l", StringComparison.Ordinal);
                        var hip = leftSide ? hipL : hipR;
                        var knee = leftSide ? kneeL : kneeR;
                        outward = forward;
                        centre = Vector3.Lerp(hip, knee, 0.35f) + forward * 0.06f * size;
                        spin = SafeNormal(knee - hip, -up);
                        break;
                }
                AddCircle(z, zone, centre, outward, spin, slapWay);
            }
        } finally {
            // nothing touched it: don't keep it - unless it's still in use: Customize+ measured on it (your own, while
            // your hands hold someone else - dropped, its measuring was lost every frame the key was held, and your
            // profile's arm turns came back)
            var any = false;
            foreach(var spring in body.Springs) if(spring != null) { any = true; break; }
            if(!any && press?.Target.Actor != actor && hands[0]?.Actor != actor && hands[1]?.Actor != actor && !RemoteHolds(actor) &&
                Array.IndexOf(deltaActors, actor) < 0 && body.Pre == null) bodies.Remove(actor);
        }
    }

    private static Vector3 SafeNormal(Vector3 v, Vector3 fallback) =>
        v.LengthSquared() > 1e-10f ? Vector3.Normalize(v) : fallback;

    /// <summary>From world space into the character's model space (for a direction or a move).</summary>
    private static Vector3 ToModel(Vector3 world, Target t) =>
        Vector3.Transform(world, Quaternion.Inverse(t.RootRotation)) / new Vector3(
            MathF.Max(t.RootScale.X, 0.01f), MathF.Max(t.RootScale.Y, 0.01f), MathF.Max(t.RootScale.Z, 0.01f));

    /// <summary>Holding: the part follows the mouse, flat to the camera, as far as its limit lets it.</summary>
    private void Drag(Press grab, Vector2 mouse) {
        DragOne(grab, grab.Target, mouse);
        if(grab.Pair is { } both) DragOne(grab, both, mouse, mirror: true);
    }

    /// <param name="mirror">the group grab's other part: it moves the mirror way (left breast pulled left, the right one goes right)</param>
    private void DragOne(Press grab, Target t, Vector2 mouse, bool mirror = false) {
        const float step = 0.02f;
        if(!GameGui.WorldToScreen(t.Centre, out var at) ||
            !GameGui.WorldToScreen(t.Centre + Vector3.UnitX * step, out var x) ||
            !GameGui.WorldToScreen(t.Centre + Vector3.UnitY * step, out var y) ||
            !GameGui.WorldToScreen(t.Centre + Vector3.UnitZ * step, out var z)) return;
        var move = GrabRules.ScreenToWorldMove((x - at) / step, (y - at) / step, (z - at) / step, mouse - grab.StartMouse);
        var spring = SpringFor(BodyFor(t.Actor), t.Zone);
        // an ear / the tail: the spot you took goes where you drag it (it bends there - as far as it can reach)
        if(spring.Zone.Kind is ZoneKind.Ears or ZoneKind.Tail && !float.IsNaN(t.Along) && !mirror &&
            Root(t.Actor, out var partAt, out var partTurn, out var partScale)) {
            var to = Vector3.Transform(t.Centre + move - partAt, Quaternion.Inverse(partTurn)) / partScale;
            looseDrag[(t.Actor, spring.Zone.Name)] = (t.Along, to);
            spring.OffsetTarget = spring.TurnTarget = Vector3.Zero;
            return;
        }
        var local = ToModel(move, t);
        if(mirror) local.X = -local.X;   // model X = the body's left / right
        if(mirror && upDownMirror) local.Y = -local.Y;   // (up / down mirrored too: one up, the other down)
        var (offset, turn) = GrabRules.GrabTargets(spring.Zone, local, t.Outward, t.SpinAxis, t.Size, Strength * config.PullLimit, t.Lever);
        if(spring.Zone.Chains != null) {
            spring.BendDir = t.Outward;
            spring.BendUp = t.BodyUp;
            if(spring.Zone.Kind == ZoneKind.Penis) GrabRules.ClampBend(ref turn, t.Outward, t.BodyUp);
        }
        spring.OffsetTarget = offset;
        spring.TurnTarget = turn;
    }

    private void Release(double now) {
        if(press == null) return;
        var t = press.Target;
        var spring = SpringFor(BodyFor(t.Actor), t.Zone);
        if(press.Hands) {
            ReleaseHands();
            Save();   // keeps a hand distance changed with the wheel
        }
        if(press.Grabbing && press.Hands && handLock) {
            // hand lock: it stays where it's held (and pulled) - only the lock key lets go
            press = null;
            return;
        }
        if(press.Grabbing) {
            // let go: it springs back on its own (the pull it had becomes the wobble)
            foreach(var one in press.Pair is { } both ? new[] { t, both } : new[] { t }) {
                var s = SpringFor(BodyFor(one.Actor), one.Zone);
                s.Held = false;
                s.OffsetTarget = s.TurnTarget = Vector3.Zero;
                s.BulgeTarget = 0;
            }
        } else {
            // a click: a slap - with your hand, if it reaches (the part jolts when the hand gets there), else at once
            var pair = press.Pair;
            // (by hand: harder - a real swing behind it)
            Action hit = pair is { } both ? () => SlapBoth(t, both, now) : () => SlapOne(t, now);
            Action handHit = pair is { } both2 ? () => SlapBoth(t, both2, now, HandSlapBoost) : () => SlapOne(t, now, HandSlapBoost);
            if(!(config.UseHands && config.HandSlaps && HandSlap(t, pair, press.Button, press.Vertex, handHit))) hit();
        }
        press = null;
    }

    private int slapCounter;

    /// <summary>A pair's hand slap landing here: the part jolts (from their side), its sound - a group slap's two hands:
    /// each its own part, one sound. Their slap sounds: a few a second at most, however many come.</summary>
    private void RemoteSlapHit(RemotePlayer remote, HandHold hold) {
        if(!ObjectAlive(hold.Actor) || !TargetFor(hold.Actor, hold.Zone, out var t)) return;
        if(Objects.LocalPlayer is { } slapped && slapped.Address == hold.Actor) Count(ref config.StatSlapsTaken);
        var spring = SpringFor(BodyFor(hold.Actor), hold.Zone);
        var into = t.SlapWay != Vector3.Zero ? t.SlapWay
            : ToModel(SafeNormal(t.Centre - (ActorAt(hold.Slapper) + Vector3.UnitY * 1.2f), -Vector3.Transform(t.Outward, t.RootRotation)), t);
        if(spring.Zone.Chains != null) { spring.BendDir = t.Outward; spring.BendUp = t.BodyUp; }
        GrabRules.Slap(spring, into, t.Outward, t.SpinAxis, t.Size, Strength * HandSlapBoost, random);
        var partner = PartnerZone(t.Zone);
        if(!hold.SlapGroup && partner >= 0 && config.ZoneOn(ZoneDef.All[partner].Kind))
            GrabRules.Slap(SpringFor(BodyFor(t.Actor), partner), t.SlapWay != Vector3.Zero ? -t.Outward : into, t.Outward, t.SpinAxis, t.Size, Strength * 0.35f * HandSlapBoost, random);
        if(hold.SlapGroup && hold.Side == 1) return;   // (a group slap: the left hand's sound is the one)
        var now = DateTime.UtcNow;
        if((now - remote.SlapSoundsFrom).TotalSeconds > 1) { remote.SlapSoundsFrom = now; remote.SlapSounds = 0; }
        if(++remote.SlapSounds > 5) return;
        SlapSound(t);
    }

    /// <summary>A group slap: both, full strength.</summary>
    private const float HandSlapBoost = 1.4f;   // (a slap by hand: this much harder)

    private bool statsDirty;
    private DateTime statsSavedAt = DateTime.UtcNow;
    private void Count(ref int stat) { stat++; statsDirty = true; }
    /// <summary>Every frame: the counts saved now and then (not on every slap).</summary>
    private void SaveStats(bool now = false) {
        if(!statsDirty || (!now && (DateTime.UtcNow - statsSavedAt).TotalSeconds < 60)) return;
        statsDirty = false;
        statsSavedAt = DateTime.UtcNow;
        Save();
    }

    private void SlapBoth(Target t, Target both, double now, float boost = 1f) {
        Count(ref config.StatSlapsGiven);
        foreach(var one in new[] { t, both }) {
            GrabRules.Slap(SpringFor(BodyFor(one.Actor), one.Zone), SlapInto(one), one.Outward, one.SpinAxis, one.Size, Strength * boost, random);
            if(config.ShowCircles) slapRings.Add((one.Screen, one.Pixels, now));
        }
        SlapSound(t);
    }

    /// <summary>A slap: into the body from the camera's side (the cheek next to it feels it too, a bit).</summary>
    private void SlapOne(Target t, double now, float boost = 1f) {
        Count(ref config.StatSlapsGiven);
        var spring = SpringFor(BodyFor(t.Actor), t.Zone);
        var into = SlapInto(t);
        if(spring.Zone.Chains != null) { spring.BendDir = t.Outward; spring.BendUp = t.BodyUp; }   // its limits for the swing
        GrabRules.Slap(spring, into, t.Outward, t.SpinAxis, t.Size, Strength * boost, random);
        var partner = PartnerZone(t.Zone);
        if(partner >= 0 && config.ZoneOn(ZoneDef.All[partner].Kind))
            GrabRules.Slap(SpringFor(BodyFor(t.Actor), partner), t.SlapWay != Vector3.Zero ? -t.Outward : into, t.Outward, t.SpinAxis, t.Size, Strength * 0.35f * boost, random);
        if(config.ShowCircles) slapRings.Add((t.Screen, t.Pixels, now));
        SlapSound(t);
    }

    /// <summary>A slap's sound, there: one of the takes at random (none there yet: nothing).</summary>
    private void SlapSound(Target t) {
        if(SlapTakes() is var takes and > 0) PlaySound($"slap_{random.Next(1, takes + 1)}", t.Centre, 0.9f);
    }

    /// <summary>A slap with your hand (the button's - both for a group slap): it swings in, the hit when it lands, and
    /// it's straight back. False: no free hand / out of reach (the slap's done without one).</summary>
    private bool HandSlap(Target t, Target? pair, ImGuiMouseButton button, int vertex, Action hit) {
        if(ZoneDef.All[t.Zone].Kind is not (ZoneKind.Breasts or ZoneKind.Butt or ZoneKind.Penis or ZoneKind.Skin or ZoneKind.Balls)) return false;
        int? side = pair == null ? (button == ImGuiMouseButton.Right ? 1 : 0) : null;
        // (a hand busy holding something: not that one)
        if(side is { } one ? hands[one] is { Releasing: false } : hands[0] is { Releasing: false } || hands[1] is { Releasing: false }) return false;
        var before = new[] { hands[0], hands[1] };
        if(!TryStartHands(t, pair, side, vertex)) return false;
        var first = true;
        for(var s = 0; s < 2; s++) {
            if(hands[s] is not { } swung || swung == before[s]) continue;
            swung.Slap = true;
            swung.SlapId = ++slapCounter;   // (pairs see it too: RemoteHands.cs)
            swung.SlapGroup = pair != null;
            if(first) { swung.SlapImpact = hit; first = false; }
            SlapShaftSide(swung);
        }
        if(first) return false;   // (no hand went - shouldn't be)
        return true;
    }

    /// <summary>Which way a slap pushes (model space): the part's own way (a butt cheek: from outside in),
    /// or else away from the camera.</summary>
    private static Vector3 SlapInto(Target t) {
        if(t.SlapWay != Vector3.Zero) return t.SlapWay;
        var into = CameraPosition(out var camera) ? SafeNormal(t.Centre - camera, -t.Outward) : -t.Outward;
        return ToModel(into, t);
    }

    /// <summary>Middle-drag: the hand holding that part (the one on that side) slides to that skin point - the penis:
    /// to that point along the shaft. With the group key the other hand goes to the same spot mirrored.</summary>
    private void MoveHandTo(nint actor, ZoneKind kind, int side, int vertex, bool both) {
        if(!skins.TryGetValue(actor, out var cloud) || !cloud.Done || vertex < 0 || vertex >= cloud.Vertices.Count) return;
        // anywhere on the body: the hand resting nearest there slides over (just the one)
        if(ZoneDef.Touchable(kind)) {
            HandHold? nearest = null;
            var nearestDistance = float.MaxValue;
            foreach(var hold in hands) {
                if(hold == null || hold.Releasing || hold.Actor != actor || hold.Zone != ZoneDef.SkinZone) continue;
                var from = hold.ClickedVertex >= 0 && hold.ClickedCloud == cloud && hold.ClickedVertex < cloud.Vertices.Count
                    ? Vector3.DistanceSquared(cloud.Vertices[hold.ClickedVertex].Rest, cloud.Vertices[vertex].Rest) : 1e6f;
                if(from < nearestDistance) { nearestDistance = from; nearest = hold; }
            }
            if(nearest != null && nearest.ClickedVertex != vertex && SlideDue(nearest)) {
                nearest.ClickedVertex = vertex;
                nearest.ClickedCloud = cloud;
                nearest.AnchorWheel = float.NaN;
            }
            return;
        }
        foreach(var hold in hands) {
            if(hold == null || hold.Releasing || hold.Actor != actor || ZoneDef.All[hold.Zone].Kind != kind) continue;
            var holdSide = SideOf(hold.Zone);
            int spot;
            if(holdSide < 0 || holdSide == side) spot = vertex;                       // the part under the mouse
            else if(both) spot = MirroredVertex(cloud, vertex, upDownMirror);          // the other one: mirrored
            else continue;
            if(spot < 0) continue;
            var v = cloud.Vertices[spot];
            if(v.Kind == ZoneKind.Penis) {
                if(!float.IsNaN(v.T)) hold.GripGoal = Math.Clamp(v.T, GripMin, GripMax);   // (slides there)
                continue;
            }
            if(hold.ClickedVertex == spot && hold.ClickedCloud == cloud) continue;
            if(!SlideDue(hold)) continue;
            hold.ClickedVertex = spot;
            hold.ClickedCloud = cloud;
            hold.AnchorWheel = float.NaN;   // lands again there (the bone update picks it up)
        }
    }

    private (nint Actor, ZoneKind Kind, int Side, int Vertex)? lastPick;
    private Vector2 lastPickMouse = new(-1e6f);
    private DateTime lastPickAt;

    /// <summary>Dragging a hand over the skin: it lands again at most ~12 times a second (landing works the skin out
    /// afresh - every frame was a big slowdown); the last spot is caught up with as soon as the mouse rests.</summary>
    private static bool SlideDue(HandHold hold) {
        var now = DateTime.UtcNow;
        if((now - hold.SlidAt).TotalSeconds < 0.08) return false;
        hold.SlidAt = now;
        return true;
    }

    /// <summary>A part's side: 0 left, 1 right, -1 neither.</summary>
    private static int SideOf(int zone) {
        var bone = ZoneDef.All[zone].Bone;
        return bone.EndsWith("_l", StringComparison.Ordinal) ? 0 : bone.EndsWith("_r", StringComparison.Ordinal) ? 1 : -1;
    }

    private static int PartnerZone(int zone) {
        var def = ZoneDef.All[zone];
        if(def.Kind is ZoneKind.Belly or ZoneKind.Penis) return -1;
        for(var i = 0; i < ZoneDef.All.Length; i++) if(i != zone && ZoneDef.All[i].Kind == def.Kind) return i;
        return -1;
    }

    private void EndGrab() {
        if(press == null) return;
        if(press.Hands) ReleaseHands();
        foreach(var one in press.Pair is { } both ? new[] { press.Target, both } : new[] { press.Target }) {
            if(!bodies.TryGetValue(one.Actor, out var body) || body.Springs[one.Zone] is not { } spring) continue;
            spring.Held = false;
            spring.OffsetTarget = spring.TurnTarget = Vector3.Zero;
            spring.BulgeTarget = 0;
        }
        press = null;
    }
}
