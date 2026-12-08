using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using SceneLight = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Light;
using RenderShape = FFXIVClientStructs.FFXIV.Client.Graphics.Render.LightShape;

namespace GrabbySlappy;

// The phone's light: a light only you see (made on your own game, nothing sent), on the phone while its camera's up -
// your face lit in a selfie like a phone screen / ring light (Back: like its flash, lighting what's in front). Made with
// the game's own light maker (FFXIVClientStructs' Light.Create and its named fields), set up as Brio sets up the lights
// it spawns (GPL-3);
// moved with the phone every frame; removed when the camera's down ("Me" or put away - between areas and in gpose too)
// and when the plugin unloads.
public sealed partial class Plugin {
    private bool phoneLightFailed;
    private nint phoneLight, phoneLightTable;

    /// <summary>(UI, every frame the phone's camera is up) The light out in front of the lens, toward what it looks at.</summary>
    private unsafe void PlacePhoneLight(Vector3 toward) {
        if(!config.PhoneLight || !CameraAt(out var lens)) { RemovePhoneLight(); return; }
        if(phoneLight == 0 && !MakePhoneLight()) return;
        try {
            if(*(nint*)phoneLight != phoneLightTable) { phoneLight = 0; return; }   // (not a light any more - the game cleared it)
            var light = (SceneLight*)phoneLight;
            var scale = MathF.Max(myBodyScale, 0.1f);
            // (a little out from the lens toward the face - the phone's screen; not on the hand holding it)
            var at = lens + SafeNormal(toward, Vector3.UnitZ) * Math.Clamp(config.PhoneLightOut, 0f, 0.5f) * scale;
            if(!float.IsFinite(at.X) || !float.IsFinite(at.Y) || !float.IsFinite(at.Z)) return;
            light->Position = at;
            var render = light->RenderLight;
            if(render != null) {
                var colour = config.PhoneLightColour * MathF.Max(config.PhoneLightBrightness, 0f) * 4f;
                *(Vector4*)((byte*)render + 0x28) = new Vector4(colour, 1f);   // (its colour x brightness: ClientStructs' own field there isn't public)
                render->Range = Math.Clamp(config.PhoneLightRange, 0.1f, 10f) * scale;
            }
            light->UpdateRender();
            light->UpdateCulling();
            light->UpdateMaterials();
        } catch(Exception ex) {
            phoneLightFailed = true;
            phoneLight = 0;
            Log.Warning($"[phone] light: {ex.Message} - off till the plugin reloads");
        }
    }

    private static unsafe bool CameraAt(out Vector3 at) {
        at = default;
        var manager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
        if(manager == null || manager->CurrentCamera == null) return false;
        at = (Vector3)((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)manager->CurrentCamera)->Position;
        return float.IsFinite(at.X) && float.IsFinite(at.Y) && float.IsFinite(at.Z);
    }

    private unsafe bool MakePhoneLight() {
        if(phoneLightFailed) return false;
        try {
            var light = SceneLight.Create(RenderShape.PointLight, default(ReadOnlySpan<byte>), null);
            if(light == null) { phoneLightFailed = true; Log.Warning("[phone] the game made no light - the light's off"); return false; }
            phoneLight = (nint)light;
            phoneLightTable = *(nint*)light;
            var render = light->RenderLight;
            if(render != null) {
                render->LightShape = RenderShape.PointLight;
                *(nint*)&render->Transform = (nint)(&light->Position);
                render->LightFlags = FFXIVClientStructs.FFXIV.Client.Graphics.Render.LightFlags.SpecularHighlights;   // (no shadows of its own)
                render->FalloffType = (FFXIVClientStructs.FFXIV.Client.Graphics.Render.LightFalloffType)1;
                render->FalloffFactor = 1f;
                render->ShadowPlaneNear = 0.01f;
                render->ShadowPlaneFar = 17f;
                render->CharacterShadowRange = 0f;
            }
            Log.Debug("[phone] light on");
            return true;
        } catch(Exception ex) {
            phoneLightFailed = true;
            phoneLight = 0;
            Log.Warning($"[phone] couldn't make the light ({ex.Message}) - it's off");
            return false;
        }
    }

    private unsafe void RemovePhoneLight() {
        if(phoneLight == 0) return;
        var light = (SceneLight*)phoneLight;
        phoneLight = 0;
        try {
            if(*(nint*)light != phoneLightTable) return;   // (already gone)
            light->CleanupRender();
            light->Dtor(1);   // (and freed)
            Log.Debug("[phone] light off");
        } catch(Exception ex) {
            phoneLightFailed = true;
            Log.Warning($"[phone] removing the light: {ex.Message}");
        }
    }

    /// <summary>The torch: a round button left of the faces' bar - click: the phone's light on / off; right click: how
    /// bright, how far it reaches, where, its colour.</summary>
    private void DrawTorchButton(Vector2 rowAt, float rowWidth, float facesWidth) {
        var scale = ImGuiHelpers.GlobalScale;
        var size = 30 * scale;
        // (just left of the faces' bar - it's centred over the row; the same height)
        var at = new Vector2(rowAt.X + (rowWidth - facesWidth) / 2 - size - 6 * scale, rowAt.Y - size - 6 * scale);
        ImGui.SetNextWindowPos(at, ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(size, size), ImGuiCond.Always);
        ImGui.SetNextWindowBgAlpha(0.35f);
        var flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing |
                    ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoNav;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, size / 2);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(3 * scale, 3 * scale));
        if(ImGui.Begin("##slappytorch", flags)) {
            var button = ImGui.GetContentRegionAvail();
            var corner = ImGui.GetCursorScreenPos();
            var on = config.PhoneLight && !phoneLightFailed;
            if(ImGui.InvisibleButton("##torch", button)) { config.PhoneLight = !config.PhoneLight; Save(); }
            var hovered = ImGui.IsItemHovered();
            var held = ImGui.IsItemActive();
            if(ImGui.IsItemClicked(ImGuiMouseButton.Right)) ImGui.OpenPopup("##phonelightset");
            var draw = ImGui.GetWindowDrawList();
            var centre = corner + button / 2;
            var r = MathF.Min(button.X, button.Y) / 2;
            var case4 = new Vector4(config.PhoneCaseColor ?? new Vector3(1f, 0.74545455f, 0.9884299f), 1);
            var fill = on ? new Vector4(case4.X * 0.8f, case4.Y * 0.8f, case4.Z * 0.8f, 1)
                          : ImGui.GetStyle().Colors[(int)(held ? ImGuiCol.ButtonActive : hovered ? ImGuiCol.ButtonHovered : ImGuiCol.Button)];
            draw.AddCircleFilled(centre, r, ImGui.GetColorU32(fill), 32);
            DrawTorchIcon(draw, centre, r * 0.78f, on);
            if(hovered) ImGui.SetTooltip(phoneLightFailed
                ? "The torch couldn't be made on this game version - it's off."
                : $"Torch {(on ? "on" : "off")} - a light on the phone in Selfie / Back, lighting your face (only you see it).\nRight click: how bright, how far, its colour.");
            if(ImGui.BeginPopup("##phonelightset")) {
                var changed = false;
                ImGui.SetNextItemWidth(160 * scale);
                changed |= ImGui.SliderFloat("Brightness##plb", ref config.PhoneLightBrightness, 0f, 1.5f, "%.2f");
                ImGui.SetNextItemWidth(160 * scale);
                changed |= ImGui.SliderFloat("Reach##plr", ref config.PhoneLightRange, 0.3f, 5f, "%.2f m");
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("How far the light reaches (times your character's size).");
                ImGui.SetNextItemWidth(160 * scale);
                changed |= ImGui.SliderFloat("Out from the lens##plo", ref config.PhoneLightOut, 0f, 0.5f, "%.2f m");
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("Moved from the camera toward your face (Back: the way it looks) - more: less on the hand holding it.");
                var colour = config.PhoneLightColour;
                if(ImGui.ColorEdit3("Colour##plc", ref colour, ImGuiColorEditFlags.NoInputs)) { config.PhoneLightColour = colour; changed = true; }
                if(ImGui.Button("Reset##plreset")) {
                    var d = new Settings();
                    config.PhoneLightBrightness = d.PhoneLightBrightness;
                    config.PhoneLightRange = d.PhoneLightRange;
                    config.PhoneLightOut = d.PhoneLightOut;
                    config.PhoneLightColour = d.PhoneLightColour;
                    changed = true;
                }
                if(changed) Save();
                ImGui.EndPopup();
            }
        }
        ImGui.End();
        ImGui.PopStyleVar(2);
    }

    /// <summary>A torch drawn tipped over to the upper right: its handle, the wider head, and (on) its beam.</summary>
    private static void DrawTorchIcon(ImDrawListPtr draw, Vector2 centre, float r, bool on) {
        // (drawn pointing up in its own frame, x right / y down, in units of r - then turned 45 degrees clockwise)
        var turn = MathF.PI / 4;
        float c = MathF.Cos(turn), s = MathF.Sin(turn);
        Vector2 P(float x, float y) => centre + new Vector2(x * c - y * s, x * s + y * c) * r;
        var ink = ImGui.GetColorU32(on ? new Vector4(1f, 1f, 1f, 1f) : ImGui.GetStyle().Colors[(int)ImGuiCol.Text]);
        var beam = ImGui.GetColorU32(new Vector4(1f, 0.93f, 0.55f, 1f));
        // the handle, with a little switch on it
        draw.AddQuadFilled(P(-0.17f, 0.02f), P(0.17f, 0.02f), P(0.17f, 0.62f), P(-0.17f, 0.62f), ink);
        // the head: wider toward the front, and its rim
        draw.AddQuadFilled(P(-0.17f, 0.04f), P(0.17f, 0.04f), P(0.32f, -0.24f), P(-0.32f, -0.24f), ink);
        draw.AddQuadFilled(P(-0.36f, -0.24f), P(0.36f, -0.24f), P(0.36f, -0.34f), P(-0.36f, -0.34f), ink);
        var dark = ImGui.GetColorU32(new Vector4(0, 0, 0, 0.45f));
        draw.AddQuadFilled(P(-0.06f, 0.16f), P(0.06f, 0.16f), P(0.06f, 0.3f), P(-0.06f, 0.3f), dark);
        if(!on) return;
        var thick = MathF.Max(1.5f, r * 0.09f);
        draw.AddLine(P(-0.32f, -0.48f), P(-0.52f, -0.78f), beam, thick);
        draw.AddLine(P(0f, -0.5f), P(0f, -0.86f), beam, thick);
        draw.AddLine(P(0.32f, -0.48f), P(0.52f, -0.78f), beam, thick);
    }
}
