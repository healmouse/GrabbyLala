using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace GrabbySlappy;

// The leashes window: who's on which of your leashes - your left hand's 1 2 3, your right's 1 2 3 (1 nearest behind /
// in front of you, 3 furthest round) - drag one onto another spot to move them there (onto someone: the two swap).
// Right-click one to unclip them. Opens when you clip a leash on someone, closes when nobody's on one.
public sealed partial class Plugin {
    internal Window leashWindow = null!;
    internal Window leashPickWindow = null!;

    private static bool SameColour(Vector3? a, Vector3? b) => a is { } x && b is { } y ? Vector3.Distance(x, y) < 0.01f : a == null && b == null;

    // the handle colours to pick from (null: the skin's own leather)
    private static readonly (string Name, Vector3? Colour)[] HandleColors = {
        ("Brown", null),   // (the default: the skin's own leather - brown)
        ("Black", new Vector3(0.06f, 0.06f, 0.07f)),
        ("Tan", new Vector3(0.66f, 0.47f, 0.30f)),
        ("Red", new Vector3(0.62f, 0.06f, 0.08f)),
        ("Pink", new Vector3(0.95f, 0.45f, 0.70f)),
        ("Purple", new Vector3(0.42f, 0.16f, 0.62f)),
        ("Blue", new Vector3(0.12f, 0.24f, 0.62f)),
        ("White", new Vector3(0.92f, 0.92f, 0.90f)),
    };

    // The leash picker: /slappy leash - which leash to take out (its look); picked: out it comes.
    private sealed class LeashPickWindow : Window {
        private readonly Plugin plugin;
        private Vector3? customDraft;   // (the any-colour picker being dragged about: its colour, not taken yet)

        public LeashPickWindow(Plugin plugin) : base("Which leash?###GrabbySlappyLeashPick",
            ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse) {
            this.plugin = plugin;
        }

        public override void Draw() {
            var scale = Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
            // the kind of leash
            ImGui.TextUnformatted("Type");
            var typeColumn = 0;
            foreach(var (typeId, typeName) in LeashTypes) {
                if(typeColumn++ % 3 != 0) ImGui.SameLine();
                var on = typeId == KnownType(plugin.config.LeashType);
                if(on) ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.ButtonActive));
                if(ImGui.Button($"{typeName}##type{typeId}", new Vector2(98 * scale, 0))) { plugin.config.LeashType = typeId; plugin.Save(); }
                if(on) ImGui.PopStyleColor();
            }
            // the metal: a round swatch each (its name on hover) - picked (out it comes with Equip)
            ImGui.Spacing();
            ImGui.TextUnformatted("Metal");
            var metalRound = 22 * scale;
            var metalColumn = 0;
            foreach(var (id, name, swatch) in LeashSkins) {
                if(metalColumn++ > 0) ImGui.SameLine();
                ImGui.PushID(id);
                var at = ImGui.GetCursorScreenPos();
                var picked = ImGui.InvisibleButton(string.Empty, new Vector2(metalRound, metalRound));
                var draw = ImGui.GetWindowDrawList();
                var centre = at + new Vector2(metalRound / 2, metalRound / 2);
                var r = metalRound / 2 - 2 * scale;
                // (a little shine on it: lighter toward the top left)
                draw.AddCircleFilled(centre, r, ImGui.GetColorU32(new Vector4(swatch * 0.75f, 1)));
                draw.AddCircleFilled(centre - new Vector2(r, r) * 0.18f, r * 0.72f, ImGui.GetColorU32(new Vector4(swatch, 1)));
                draw.AddCircleFilled(centre - new Vector2(r, r) * 0.38f, r * 0.28f, ImGui.GetColorU32(new Vector4(Vector3.Min(swatch * 1.45f + new Vector3(0.1f), Vector3.One), 1)));
                var last = id == plugin.config.LeashSkin;
                draw.AddCircle(centre, metalRound / 2 - 1 * scale, last ? ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.3f, 1f)) : 0x60FFFFFF, 0, last ? 2 * scale : 1 * scale);
                if(ImGui.IsItemHovered()) ImGui.SetTooltip(name);
                ImGui.PopID();
                if(picked) { plugin.config.LeashSkin = id; plugin.Save(); }
            }
            // the handle's colour: the skin's own, a few to pick, or any
            ImGui.Spacing();
            ImGui.TextUnformatted("Handle/Leather");
            var handle = plugin.config.LeashHandleColor;
            var round = 22 * scale;
            for(var i = 0; i < HandleColors.Length; i++) {
                var (label, colour) = HandleColors[i];
                if(i > 0) ImGui.SameLine();
                ImGui.PushID($"handle{i}");
                var at = ImGui.GetCursorScreenPos();
                if(ImGui.InvisibleButton(string.Empty, new Vector2(round, round))) { plugin.config.LeashHandleColor = colour; plugin.Save(); }
                var draw = ImGui.GetWindowDrawList();
                var centre = at + new Vector2(round / 2, round / 2);
                // (the default: the skin's own leather - brown)
                draw.AddCircleFilled(centre, round / 2 - 2 * scale, ImGui.GetColorU32(new Vector4(colour ?? new Vector3(0.36f, 0.22f, 0.13f), 1)));
                var chosen = handle == colour || (handle is { } h && colour is { } k && Vector3.Distance(h, k) < 0.01f);
                draw.AddCircle(centre, round / 2 - 1 * scale, chosen ? ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.3f, 1f)) : 0x60FFFFFF, 0, chosen ? 2 * scale : 1 * scale);
                if(ImGui.IsItemHovered()) ImGui.SetTooltip(label);
                ImGui.PopID();
            }
            // any colour: a circle of red, green and blue slices - the picker opens on it
            ImGui.SameLine();
            {
                var at = ImGui.GetCursorScreenPos();
                if(ImGui.InvisibleButton("##handlecustom", new Vector2(round, round))) ImGui.OpenPopup("##handlecustompick");
                var draw = ImGui.GetWindowDrawList();
                var centre = at + new Vector2(round / 2, round / 2);
                var r = round / 2 - 2 * scale;
                if(customDraft is { } dragging) handle = dragging;   // (being picked: shown here already)
                var isCustom = handle is { } mine && Array.TrueForAll(HandleColors, p => !SameColour(p.Colour, mine));
                // (a custom one picked: all of it that colour - else the red / green / blue slices)
                if(isCustom && handle is { } shown) draw.AddCircleFilled(centre, r, ImGui.GetColorU32(new Vector4(shown, 1)));
                else {
                    var slices = new[] { new Vector4(0.92f, 0.22f, 0.22f, 1), new Vector4(0.25f, 0.78f, 0.3f, 1), new Vector4(0.25f, 0.45f, 0.95f, 1) };
                    for(var k = 0; k < 3; k++) {
                        var from = -MathF.PI / 2 + k * MathF.Tau / 3;
                        draw.PathLineTo(centre);
                        draw.PathArcTo(centre, r, from, from + MathF.Tau / 3, 12);
                        draw.PathFillConvex(ImGui.GetColorU32(slices[k]));
                    }
                }
                draw.AddCircle(centre, round / 2 - 1 * scale, isCustom ? ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.3f, 1f)) : 0x60FFFFFF, 0, isCustom ? 2 * scale : 1 * scale);
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("Any colour");
                if(ImGui.BeginPopup("##handlecustompick")) {
                    // (dragged about: only a draft - the leash takes the colour once the mouse lets go; every little change
                    // remade its look, and fast ones lost it)
                    var custom = customDraft ?? handle ?? new Vector3(0.36f, 0.22f, 0.13f);
                    if(ImGui.ColorPicker3("##handlecustomcolour", ref custom, ImGuiColorEditFlags.NoSidePreview | ImGuiColorEditFlags.NoSmallPreview))
                        customDraft = custom;
                    ImGui.EndPopup();
                }
                if(customDraft is { } draft && !ImGui.IsMouseDown(ImGuiMouseButton.Left)) {
                    customDraft = null;
                    if(!SameColour(plugin.config.LeashHandleColor, draft)) { plugin.config.LeashHandleColor = draft; plugin.Save(); }
                }
            }
            ImGui.Spacing();
            // (out it comes: as picked here - at the bottom right)
            var equipWidth = 90 * scale;
            ImGui.SetCursorPosX(MathF.Max(ImGui.GetWindowContentRegionMax().X - equipWidth, ImGui.GetCursorPosX()));
            // (out: Unequip puts it away - the window stays till it's clipped on someone)
            if(ImGui.Button(plugin.leashCarry ? "Unequip" : "Equip", new Vector2(equipWidth, 0))) plugin.ToggleLeash(plugin.leashCarry ? null : plugin.config.LeashSkin);
            // the one in your hands as picked here, as it's changed
            if(plugin.leashCarry && plugin.leashCarrySkin != plugin.PickedLook()) plugin.leashCarrySkin = plugin.PickedLook();
        }
    }

    /// <summary>A leash moved to another spot (a hand, and which of its leashes) - whoever's there takes its old one.</summary>
    private void MoveLeash(LeashLine line, int side, int slot) {
        if(line.Side == side && line.Slot == slot) return;
        var was = new Dictionary<LeashLine, (int, int)>();
        foreach(var l in leashLines) was[l] = (l.Side, l.Slot);
        LeashLine? there = null;
        foreach(var other in leashLines) if(other != line && other.Side == side && other.Slot == slot) there = other;
        if(there != null) {
            (there.Side, there.Slot) = (line.Side, line.Slot);
            (line.Side, line.Slot) = (side, slot);
        } else {
            var inHand = 0;
            foreach(var other in leashLines) if(other != line && other.Side == side) inHand++;
            if(inHand >= LeashesPerHand) return;
            line.Side = side;
            line.Slot = slot;   // (an empty spot: right there - the ones before it can stay empty)
        }
        leashLines.Sort((a, b) => a.Side != b.Side ? a.Side.CompareTo(b.Side) : a.Slot.CompareTo(b.Slot));
        RenumberLeashes();
        // (everyone whose spot changed walks over to the new one - now, not only once you move)
        foreach(var l in leashLines) if(was.TryGetValue(l, out var before) && before != (l.Side, l.Slot)) l.Relocating = true;
        Log.Warning($"[leash] {NameOf(line.Actor)} moved to the {(line.Side == 0 ? "left" : "right")} hand's {line.Slot + 1}");
    }

    /// <summary>One leash taken off (from the leashes window) - not back in your hands: put away.</summary>
    private void TakeLeashOff(LeashLine line, bool quiet = false) {
        if(!leashLines.Remove(line)) return;
        RenumberLeashes();
        if(!quiet) Chat.Print($"[Slappy & Grabby] {NameOf(line.Actor)} is off your leash.");
        // the clip unclipped off them (a plug: popped out) - and a chain's rattle in your hands
        var type = TypePart(line.Skin);
        var at = ObjectAlive(line.Actor) ? ActorAt(line.Actor) + Vector3.UnitY * (type == "plug" ? 0.9f : 1.4f) : (Vector3?)null;
        PlaySound(type == "plug" ? "plug_pop" : "clip_click", at, 1, type == "plug" ? 0 : 0.75f);
        if(SelfActor() is { } me && Chainy(type)) PlaySoundOf("chain_rattle", 2, (Vector3)me.Position + Vector3.UnitY, 0.5f);
        Log.Warning($"[leash] unclipped from the window - {NameOf(line.Actor)}");
    }

    private sealed class LeashWindow : Window {
        private readonly Plugin plugin;
        private LeashLine? dragging;
        private readonly Dictionary<(int Side, int Slot), (Vector2 Min, Vector2 Max)> spots = new();

        public LeashWindow(Plugin plugin) : base("Leashes###GrabbySlappyLeashes", ImGuiWindowFlags.AlwaysAutoResize) {
            this.plugin = plugin;
        }

        public override void PreDraw() {
            // (nobody on a leash any more: closed)
            if(plugin.leashLines.Count == 0 && !Client.IsGPosing) { IsOpen = false; dragging = null; }
        }

        // (GPose: who's picked to hold one / to be on it, the hand, and its look)
        private nint poseHolder, poseLeashed;
        private int poseSide = 1;
        private string poseSkin = string.Empty;

        /// <summary>GPose: leashes put between any two of the characters there.</summary>
        private void DrawPose() {
            var config = plugin.config;
            var scale = Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
            var actors = plugin.DpsPoseActors();
            string NameOfActor(nint a) { foreach(var (address, name) in actors) if(address == a) return name; return "..."; }
            if(poseSkin.Length == 0) poseSkin = plugin.PickedLook();
            ImGui.TextColored(new Vector4(1f, 0.6f, 0.85f, 1f), "GPose");
            if(actors.Count < 2) ImGui.TextDisabled("Two characters are needed in GPose.");
            else {
                void Pick(string label, ref nint picked) {
                    var known = picked != 0 && NameOfActor(picked) != "...";
                    if(!known) ImGui.BeginDisabled();
                    ImGui.PushFont(Dalamud.Interface.UiBuilder.IconFont);
                    var look = ImGui.Button($"{Dalamud.Interface.FontAwesomeExtensions.ToIconString(Dalamud.Interface.FontAwesomeIcon.Eye)}##eye{label}");
                    ImGui.PopFont();
                    if(!known) ImGui.EndDisabled();
                    if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("Target them in GPose.");
                    if(look && known) plugin.DpsPoseTarget(picked);
                    ImGui.SameLine();
                    ImGui.SetNextItemWidth(190 * scale);
                    if(!ImGui.BeginCombo(label, NameOfActor(picked))) return;
                    foreach(var (address, name) in actors) if(ImGui.Selectable($"{name}##{address}", address == picked)) picked = address;
                    ImGui.EndCombo();
                }
                Pick("Leasher##poseleash", ref poseHolder);
                Pick("Leashed##poseleash", ref poseLeashed);
                if(ImGui.RadioButton("Left hand##poseleash", poseSide == 0)) poseSide = 0;
                ImGui.SameLine();
                if(ImGui.RadioButton("Right hand##poseleash", poseSide == 1)) poseSide = 1;
                ImGui.SetNextItemWidth(190 * scale);
                if(ImGui.BeginCombo("Type##poseleash", LeashTypeName(poseSkin))) {
                    foreach(var (typeId, typeName) in LeashTypes)
                        if(ImGui.Selectable(typeName, typeId == TypePart(poseSkin))) poseSkin = KnownSkin(LookKey(typeId, SkinPart(poseSkin), HandlePart(poseSkin)));
                    ImGui.EndCombo();
                }
                ImGui.SetNextItemWidth(190 * scale);
                if(ImGui.BeginCombo("Look##poseleash", LeashSkinName(poseSkin))) {
                    foreach(var (skinId, skinName, _) in LeashSkins)
                        if(ImGui.Selectable(skinName, skinId == SkinPart(poseSkin))) poseSkin = KnownSkin(LookKey(TypePart(poseSkin), skinId, HandlePart(poseSkin)));
                    ImGui.EndCombo();
                }
                var ok = poseHolder != 0 && poseLeashed != 0 && poseHolder != poseLeashed && NameOfActor(poseHolder) != "..." && NameOfActor(poseLeashed) != "...";
                if(!ok) ImGui.BeginDisabled();
                if(ImGui.Button("+ Add Leash##poseleash", new Vector2(140 * scale, 0))) plugin.PoseLeashAdd(poseHolder, poseLeashed, poseSide, poseSkin);
                if(!ok) ImGui.EndDisabled();
                if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("A leash from the leasher's hand to the leashed one. Between the same two again: that one changed to this.");
            }
            ImGui.Spacing();
            // (the same as outside GPose: every leash there)
            if(plugin.poseLeashes.Count > 0) {
                var length = Math.Max((int)MathF.Round(plugin.poseLeashes[0].Line.Length * 100), 10);
                ImGui.SetNextItemWidth(150 * scale);
                if(ImGui.SliderInt("Chain Length", ref length, 10, 100, "%d%%"))
                    foreach(var (_, line) in plugin.poseLeashes) line.Length = Math.Clamp(length / 100f, 0.1f, 1f);
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("How much of the chain hangs between them - the rest is taken up into the hand.");
            }
            {
                var size = (int)MathF.Round(Math.Clamp(config.LeashChainScale, 0.5f, 2f) * 100);
                ImGui.SetNextItemWidth(150 * scale);
                if(ImGui.SliderInt("Chain Scale", ref size, 50, 200, "%d%%")) config.LeashChainScale = Math.Clamp(size / 100f, 0.5f, 2f);
                if(ImGui.IsItemDeactivatedAfterEdit()) plugin.Save();
                var off = (int)MathF.Round(config.LeashClearance * 100);
                ImGui.SetNextItemWidth(150 * scale);
                if(ImGui.SliderInt("Keeps off the body", ref off, 0, 50, "%d cm")) config.LeashClearance = Math.Clamp(off / 100f, 0f, 0.5f);
                if(ImGui.IsItemDeactivatedAfterEdit()) plugin.Save();
            }
            // the leashes there: the hand each is in (a click swaps it), and an x to take it off
            var remove = -1;
            var changed = false;
            for(var i = 0; i < plugin.poseLeashes.Count; i++) {
                var (holder, line) = plugin.poseLeashes[i];
                if(ImGui.SmallButton($"x##poseleashx{i}")) remove = i;
                ImGui.SameLine();
                if(ImGui.SmallButton($"{(line.Side == 0 ? "Left" : "Right")}##poseleashside{i}")) { line.Side = 1 - line.Side; changed = true; }
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("The hand it's in - click for the other.");
                ImGui.SameLine();
                ImGui.TextUnformatted($"{NameOfActor(holder)}  ->  {NameOfActor(line.Actor)}  ({LeashTypeName(line.Skin)}{(line.Length < 0.995f ? $", {line.Length * 100:0}%" : string.Empty)})");
                if(line.SpotRest != null) {
                    ImGui.SameLine();
                    if(ImGui.SmallButton($"Clip back##poseleashclip{i}")) { line.SpotRest = null; line.SpotOut = 0; }
                    if(ImGui.IsItemHovered()) ImGui.SetTooltip("The clip's on a spot you picked - this puts it back where it goes.");
                }
            }
            if(remove >= 0) { plugin.poseLeashes.RemoveAt(remove); changed = true; }
            if(changed) plugin.PoseLeashesChanged();
            if(plugin.poseLeashes.Count > 0)
                ImGui.TextDisabled("Ctrl + click / drag on the leashed one: where it's clipped on.\nCtrl + the mouse wheel: the clip out of their skin / in closer.");
        }

        public override void Draw() {
            if(Client.IsGPosing) { DrawPose(); return; }
            var config = plugin.config;
            var scale = Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
            // the mode: pulled along behind you, walked in front, or free (/slappy cpose)
            if(ImGui.RadioButton("Pulled behind", config.LeashMode == 0) && config.LeashMode != 0) { config.LeashMode = 0; plugin.Save(); }
            ImGui.SameLine();
            if(ImGui.RadioButton("Walked in front", config.LeashMode == 1) && config.LeashMode != 1) { config.LeashMode = 1; plugin.Save(); }
            ImGui.SameLine();
            if(ImGui.RadioButton("Free Mode", config.LeashMode == 2) && config.LeashMode != 2) { config.LeashMode = 2; plugin.Save(); }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Nobody's walked along, pulled or slowed down - you both move as you like.");
            // free mode: the chain's length - the rest of it taken up into your hand (every leash; one alone: the mouse
            // wheel over it)
            // (every mode: walking them, they walk that much closer too - no shorter than 30% there, or they'd be in you)
            if(plugin.leashLines.Count > 0) {
                var free = config.LeashMode == 2;
                var least = free ? 10 : 30;
                var length = Math.Max((int)MathF.Round(plugin.leashLines[0].Length * 100), least);
                ImGui.SetNextItemWidth(150 * scale);
                if(ImGui.SliderInt("Chain Length", ref length, least, 100, "%d%%"))
                    foreach(var line in plugin.leashLines) {
                        line.Length = Math.Clamp(length / 100f, least / 100f, 1f);
                        if(!free) line.Relocating = true;   // (they walk over to where that puts them)
                    }
                if(ImGui.IsItemHovered()) ImGui.SetTooltip(free
                    ? "How much of the chain hangs between you - the rest is taken up into your hand.\nOne leash alone: the mouse wheel over them below."
                    : "How much of the chain hangs between you - the rest is taken up into your hand - and they walk that much closer.\nOne leash alone: the mouse wheel over them below.");
            }
            // the chain's size: bigger / smaller links - on top of the size it has (yours - the others see your leashes so too)
            {
                var size = (int)MathF.Round(Math.Clamp(config.LeashChainScale, 0.5f, 2f) * 100);
                ImGui.SetNextItemWidth(150 * scale);
                if(ImGui.SliderInt("Chain Scale", ref size, 50, 200, "%d%%")) config.LeashChainScale = Math.Clamp(size / 100f, 0.5f, 2f);
                if(ImGui.IsItemDeactivatedAfterEdit()) plugin.Save();
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("The chain's links bigger or smaller, on top of the size they already have (the handle stays as it is).\nBigger links make the same chain longer.");
            }
            // how far the chain keeps off the leashed one's body (yours - the others see your leashes so too)
            {
                var off = (int)MathF.Round(config.LeashClearance * 100);
                ImGui.SetNextItemWidth(150 * scale);
                if(ImGui.SliderInt("Keeps off the body", ref off, 0, 50, "%d cm")) config.LeashClearance = Math.Clamp(off / 100f, 0f, 0.5f);
                if(ImGui.IsItemDeactivatedAfterEdit()) plugin.Save();
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("How far the chain keeps away from their chest and belly, so it doesn't hang into them.");
            }
            // how far from you they walk (every spot nearer / further); let go of it: they walk to the new spots
            // (not in free mode: nobody's walked anywhere there)
            if(config.LeashMode != 2) {
                ImGui.SetNextItemWidth(150 * scale);
                var percent = (int)MathF.Round(config.LeashDistanceScale * 100);
                if(ImGui.SliderInt("How far from you", ref percent, 40, 100, "%d%%")) config.LeashDistanceScale = percent / 100f;
                if(ImGui.IsItemDeactivatedAfterEdit()) {
                    plugin.Save();
                    foreach(var line in plugin.leashLines) line.Relocating = true;
                }
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("All their spots nearer to you (100%: as set up).");
            }
            if(ImGui.Checkbox("Yank on click", ref config.LeashYankOnClick)) plugin.Save();
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("A click on someone on your leash - or on their name here - yanks it.\nOff: clicking them is a grab or slap as ever (right-click their name here: Yank).");
            ImGui.Spacing();
            spots.Clear();
            var width = 150 * scale;
            var height = 26 * scale;
            LeashLine? takeOff = null;
            if(ImGui.BeginTable("##leashhands", 2, ImGuiTableFlags.SizingFixedFit)) {
                ImGui.TableSetupColumn("Left hand", ImGuiTableColumnFlags.WidthFixed, width);
                ImGui.TableSetupColumn("Right hand", ImGuiTableColumnFlags.WidthFixed, width);
                ImGui.TableHeadersRow();
                for(var slot = 0; slot < LeashesPerHand; slot++) {
                    ImGui.TableNextRow();
                    for(var side = 0; side < 2; side++) {
                        ImGui.TableNextColumn();
                        LeashLine? line = null;
                        foreach(var l in plugin.leashLines) if(l.Side == side && l.Slot == slot) line = l;
                        var name = line != null ? plugin.NameOf(line.Actor) + (line.Length < 0.995f ? $"  {line.Length * 100:0}%" : string.Empty) +
                            (plugin.LeashAcceptedBy(line.Actor) ? string.Empty : "  (asking)") : "-";
                        var label = $"{slot + 1}.  {(line == dragging && line != null ? "..." : name)}##spot{side}{slot}";
                        if(line == null) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.2f, 0.2f, 0.2f, 0.35f));
                        // (someone there: their name, and a red x beside it to unleash them)
                        var clicked = ImGui.Button(label, new Vector2(line != null ? width - height - 3 * scale : width, height));
                        if(line == null) ImGui.PopStyleColor();
                        spots[(side, slot)] = (ImGui.GetItemRectMin(), ImGui.GetItemRectMax());
                        if(line != null) {
                            // (held and dragged: picked up)
                            if(dragging == null && ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 4)) dragging = line;
                            // (the mouse wheel over their name: their leash shorter / longer)
                            if(ImGui.IsItemHovered() && ImGui.GetIO().MouseWheel is var turn and not 0) {
                                line.Length = Math.Clamp(line.Length + MathF.Sign(turn) * 0.05f, config.LeashMode == 2 ? 0.1f : 0.3f, 1f);
                                line.Relocating = true;
                            }
                            // (a click - not a drag: a yank)
                            if(clicked && dragging == null && config.LeashYankOnClick) plugin.TriggerYank(Objects.LocalPlayer?.Address ?? 0, line.Actor);
                            if(ImGui.IsItemHovered() && dragging == null)
                                ImGui.SetTooltip((config.LeashYankOnClick ? "Click: a yank. " : string.Empty) + "Mouse wheel: their leash shorter / longer. Drag onto another spot to move them there (onto someone: you swap them).\nRight-click: unclip.");
                            if(ImGui.IsItemClicked(ImGuiMouseButton.Right)) ImGui.OpenPopup($"##leashmenu{side}{slot}");
                            if(ImGui.BeginPopup($"##leashmenu{side}{slot}")) {
                                ImGui.TextDisabled(name);
                                var length = (int)MathF.Round(line.Length * 100);
                                ImGui.SetNextItemWidth(120 * scale);
                                if(ImGui.SliderInt("Leash##len", ref length, 30, 100, "%d%%")) { line.Length = length / 100f; line.Relocating = true; }
                                if(ImGui.IsItemHovered()) ImGui.SetTooltip("How far out their spot is (also: Ctrl + the mouse wheel over them).");
                                if(ImGui.Selectable("Yank")) plugin.TriggerYank(Objects.LocalPlayer?.Address ?? 0, line.Actor);
                                if(line.SpotRest != null && ImGui.Selectable("Clip back where it goes")) { line.SpotRest = null; line.SpotOut = 0; }
                                if(line.SpotRest != null && ImGui.IsItemHovered()) ImGui.SetTooltip("The clip's on a spot you picked (Ctrl + click on them). This puts it back.");
                                if(ImGui.BeginMenu($"Leash: {LeashSkinName(line.Skin)}")) {
                                    foreach(var (skinId, skinName, _) in LeashSkins)
                                        if(ImGui.MenuItem(skinName, string.Empty, skinId == SkinPart(line.Skin)))
                                            line.Skin = KnownSkin(LookKey(TypePart(line.Skin), skinId, HandlePart(line.Skin)));
                                    ImGui.EndMenu();
                                }
                                if(ImGui.BeginMenu($"Type: {LeashTypeName(line.Skin)}")) {
                                    foreach(var (typeId, typeName) in LeashTypes)
                                        if(ImGui.MenuItem(typeName, string.Empty, typeId == TypePart(line.Skin)))
                                            line.Skin = KnownSkin(LookKey(typeId, SkinPart(line.Skin), HandlePart(line.Skin)));
                                    ImGui.EndMenu();
                                }
                                if(ImGui.BeginMenu("Handle/Leather")) {
                                    foreach(var (handleName, handleColour) in HandleColors)
                                        if(ImGui.MenuItem(handleName, string.Empty, SameColour(HandlePart(line.Skin), handleColour)))
                                            line.Skin = KnownSkin(LookKey(TypePart(line.Skin), SkinPart(line.Skin), handleColour));
                                    ImGui.EndMenu();
                                }
                                if(ImGui.Selectable("Unclip")) takeOff = line;
                                ImGui.EndPopup();
                            }
                            ImGui.SameLine(0, 3 * scale);
                            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.62f, 0.12f, 0.12f, 0.9f));
                            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.82f, 0.18f, 0.18f, 1f));
                            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.95f, 0.25f, 0.25f, 1f));
                            if(ImGui.Button($"x##off{side}{slot}", new Vector2(height, height))) takeOff = line;
                            ImGui.PopStyleColor(3);
                            if(ImGui.IsItemHovered()) ImGui.SetTooltip($"Unleash {plugin.NameOf(line.Actor)}");
                        }
                    }
                }
                ImGui.EndTable();
            }
            if(takeOff != null) plugin.TakeLeashOff(takeOff);
            // another leash out (as /slappy leash): greyed when all six hands' places are taken - or one's already out
            {
                ImGui.Spacing();
                var full = plugin.leashLines.Count >= LeashesPerHand * 2;
                var addWidth = 140 * scale;
                ImGui.SetCursorPosX(MathF.Max((ImGui.GetWindowContentRegionMax().X - addWidth) / 2, ImGui.GetCursorPosX()));
                ImGui.BeginDisabled(full || plugin.leashCarry);
                if(ImGui.Button("+ Add Leash", new Vector2(addWidth, 0))) plugin.LeashCommand(null);
                ImGui.EndDisabled();
                if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(full ? "Six leashes is all your hands can hold." : plugin.leashCarry ? "You've one out already - clip it on someone." : "Take another leash out (to clip on someone).");
            }
            // dragging: the name under the mouse, the spot it'd go to lit up; let go - moved
            if(dragging != null) {
                var mouse = ImGui.GetMousePos();
                var draw = ImGui.GetForegroundDrawList();
                (int Side, int Slot)? over = null;
                foreach(var (key, (min, max)) in spots)
                    if(mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y) over = key;
                if(over is { } target && spots.TryGetValue(target, out var rect))
                    draw.AddRect(rect.Min, rect.Max, ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.3f, 1f)), 4 * scale, ImDrawFlags.None, 2 * scale);
                draw.AddText(mouse + new Vector2(14, 4) * scale, ImGui.GetColorU32(new Vector4(1, 1, 1, 1)), plugin.NameOf(dragging.Actor));
                if(!ImGui.IsMouseDown(ImGuiMouseButton.Left)) {
                    if(over is { } drop && plugin.leashLines.Contains(dragging)) plugin.MoveLeash(dragging, drop.Side, drop.Slot);
                    dragging = null;
                }
            }
        }
    }

    /// <summary>Every frame (UI): the leashes window opened when someone's first clipped on.</summary>
    private void UpdateLeashWindow() {
        UpdatePoseLeashes();
        var empty = leashLines.Count == 0;
        if(!empty && leashWindowWasEmpty && config.LeashWindow) leashWindow.IsOpen = true;
        leashWindowWasEmpty = empty;
    }

    private bool leashWindowWasEmpty = true;
}
