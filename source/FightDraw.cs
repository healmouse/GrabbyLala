using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace GrabbySlappy;

// The fight on screen: the health bars over the fighters' heads, the numbers that float up off a hit, the fight bar
// (the moves - movable, like the phone's bars), the invite and the knocked-out prompt.
public sealed partial class Plugin {
    private Vector2? fightBarDrag;

    private void DrawFight(double now) {
        if(Objects.LocalPlayer is not { } self) return;
        if(FightActive) {
            DrawFightBarOver(self.Address, fightMe, now, true);
            if(fightDummyOn && testClone != 0) DrawFightBarOver(testClone, fightDummy, now, false);
            foreach(var (ident, remote) in fightByIdent)
                if(fightGroup.ContainsKey(ident) && remote.Fight.In) DrawFightBarOver(remote.Owner, remote.Fight, now, false);
        }
        DrawFightNumbers(now);
        if(GameGui.GameUiHidden) return;
        if(fightOn && !fightMe.Down && fightLeaveAt < 0) DrawFightBar(now);
        else fightBlockButton = false;
        if(fightMe.Down) DrawKnockedOut(now);
    }

    /// <summary>Where a fighter's head is on screen (as posed this frame - on the floor too).</summary>
    private bool FightHeadOnScreen(nint actor, FightSide side, double now, float above, out Vector2 at) {
        at = default;
        Vector3 head;
        if(now - side.HeadAt < 0.5) head = side.Head;
        else if(Root(actor, out var root, out _, out var size)) head = root + Vector3.UnitY * 1.6f * size.Y;
        else return false;
        return GameGui.WorldToScreen(head + Vector3.UnitY * above, out at);
    }

    private void DrawFightBarOver(nint actor, FightSide side, double now, bool mine) {
        if(actor == 0 || !FightHeadOnScreen(actor, side, now, 0.34f, out var at)) return;
        var scale = ImGuiHelpers.GlobalScale;
        var draw = ImGui.GetForegroundDrawList();
        var size = new Vector2(96, 9) * scale;
        var min = at - new Vector2(size.X / 2, size.Y);
        var max = min + size;
        var share = Math.Clamp(side.Hp / (float)FightMaxHp, 0f, 1f);
        draw.AddRectFilled(min - new Vector2(1, 1), max + new Vector2(1, 1), 0xD0000000, 3 * scale);
        // (green, through yellow, to red as it empties)
        var colour = ImGui.GetColorU32(new Vector4(Math.Clamp(2 - 2 * share, 0, 1) * 0.9f + 0.1f, Math.Clamp(2 * share, 0, 1) * 0.8f, 0.15f, 1f));
        if(share > 0) draw.AddRectFilled(min, new Vector2(min.X + size.X * share, max.Y), colour, 2 * scale);
        if(mine) draw.AddRect(min - new Vector2(1, 1), max + new Vector2(1, 1), 0xFFFFFFFF, 3 * scale);
        var tag = side.Down ? "KO" : side.Stagger ? "Staggered" : side.Block ? "Block" : string.Empty;
        var text = tag.Length > 0 ? $"{side.Hp}  {tag}" : side.Hp.ToString();
        var textSize = ImGui.CalcTextSize(text);
        var textAt = new Vector2(at.X - textSize.X / 2, min.Y - textSize.Y - 2 * scale);
        draw.AddText(textAt + new Vector2(1, 1), 0xE0000000, text);
        draw.AddText(textAt, side.Down ? 0xFF6060FF : side.Stagger ? 0xFF40C0FF : 0xFFFFFFFF, text);
    }

    private void DrawFightNumbers(double now) {
        if(fightNumbers.Count == 0) return;
        var draw = ImGui.GetForegroundDrawList();
        var scale = ImGuiHelpers.GlobalScale;
        foreach(var (actor, text, colour, at, size) in fightNumbers) {
            var age = (float)(now - at);
            if(age < 0 || age > 1.1f) continue;
            FightSide? side = null;
            if(Objects.LocalPlayer is { } self && self.Address == actor) side = fightMe;
            else if(actor == testClone && actor != 0) side = fightDummy;
            else if(RemoteFor(actor) is { } remote) side = remote.Fight;
            if(side == null || !FightHeadOnScreen(actor, side, now, 0.62f, out var screen)) continue;
            var textSize = ImGui.CalcTextSize(text);
            // (up and a little out, quick at first; gone in the last third)
            var rise = (1 - MathF.Pow(1 - age / 1.1f, 2)) * 46 * scale * size;
            var drawAt = new Vector2(screen.X - textSize.X / 2 + ((actor.GetHashCode() ^ text.GetHashCode()) % 17 - 8) * scale, screen.Y - rise);
            var alpha = (uint)(Math.Clamp((1.1f - age) / 0.35f, 0f, 1f) * 255);
            draw.AddText(drawAt + new Vector2(1, 1), alpha << 24, text);
            draw.AddText(drawAt, (colour & 0x00FFFFFF) | (alpha << 24), text);
        }
    }

    // ---------------------------------------------------------------- the fight bar

    private void DrawFightBar(double now) {
        var viewport = ImGui.GetMainViewport();
        var scale = ImGuiHelpers.GlobalScale;
        var style = ImGui.GetStyle();
        var button = new Vector2(62, 62) * scale;
        var small = new Vector2(24 * scale, button.Y);
        var bar = new Vector2(button.X * 6 + small.X * 2 + style.ItemSpacing.X * 7 + style.WindowPadding.X * 2, button.Y + style.WindowPadding.Y * 2);
        var barAt = fightBarDrag ?? (config.FightBarAt is { } set ? viewport.Pos + set * viewport.Size
            : viewport.Pos + new Vector2((viewport.Size.X - bar.X) / 2, viewport.Size.Y * 0.74f));
        barAt = Vector2.Clamp(barAt, viewport.Pos, viewport.Pos + viewport.Size - bar);
        ImGui.SetNextWindowPos(barAt, ImGuiCond.Always);
        ImGui.SetNextWindowSize(bar, ImGuiCond.Always);
        ImGui.SetNextWindowBgAlpha(0.4f);
        var flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing |
                    ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoNav;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 10 * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 8 * scale);
        if(ImGui.Begin("##slappyfight", flags)) {
            // the handle: drag it to move the bar (double-click: back to where it starts)
            ImGui.PushFont(Dalamud.Interface.UiBuilder.IconFont);
            ImGui.Button(Dalamud.Interface.FontAwesomeExtensions.ToIconString(Dalamud.Interface.FontAwesomeIcon.ArrowsAlt) + "##fightmove", small);
            ImGui.PopFont();
            if(ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 0)) {
                fightBarDrag = (fightBarDrag ?? barAt) + ImGui.GetIO().MouseDelta;
            } else if(fightBarDrag is { } dropped) {
                fightBarDrag = null;
                config.FightBarAt = (Vector2.Clamp(dropped, viewport.Pos, viewport.Pos + viewport.Size - bar) - viewport.Pos) / viewport.Size;
                Save();
            }
            if(ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) { fightBarDrag = null; config.FightBarAt = null; Save(); }
            if(ImGui.IsItemHovered() && !ImGui.IsItemActive()) ImGui.SetTooltip("Drag to move the fight bar. Double-click: back to the bottom middle.");

            var blockHeld = false;
            for(var i = 0; i < 6; i++) {
                ImGui.SameLine();
                var pressed = FightButton(i, button, now, out var held);
                if(i == FightBlock) blockHeld = held;
                else if(pressed) FightUse(i);
            }
            fightBlockButton = blockHeld;

            ImGui.SameLine();
            if(ImGui.Button("X##fightleave", small)) FightEnd("you left the fight.");
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Leave the fight (also: /slappy fight leave).");
        }
        ImGui.End();
        ImGui.PopStyleVar(2);
    }

    /// <summary>One of the bar's buttons: what it is, its key, and its cooldown wiping off it.</summary>
    private bool FightButton(int which, Vector2 size, double now, out bool held) {
        var scale = ImGuiHelpers.GlobalScale;
        var pressed = ImGui.InvisibleButton($"##fightbutton{which}", size);
        held = ImGui.IsItemActive();
        var hovered = ImGui.IsItemHovered();
        Vector2 min = ImGui.GetItemRectMin(), max = ImGui.GetItemRectMax();
        var draw = ImGui.GetWindowDrawList();
        var cooldown = which < FightMoves.Length ? FightMoves[which].Cooldown : which == FightHeal ? FightHealCooldown : 0f;
        var left = which < 5 ? (float)Math.Max(0, fightReadyAt[which] - now) : 0f;
        var off = FightCantAct || (which < FightHeal && fightMe.Block);
        var on = which == FightBlock && fightMe.Block;
        var back = on ? 0xFF906030u : held && !off ? 0xFF505050u : hovered && !off ? 0xFF3C3C3Cu : 0xFF282828u;
        draw.AddRectFilled(min, max, back, 8 * scale);
        draw.AddRect(min, max, on ? 0xFFFFC080u : 0xFF707070u, 8 * scale);
        var ink = off ? 0xFF808080u : 0xFFFFFFFFu;
        if(which == FightHeal) {
            // a green +
            var centre = (min + max) / 2 + new Vector2(0, 3 * scale);
            float arm = 15 * scale, thick = 5 * scale;
            var green = off ? 0xFF407040u : 0xFF50E050u;
            draw.AddRectFilled(centre - new Vector2(arm, thick), centre + new Vector2(arm, thick), green, 2 * scale);
            draw.AddRectFilled(centre - new Vector2(thick, arm), centre + new Vector2(thick, arm), green, 2 * scale);
        } else {
            var name = which == FightBlock ? "Block" : FightMoves[which].Name;
            var lines = name.Split(' ');
            var lineHeight = ImGui.GetTextLineHeight();
            var top = (min.Y + max.Y) / 2 - lineHeight * lines.Length / 2 + 5 * scale;
            for(var l = 0; l < lines.Length; l++) {
                var width = ImGui.CalcTextSize(lines[l]).X;
                draw.AddText(new Vector2((min.X + max.X - width) / 2, top + l * lineHeight), ink, lines[l]);
            }
        }
        // its key, top left
        draw.AddText(min + new Vector2(5, 2) * scale, 0xFF60D0FFu, FightKeyNames[which]);
        // the cooldown: a shade wiping down off it, and the seconds left
        if(left > 0 && cooldown > 0) {
            var share = Math.Clamp(left / cooldown, 0f, 1f);
            draw.AddRectFilled(new Vector2(min.X, max.Y - (max.Y - min.Y) * share), max, 0xB0000000, 8 * scale);
            if(cooldown >= 1) {
                var seconds = left >= 10 ? MathF.Ceiling(left).ToString("0") : left.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
                var width = ImGui.CalcTextSize(seconds).X;
                draw.AddText(new Vector2((min.X + max.X - width) / 2, max.Y - ImGui.GetTextLineHeight() - 3 * scale), 0xFFFFFFFFu, seconds);
            }
        }
        if(hovered) {
            if(which == FightHeal) ImGui.SetTooltip($"Heal [{FightKeyNames[which]}]\n+{FightHealBy} health - every {FightHealCooldown:0} s.");
            else if(which == FightBlock) ImGui.SetTooltip($"Block [{FightKeyNames[which]}] - hold it\nHits do much less and can't stagger you. No attacking while you block.");
            else {
                var move = FightMoves[which];
                ImGui.SetTooltip($"{move.Name} [{FightKeyNames[which]}]\n{move.Damage} damage - every {move.Cooldown:0.#} s." +
                    (move.Stagger > 0 ? $"\n{move.Stagger * 100:0}% to stagger: no moving or attacking for {FightStaggerTime:0} s." : string.Empty));
            }
        }
        return pressed && !off;
    }

    // ---------------------------------------------------------------- prompts

    /// <summary>A pair's invite waiting: accept (you're in their fight) or deny.</summary>
    private void UpdateFightAsk(double now) {
        if(fightAsking.Length == 0) return;
        if(!remotes.TryGetValue(fightAsking, out var remote) || remote.Owner == 0 || now - fightAskedAt > 30 || !remote.Fight.In) { fightAsking = string.Empty; return; }
        // (one question at a time: hands, the leash, undressing - then this)
        if(handsAsking.Length > 0 || leashAsking.Length > 0 || undressAsking != null) return;
        var name = NameOf(remote.Owner);
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.Pos + viewport.Size / 2, ImGuiCond.Always, new Vector2(0.5f, 0.5f));
        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse;
        if(!ImGui.Begin("##fightprompt", flags)) { ImGui.End(); return; }
        ImGui.TextColored(new Vector4(1f, 0.6f, 0.85f, 1f), name);
        ImGui.SameLine(0, 4);
        ImGui.TextUnformatted("wants to fight you - punches and kicks, a silly minigame (keys 1-5 and F while it lasts).");
        ImGui.Spacing();
        var width = 120 * ImGuiHelpers.GlobalScale;
        var row = width * 2 + ImGui.GetStyle().ItemSpacing.X;
        var free = ImGui.GetContentRegionAvail().X - row;
        if(free > 0) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + free / 2);
        if(ImGui.Button("Fight!", new Vector2(width, 0))) {
            if(IdentOf(remote.Owner) is { Length: > 0 } ident) {
                if(!fightOn) FightStart();
                fightGone.Remove(ident);
                FightAdd(ident, now);
                Chat.Print($"[Slappy & Grabby] you're fighting {name}! Keys 1-5 and F, or the fight bar. /slappy fight leave ends it for you.");
            }
            fightAsking = string.Empty;
        }
        ImGui.SameLine();
        if(ImGui.Button("No", new Vector2(width, 0))) {
            fightDenied[fightAsking] = DateTime.UtcNow.AddSeconds(15);
            fightAsking = string.Empty;
        }
        ImGui.End();
    }

    /// <summary>Knocked out: nothing to do but get up - once the wait's over.</summary>
    private void DrawKnockedOut(double now) {
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.Pos + viewport.Size * new Vector2(0.5f, 0.42f), ImGuiCond.Always, new Vector2(0.5f, 0.5f));
        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse;
        if(!ImGui.Begin("##fightdown", flags)) { ImGui.End(); return; }
        ImGui.TextColored(new Vector4(1f, 0.35f, 0.35f, 1f), "Knocked out!");
        ImGui.TextUnformatted("Getting up ends the fight for you.");
        ImGui.Spacing();
        var wait = fightReviveAt - now;
        var width = 200 * ImGuiHelpers.GlobalScale;
        if(wait > 0) {
            ImGui.BeginDisabled();
            ImGui.Button($"Get up ({Math.Ceiling(wait):0})###fightrevive", new Vector2(width, 0));
            ImGui.EndDisabled();
        } else if(ImGui.Button("Get up###fightrevive", new Vector2(width, 0))) FightRevive();
        ImGui.End();
    }
}
