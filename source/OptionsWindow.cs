using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace GrabbySlappy;

/// <summary>What a piece of clothing turns into when it's taken off (nothing, unless picked) - and its dyes.</summary>
public sealed class UndressPiece {
    public uint Item;        // (the game's item; 0: nothing)
    public byte Dye1, Dye2;  // (the game's dyes; 0: none)
}

// The options window (the cog in the main window's title bar): Undress and Sound.
//   Undress - laid out as Glamourer's equipment list (dyes, item, slot): what each slot becomes once it's "off" - nothing,
//     unless something's picked, with its dyes; and each accessory can go with a piece: off (or swapped) when that piece is.
//     All of it is about YOUR character: it's your own game that takes your clothes off (Undress.cs).
public sealed partial class Plugin {
    // (Glamourer's slots: ears 9, neck 10, wrists 11, right ring 12, left ring 14)
    private static readonly (int Slot, string Name)[] UndressExtras = { (9, "Earrings"), (10, "Necklace"), (11, "Bracelets"), (12, "Right ring"), (14, "Left ring"), (UndressFacewear, "Facewear") };
    private const int UndressFacewear = 100;   // (not one of Glamourer's equipment slots: its "bonus item" - glasses and the like; no dyes)
    // (every row, named and ordered as Glamourer's own equipment list)
    private static readonly (int Slot, string Name)[] UndressRows = {
        (3, "Head"), (4, "Body"), (5, "Hands"), (7, "Legs"), (8, "Feet"), (9, "Ears"), (10, "Neck"), (11, "Wrists"), (12, "Right Ring"), (14, "Left Ring"), (UndressFacewear, "Facewear"),
    };
    private static readonly (int Slot, string Name)[] UndressPieceNames = { (3, "Head"), (4, "Body"), (5, "Hands"), (7, "Legs"), (8, "Feet") };

    /// <summary>The area whose undressing changes this slot (0: none - it stays on). As it comes: clothes with their own area, accessories stay on.</summary>
    private static int UndressGoesWith(Settings config, int slot) =>
        config.UndressWith.TryGetValue(slot, out var picked) ? picked : UndressSlotKnown(slot) ? slot : 0;

    private Dictionary<int, List<(uint Id, string Name)>>? wearables;     // per slot, by name
    private Dictionary<uint, string>? wearableNames;
    private List<(byte Id, string Name, Vector4 Colour)>? dyes;

    /// <summary>The game's clothes per slot and its dyes, read once.</summary>
    private void LoadWearables() {
        if(wearables != null) return;
        var bySlot = new Dictionary<int, List<(uint, string)>>();
        foreach(var (slot, _) in UndressRows) bySlot[slot] = new List<(uint, string)>();
        var names = new Dictionary<uint, string>();
        var dyeList = new List<(byte, string, Vector4)>();
        try {
            foreach(var item in Data.GetExcelSheet<Lumina.Excel.Sheets.Item>()) {
                if(item.RowId == 0 || item.EquipSlotCategory.ValueNullable is not { } category) continue;
                var name = item.Name.ExtractText();
                if(name.Length == 0) continue;
                void Add(int slot) { bySlot[slot].Add((item.RowId, name)); names[item.RowId] = name; }
                if(category.Head == 1) Add(3);
                else if(category.Body == 1) Add(4);
                else if(category.Gloves == 1) Add(5);
                else if(category.Legs == 1) Add(7);
                else if(category.Feet == 1) Add(8);
                else if(category.Ears == 1) Add(9);
                else if(category.Neck == 1) Add(10);
                else if(category.Wrists == 1) Add(11);
                else if(category.FingerR == 1 || category.FingerL == 1) { Add(12); Add(14); }
            }
            // (facewear: its own sheet - kept apart from the items' ids)
            foreach(var glasses in Data.GetExcelSheet<Lumina.Excel.Sheets.Glasses>()) {
                if(glasses.RowId == 0) continue;
                var name = glasses.Name.ExtractText();
                if(name.Length > 0) bySlot[UndressFacewear].Add((glasses.RowId, name));
            }
            foreach(var list in bySlot.Values) list.Sort((a, b) => string.Compare(a.Item2, b.Item2, StringComparison.OrdinalIgnoreCase));
            foreach(var stain in Data.GetExcelSheet<Lumina.Excel.Sheets.Stain>()) {
                if(stain.RowId == 0 || stain.RowId > byte.MaxValue) continue;
                var name = stain.Name.ExtractText();
                if(name.Length == 0) continue;
                var c = stain.Color;
                dyeList.Add(((byte)stain.RowId, name, new Vector4(((c >> 16) & 0xFF) / 255f, ((c >> 8) & 0xFF) / 255f, (c & 0xFF) / 255f, 1f)));
            }
        } catch(Exception ex) {
            Log.Warning($"[undress] the game's clothes couldn't be read: {ex.Message}");
        }
        wearables = bySlot;
        wearableNames = names;
        dyes = dyeList;
    }

    private sealed class OptionsWindow : Window {
        private readonly Plugin plugin;
        private string itemFind = string.Empty, dyeFind = string.Empty;
        private const int MostShown = 250;

        public OptionsWindow(Plugin plugin) : base("Slappy & Grabby - Settings###GrabbySlappyOptions") {
            this.plugin = plugin;
            Flags = ImGuiWindowFlags.AlwaysAutoResize;
        }

        private static float Scale => Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;

        private bool collapseSpots = true;
        private bool selectDps;
        public override void OnOpen() { collapseSpots = true; }

        /// <summary>(/slappy dps) The window up, on its DPS tab.</summary>
        public void ShowDps() { IsOpen = true; selectDps = true; }

        // (GPose: who's picked as the giver / the receiver, and the spot)
        private nint poseGiver, poseReceiver;
        private int poseSpot;

        public override void Draw() {
            var config = plugin.config;
            var changed = false;
            if(ImGui.BeginTabBar("##slappyoptions")) {
                if(ImGui.BeginTabItem("Grab")) { changed |= Grab(config); ImGui.EndTabItem(); }
                if(ImGui.BeginTabItem("Consent")) { changed |= Consent(config); ImGui.EndTabItem(); }
                if(ImGui.BeginTabItem("Undress")) { changed |= Undress(config); ImGui.EndTabItem(); }
                var dpsFlags = selectDps ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
                selectDps = false;
                if(ImGui.BeginTabItem("DPS", dpsFlags)) { changed |= Dps(config); ImGui.EndTabItem(); }
                if(ImGui.BeginTabItem("Walking")) { changed |= Walking(config); ImGui.EndTabItem(); }
                if(ImGui.BeginTabItem("Sound")) { changed |= Sound(config); ImGui.EndTabItem(); }
                ImGui.EndTabBar();
            }
            if(changed) plugin.Save();
        }

        // ---------------------------------------------------------------- consent

        private static bool Consent(Settings config) {
            ImGui.TextUnformatted("Default consent setting for everyone");
            ImGui.TextDisabled("Ticked: allowed without asking. Used for anyone you haven't set anything for yet.");
            ImGui.Spacing();
            var changed = ImGui.Checkbox("Hands##defconsent", ref config.DefHandsOk);
            changed |= ImGui.Checkbox("Leash##defconsent", ref config.DefLeashOk);
            changed |= ImGui.Checkbox("Carry##defconsent", ref config.DefCarryOk);
            changed |= ImGui.Checkbox("Kiss##defconsent", ref config.DefKissOk);
            changed |= ImGui.Checkbox("Undress##defconsent", ref config.DefUndressOk);
            changed |= ImGui.Checkbox("DPS##defconsent", ref config.DefDpsOk);
            changed |= ImGui.Checkbox("Touch##defconsent", ref config.DefTouchOk);
            return changed;
        }

        // ---------------------------------------------------------------- grabbing

        private static bool Grab(Settings config) {
            var changed = ImGui.Checkbox("Crouch and kneel to reach##grabcrouch", ref config.GrabCrouchOn);
            ImGui.SameLine();
            ImGui.TextColored(new System.Numerics.Vector4(1f, 0.25f, 0.25f, 1f), "(Experimental)");
            ImGui.TextDisabled("A grab too low or too far for the arms: the body steps in, crouches\nor goes down on its knees to get there.");
            changed |= ImGui.Checkbox("Crouch and kneel to kiss##kisscrouch", ref config.KissCrouch);
            changed |= ImGui.Checkbox("Walk over to grab someone out of reach##grabapproach", ref config.GrabApproach);
            return changed;
        }

        // ---------------------------------------------------------------- DPS (the dynamic penetration system)

        // (the order they're listed in)
        private static readonly int[] DpsOrder = { 0, 2, 1 };

        private bool Dps(Settings config) {
            var changed = false;
            ImGui.Spacing();
            if(SelfLalafell) {
                // (none of it for a Lalafell: nothing to set up, nothing shown)
                plugin.dpsPicking = -1;
                plugin.dpsPropOn = false;
                ImGui.TextDisabled("The dynamic penetration system isn't available to Lalafell.");
                return false;
            }
            changed |= ImGui.Checkbox("Dynamic penetration system##dps", ref config.DpsOn);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Target a pair and type /slappy pussy, /slappy butthole (or ass) or /slappy mouth: the shaft bends to go in at\nthat spot of theirs, and on along the way in. The same command again, or walking away, stops it.\nThey're asked first, unless they ticked DPS for you. Needs a body with shaft bones.");
            ImGui.SameLine(0, 16 * Scale);
            changed |= ImGui.Checkbox("Show my spots##dps", ref config.DpsShowSpots);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("A spot's three points drawn on you - start, middle, end - while its settings are open below.");
            ImGui.Spacing();
            ImGui.TextColored(new Vector4(1f, 0.6f, 0.85f, 1f), "Your spots");
            ImGui.Separator();
            ImGui.TextDisabled("Set up as they come - open one to change it. Your pairs get them.");
            ImGui.Spacing();
            var width = 160 * Scale;
            var collapse = collapseSpots;
            collapseSpots = false;
            foreach(var i in DpsOrder) {
                var name = char.ToUpperInvariant(DpsNames[i][0]) + DpsNames[i][1..];
                if(collapse) ImGui.SetNextItemOpen(false);   // (closed whenever the window's opened)
                if(!ImGui.CollapsingHeader($"{name}###dpshole{i}")) continue;
                plugin.dpsShowMask |= 1 << i;   // (open: its points are shown on you)
                var hole = plugin.MyHole(i);
                ImGui.Indent();
                var picking = plugin.dpsPicking == i;
                if(ImGui.Button(picking ? $"Click it on you... (Esc)###dpsset{i}" : $"Click where it is###dpsset{i}", new Vector2(190 * Scale, 0)))
                    plugin.dpsPicking = picking ? -1 : i;
                if(ImGui.IsItemHovered()) ImGui.SetTooltip($"Then click your {DpsNames[i]} on your own character: its start is put there.");
                ImGui.SameLine();
                if(ImGui.Button($"Clear##dpsclear{i}")) { config.DpsHoles![i] = DpsDefault(i); hole = config.DpsHoles[i]; changed = true; }
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("Back to how it comes.");

                // the start: the opening
                ImGui.TextColored(new Vector4(0.8f, 0.8f, 0.8f, 1f), "Start (the opening)");
                ImGui.SetNextItemWidth(width);
                var centimetres = hole.InOut * 100;
                if(ImGui.SliderFloat($"In / out##dps{i}", ref centimetres, -5f, 5f, "%.1f cm")) { hole.InOut = centimetres / 100; changed = true; }
                ImGui.SetNextItemWidth(width);
                changed |= ImGui.SliderFloat($"Tilt up / down##dps{i}", ref hole.Tilt, -45f, 45f, "%.0f deg");
                ImGui.SetNextItemWidth(width);
                changed |= ImGui.SliderFloat($"Turn left / right##dps{i}", ref hole.Turn, -45f, 45f, "%.0f deg");

                // the middle: as deep as it goes - past it, it's pushed into itself
                ImGui.TextColored(new Vector4(0.8f, 0.8f, 0.8f, 1f), "Middle (as deep as it goes - past it, it's pushed into itself)");
                ImGui.SetNextItemWidth(width);
                var along = hole.MidAlong * 100;
                if(ImGui.SliderFloat($"How far to the end##dpsmid{i}", ref along, 5f, 95f, "%.0f%%")) { hole.MidAlong = along / 100; changed = true; }
                var off = hole.Mid * 100;
                ImGui.SetNextItemWidth(width);
                if(ImGui.SliderFloat($"Left / right##dpsmid{i}", ref off.X, -15f, 15f, "%.1f cm")) { hole.Mid = off / 100; changed = true; }
                ImGui.SetNextItemWidth(width);
                if(ImGui.SliderFloat($"Up / down##dpsmid{i}", ref off.Y, -15f, 15f, "%.1f cm")) { hole.Mid = off / 100; changed = true; }
                ImGui.SetNextItemWidth(width);
                if(ImGui.SliderFloat($"Forward / back##dpsmid{i}", ref off.Z, -15f, 15f, "%.1f cm")) { hole.Mid = off / 100; changed = true; }

                // the end: where inside the body it heads for
                ImGui.TextColored(new Vector4(0.8f, 0.8f, 0.8f, 1f), i == 2 ? "End (where it heads for - from the neck)" : "End (where it heads for - from the spine's middle)");
                var by = hole.Inside * 100;
                ImGui.SetNextItemWidth(width);
                if(ImGui.SliderFloat($"Left / right##dpsin{i}", ref by.X, -15f, 15f, "%.1f cm")) { hole.Inside = by / 100; changed = true; }
                ImGui.SetNextItemWidth(width);
                if(ImGui.SliderFloat($"Up / down##dpsin{i}", ref by.Y, -25f, 25f, "%.1f cm")) { hole.Inside = by / 100; changed = true; }
                ImGui.SetNextItemWidth(width);
                if(ImGui.SliderFloat($"Forward / back##dpsin{i}", ref by.Z, -20f, 20f, "%.1f cm")) { hole.Inside = by / 100; changed = true; }
                ImGui.Unindent();
                ImGui.Spacing();
            }
            changed |= DpsProp(config);
            // with your target: yours into theirs (top), theirs into yours (bottom) - the same as the commands
            ImGui.Spacing();
            ImGui.TextColored(new Vector4(1f, 0.6f, 0.85f, 1f), "With your target");
            ImGui.Separator();
            for(var role = 0; role < 2; role++) {
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(role == 0 ? "Top" : "Bot");
                if(ImGui.IsItemHovered()) ImGui.SetTooltip(role == 0 ? "Yours into your target's - /slappy top <spot>" : "Your target's into yours - /slappy bot <spot>");
                foreach(var i in DpsOrder) {
                    ImGui.SameLine(i == DpsOrder[0] ? 50 * Scale : 0);
                    if(ImGui.Button($"{char.ToUpperInvariant(DpsNames[i][0]) + DpsNames[i][1..]}##dpsgo{role}{i}", new Vector2(90 * Scale, 0))) plugin.DpsCommand(i, role == 1);
                }
            }
            if(ImGui.Button("Stop##dpsstop", new Vector2(70 * Scale, 0))) plugin.DpsStopAll();
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Ends it - yours, and anyone's with you. Also: /slappy stop, or walking 5 m away.");
            ImGui.SameLine();
            ImGui.TextDisabled("Target a pair first. They're asked, unless they ticked DPS for you.");
            DpsPose();
            return changed;
        }

        /// <summary>GPose: givers and receivers picked by hand - any number of givers on a receiver, a giver a receiver too.</summary>
        private void DpsPose() {
            ImGui.Spacing();
            ImGui.TextColored(new Vector4(1f, 0.6f, 0.85f, 1f), "GPose");
            ImGui.Separator();
            if(!Client.IsGPosing) { ImGui.TextDisabled("In GPose, who gives and who receives is picked here."); return; }
            var actors = plugin.DpsPoseActors();
            if(actors.Count < 2) { ImGui.TextDisabled("Two characters are needed in GPose."); return; }
            string NameOfActor(nint a) { foreach(var (address, name) in actors) if(address == a) return name; return "..."; }
            void Pick(string label, ref nint picked) {
                // (the eye: that one targeted in GPose - to see who's who)
                var known = picked != 0 && NameOfActor(picked) != "...";
                if(!known) ImGui.BeginDisabled();
                ImGui.PushFont(Dalamud.Interface.UiBuilder.IconFont);
                var look = ImGui.Button($"{Dalamud.Interface.FontAwesomeExtensions.ToIconString(Dalamud.Interface.FontAwesomeIcon.Eye)}##eye{label}");
                ImGui.PopFont();
                if(!known) ImGui.EndDisabled();
                if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("Target them in GPose.");
                if(look && known) plugin.DpsPoseTarget(picked);
                ImGui.SameLine();
                ImGui.SetNextItemWidth(190 * Scale);
                if(!ImGui.BeginCombo(label, NameOfActor(picked))) return;
                foreach(var (address, name) in actors) if(ImGui.Selectable($"{name}##{address}", address == picked)) picked = address;
                ImGui.EndCombo();
            }
            Pick("Giver##dpspose", ref poseGiver);
            Pick("Receiver##dpspose", ref poseReceiver);
            ImGui.SetNextItemWidth(190 * Scale);
            if(ImGui.BeginCombo("Spot##dpspose", DpsNames[Math.Clamp(poseSpot, 0, 2)])) {
                foreach(var i in DpsOrder) if(ImGui.Selectable(DpsNames[i], i == poseSpot)) poseSpot = i;
                ImGui.EndCombo();
            }
            var ok = poseGiver != 0 && poseReceiver != 0 && poseGiver != poseReceiver && NameOfActor(poseGiver) != "..." && NameOfActor(poseReceiver) != "...";
            if(!ok) ImGui.BeginDisabled();
            if(ImGui.Button("Add##dpspose", new Vector2(90 * Scale, 0))) plugin.DpsPoseAdd(poseGiver, poseReceiver, poseSpot);
            if(!ok) ImGui.EndDisabled();
            if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("The giver's goes into the receiver's spot. A receiver can take several givers, and a giver can be\nsomeone else's receiver too - a giver's own goes to one place at a time (adding again moves it).");
            ImGui.SameLine();
            if(ImGui.Button("Clear all##dpspose")) plugin.dpsPose.Clear();
            var remove = -1;
            for(var i = 0; i < plugin.dpsPose.Count; i++) {
                var (giver, receiver, spot) = plugin.dpsPose[i];
                if(ImGui.SmallButton($"x##dpsposex{i}")) remove = i;
                ImGui.SameLine();
                ImGui.TextUnformatted($"{NameOfActor(giver)}  ->  {NameOfActor(receiver)}'s {DpsNames[spot]}");
            }
            if(remove >= 0) plugin.dpsPose.RemoveAt(remove);
        }

        /// <summary>The test prop: shown or not, and where it stands.</summary>
        private bool DpsProp(Settings config) {
            var changed = false;
            ImGui.Spacing();
            ImGui.TextColored(new Vector4(1f, 0.6f, 0.85f, 1f), "Test prop");
            ImGui.Separator();
            ImGui.Checkbox("Show the prop##dpsprop", ref plugin.dpsPropOn);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("A shaft of its own in front of you, on your screen only - moved with the sliders, bent into the spot picked.");
            ImGui.SameLine(0, 16 * Scale);
            ImGui.SetNextItemWidth(140 * Scale);
            var into = plugin.dpsPropHole;
            if(ImGui.BeginCombo("Into##dpsprop", into is >= 0 and <= 2 ? DpsNames[into] : "nothing (straight)")) {
                if(ImGui.Selectable("nothing (straight)", into < 0)) plugin.dpsPropHole = -1;
                // (a spot picked: the prop put where it stands for it, as it comes)
                for(var i = 0; i < 3; i++) if(ImGui.Selectable(DpsNames[i], into == i)) plugin.DpsPropPlaceFor(i);
                ImGui.EndCombo();
            }
            if(!plugin.dpsPropOn) return changed;
            var width = 220 * Scale;
            ImGui.SetNextItemWidth(width); ImGui.SliderFloat("In front / behind (m)##dpsprop", ref plugin.DpsPropFar, -1.2f, 1.2f, "%.3f");
            ImGui.SetNextItemWidth(width); ImGui.SliderFloat("Height (m)##dpsprop", ref plugin.DpsPropHigh, 0f, 2.2f, "%.3f");
            ImGui.SetNextItemWidth(width); ImGui.SliderFloat("Left / right (m)##dpsprop", ref plugin.DpsPropSide, -0.6f, 0.6f, "%.3f");
            ImGui.SetNextItemWidth(width); ImGui.SliderFloat("Tilt (deg)##dpsprop", ref plugin.DpsPropTilt, -90f, 90f, "%.0f");
            ImGui.SetNextItemWidth(width); ImGui.SliderFloat("Turn (deg)##dpsprop", ref plugin.DpsPropTurn, -180f, 180f, "%.0f");
            ImGui.SetNextItemWidth(width); ImGui.SliderFloat("Size##dpsprop", ref plugin.DpsPropSize, 0.5f, 2.5f, "%.2f");
            ImGui.TextDisabled("Ctrl + click a slider to type a number.");
            return changed;
        }

        // ---------------------------------------------------------------- Sound

        // ---- walking: how you follow a pair
        private static bool Walking(Settings config) {
            var changed = ImGui.Checkbox("Delayed random following", ref config.DelayedFollowing);
            var hovered = ImGui.IsItemHovered();
            ImGui.SameLine();
            ImGui.TextColored(new System.Numerics.Vector4(1f, 0.25f, 0.25f, 1f), "(Experimental)");
            hovered |= ImGui.IsItemHovered();
            if(hovered) ImGui.SetTooltip("Following a pair by the hand, you set off, turn and stop a beat after they do\n(as late as set below, a little more or less each time) - same path, same place beside them.\nOnly how your own character follows - a pair needn't have it on.");
            ImGui.BeginDisabled(!config.DelayedFollowing);
            ImGui.SetNextItemWidth(220 * Scale);
            var late = Math.Clamp(config.DelayedFollowSeconds, 0.05f, 1f);
            if(ImGui.SliderFloat("How late##walk", ref late, 0.05f, 1f, "%.2f s")) { config.DelayedFollowSeconds = Math.Clamp(late, 0.05f, 1f); changed = true; }
            if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("About how far behind them you move - it varies a little around this by itself.\nCtrl + click to type a number.");
            ImGui.EndDisabled();
            ImGui.TextDisabled("To try out: by the hand only, not on a leash.");
            return changed;
        }

        private static bool Sound(Settings config) {
            var changed = false;
            ImGui.Spacing();
            changed |= ImGui.Checkbox("Sounds##snd", ref config.Sounds);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Slaps, the leash's chain rattles, clicks and pops.");
            if(!config.Sounds) ImGui.BeginDisabled();
            ImGui.SetNextItemWidth(220 * Scale);
            var percent = (int)MathF.Round(config.SoundVolume * 100);
            if(ImGui.SliderInt("Volume##snd", ref percent, 0, 200, "%d%%")) { config.SoundVolume = percent / 100f; changed = true; }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("On top of the game's own sound effects volume.");
            ImGui.SetNextItemWidth(220 * Scale);
            var meters = (int)MathF.Round(config.SoundDistance);
            if(ImGui.SliderInt("Distance##snd", ref meters, 5, 35, "%d m")) { config.SoundDistance = meters; changed = true; }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("How far from your camera sounds can still be heard - they fade with distance and are silent beyond this.");
            changed |= ImGui.Checkbox("Mute while tabbed out##snd", ref config.SoundsMutedTabbedOut);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("No sounds while the game isn't the window in front.");
            if(!config.Sounds) ImGui.EndDisabled();
            return changed;
        }

        // ---------------------------------------------------------------- Undress

        private bool Undress(Settings config) {
            var changed = false;
            plugin.LoadWearables();
            ImGui.Spacing();
            ImGui.TextDisabled("Your own character: what each slot becomes when it's taken off (through Glamourer).");
            ImGui.Spacing();
            var style = ImGui.GetStyle();
            var square = ImGui.GetFrameHeight();
            var itemWidth = 300 * Scale;
            var labelWidth = 90 * Scale;
            foreach(var (slot, name) in UndressRows) {
                config.UndressAs.TryGetValue(slot, out var piece);
                var nothing = piece == null || piece.Item == 0;
                // the two dyes (facewear has none)
                if(slot == UndressFacewear) ImGui.Dummy(new Vector2(square * 2 + style.ItemInnerSpacing.X, square));
                else {
                    if(DyeSquare($"##dye1{slot}", piece?.Dye1 ?? 0, nothing, square, out var dye1)) { PieceFor(config, slot).Dye1 = dye1; changed = true; }
                    ImGui.SameLine(0, style.ItemInnerSpacing.X);
                    if(DyeSquare($"##dye2{slot}", piece?.Dye2 ?? 0, nothing, square, out var dye2)) { PieceFor(config, slot).Dye2 = dye2; changed = true; }
                }
                // the item
                ImGui.SameLine(0, style.ItemInnerSpacing.X);
                ImGui.SetNextItemWidth(itemWidth);
                if(ItemCombo(slot, piece?.Item ?? 0, out var item)) {
                    if(item == 0) config.UndressAs.Remove(slot);
                    else PieceFor(config, slot).Item = item;
                    changed = true;
                }
                // the slot's name (as Glamourer's: a small plate)
                ImGui.SameLine(0, style.ItemInnerSpacing.X);
                ImGui.BeginDisabled();
                ImGui.Button($"{name}##slot{slot}", new Vector2(labelWidth, 0));
                ImGui.EndDisabled();
                // what it comes off with (a piece of clothing: itself, unless picked otherwise; an accessory: stays on)
                {
                    var goesWith = UndressGoesWith(config, slot);
                    ImGui.SameLine(0, style.ItemSpacing.X);
                    ImGui.SetNextItemWidth(150 * Scale);
                    if(ImGui.BeginCombo($"##with{slot}", goesWith == 0 ? "Stays on" : $"Off with {PieceName(goesWith)}")) {
                        if(ImGui.Selectable("Stays on", goesWith == 0)) { SetGoesWith(config, slot, 0); changed = true; }
                        foreach(var (pieceSlot, pieceName) in UndressPieceNames)
                            if(ImGui.Selectable($"Off with {pieceName}", goesWith == pieceSlot)) { SetGoesWith(config, slot, pieceSlot); changed = true; }
                        ImGui.EndCombo();
                    }
                    if(ImGui.IsItemHovered()) ImGui.SetTooltip("Which area's undressing changes this slot.");
                }
            }
            ImGui.Spacing();
            if(ImGui.Button("Get dressed again")) plugin.RedressCommand();
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Same as /slappy redress: what you wore before the first piece came off, back on.");
            ImGui.SameLine();
            if(ImGui.Button("Redress target")) plugin.RedressTargetCommand();
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Same as /slappy dress target: your target (a pair) is asked to put back on what they wore before it came off.\nIt's their game that does it - they're asked first, unless they've ticked Undress for you.");
            return changed;
        }

        /// <summary>A dye as Glamourer shows it: a square of its colour - click: pick one (with a search), right-click: none.</summary>
        private bool DyeSquare(string id, byte current, bool disabled, float size, out byte picked) {
            picked = current;
            var done = false;
            var colour = new Vector4(0.13f, 0.13f, 0.13f, 1f);
            var shown = "No dye";
            if(current != 0 && plugin.dyes != null) foreach(var d in plugin.dyes) if(d.Id == current) { colour = d.Colour; shown = d.Name; break; }
            if(disabled) ImGui.BeginDisabled();
            if(ImGui.ColorButton(id, colour, ImGuiColorEditFlags.NoTooltip, new Vector2(size, size))) { dyeFind = string.Empty; ImGui.OpenPopup(id + "pick"); }
            if(disabled) ImGui.EndDisabled();
            else {
                if(ImGui.IsItemHovered()) ImGui.SetTooltip(shown);
                if(current != 0 && ImGui.IsItemClicked(ImGuiMouseButton.Right)) { picked = 0; done = true; }
            }
            if(ImGui.BeginPopup(id + "pick")) {
                if(ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
                ImGui.SetNextItemWidth(220 * Scale);
                ImGui.InputTextWithHint("##finddye", "Search...", ref dyeFind, 32);
                if(ImGui.BeginChild("##dyelist", new Vector2(220 * Scale, 300 * Scale), false)) {
                    if(ImGui.Selectable("No dye", current == 0)) { picked = 0; done = true; ImGui.CloseCurrentPopup(); }
                    if(plugin.dyes != null) {
                        var swatch = ImGui.GetTextLineHeight();
                        foreach(var (dye, name, dyeColour) in plugin.dyes) {
                            if(dyeFind.Length > 0 && !name.Contains(dyeFind, StringComparison.OrdinalIgnoreCase)) continue;
                            ImGui.ColorButton($"##sw{dye}", dyeColour, ImGuiColorEditFlags.NoTooltip, new Vector2(swatch, swatch));
                            ImGui.SameLine();
                            if(ImGui.Selectable($"{name}##{dye}", dye == current)) { picked = dye; done = true; ImGui.CloseCurrentPopup(); }
                        }
                    }
                }
                ImGui.EndChild();
                ImGui.EndPopup();
            }
            return done;
        }

        /// <summary>(Kept only when it isn't the slot's default.)</summary>
        private static void SetGoesWith(Settings config, int slot, int with_) {
            if(with_ == (UndressSlotKnown(slot) ? slot : 0)) config.UndressWith.Remove(slot);
            else config.UndressWith[slot] = with_;
        }

        private static UndressPiece PieceFor(Settings config, int slot) {
            if(!config.UndressAs.TryGetValue(slot, out var piece) || piece == null) config.UndressAs[slot] = piece = new UndressPiece();
            return piece;
        }

        private static string PieceName(int slot) {
            foreach(var (s, name) in UndressPieceNames) if(s == slot) return name;
            return "Stays on";
        }

        /// <summary>A piece's clothes to pick from, with a search box.</summary>
        private bool ItemCombo(int slot, uint current, out uint picked) {
            picked = current;
            var done = false;
            var shown = current == 0 ? "Nothing" : $"Item {current}";
            if(current != 0 && slot == UndressFacewear) {
                if(plugin.wearables != null && plugin.wearables.TryGetValue(slot, out var faces)) foreach(var (id, name) in faces) if(id == current) { shown = name; break; }
            } else if(current != 0 && plugin.wearableNames != null && plugin.wearableNames.TryGetValue(current, out var n)) shown = n;
            if(!ImGui.BeginCombo($"##item{slot}", shown, ImGuiComboFlags.HeightLarge)) {
                if(current != 0 && ImGui.IsItemClicked(ImGuiMouseButton.Right)) { picked = 0; return true; }
                return false;
            }
            if(ImGui.IsWindowAppearing()) { itemFind = string.Empty; ImGui.SetKeyboardFocusHere(); }
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##finditem", "Search...", ref itemFind, 64);
            if(ImGui.Selectable("Nothing", current == 0)) { picked = 0; done = true; }
            var count = 0;
            if(plugin.wearables != null && plugin.wearables.TryGetValue(slot, out var list)) {
                foreach(var (id, name) in list) {
                    if(itemFind.Length > 0 && !name.Contains(itemFind, StringComparison.OrdinalIgnoreCase)) continue;
                    if(++count > MostShown) { ImGui.TextDisabled("... more - type to narrow it down"); break; }
                    if(ImGui.Selectable($"{name}##{id}", id == current)) { picked = id; done = true; }
                }
            }
            ImGui.EndCombo();
            return done;
        }
    }
}
