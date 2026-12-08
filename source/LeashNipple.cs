using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace GrabbySlappy;

// The nipple chain's clamps: where on the breasts they go. Ctrl held over the breasts of someone on your nipple chain: a
// little dot on their skin under the mouse (and its mirror on the other breast) - click, or hold and drag it about: the
// clamps go there. Kept as a spot on the skin (its rest-pose place on the left breast, the right one mirrored), so they
// stay on it as the breasts move - and the others in sync see them there too.
public sealed partial class Plugin {
    private readonly List<(Vector3 Model, Vector3 Normal, ZoneKind Kind)> nippleScratch = new();
    private readonly List<SkinVertex> nippleWhich = new();
    private readonly Dictionary<(nint Actor, Vector3 Spot), (SkinCloud Cloud, int Left, int Right)> nippleVertexCache = new();
    private LeashLine? nippleDragging;
    private bool nippleMouseWas;

    /// <summary>The leash line of one holding someone - yours or a pair's (null: none, or the carried one).</summary>
    private LeashLine? LeashLineFor(nint holder, nint leashed) {
        if(leashed == 0) return null;
        if(PoseLeashLine(holder, leashed) is { } posed) return posed;   // (GPose: one put between the two there)
        if(SelfActor() is { } me && me.Address == holder) return LeashLineOf(leashed);
        if(RemoteFor(holder) is { } remote) foreach(var line in remote.LeashLines) if(line.Actor == leashed) return line;
        return null;
    }

    /// <summary>The skin points a clamp spot is on: the left breast's nearest to it, and its mirror on the right.</summary>
    private bool NippleVertices(nint actor, Vector3 rest, out SkinCloud cloud, out int left, out int right) {
        left = right = -1;
        cloud = null!;
        RequestSkin(actor);
        if(!skins.TryGetValue(actor, out var c) || !c.Done) return false;
        cloud = c;
        if(nippleVertexCache.TryGetValue((actor, rest), out var known) && known.Cloud == c) {
            left = known.Left; right = known.Right;
            return left >= 0 && right >= 0;
        }
        var best = float.MaxValue;
        foreach(var v in c.Vertices) {
            if(v.Kind != ZoneKind.Breasts || !v.PartBone.EndsWith("_l", StringComparison.Ordinal)) continue;
            var d = Vector3.DistanceSquared(v.Rest, rest);
            if(d < best) { best = d; left = v.Index; }
        }
        right = left >= 0 ? MirroredVertex(c, left) : -1;
        if(nippleVertexCache.Count > 64) nippleVertexCache.Clear();
        nippleVertexCache[(actor, rest)] = (c, left, right);
        return left >= 0 && right >= 0;
    }

    /// <summary>A clamp's place now (world: 0 left, 1 right) on its spot on the skin, a little out of it, and its way out.</summary>
    private unsafe bool NippleSpotNow(nint actor, Vector3 rest, int side, out Vector3 point, out Vector3 outWay, float? outBy = null) {
        point = outWay = default;
        if(!NippleVertices(actor, rest, out var cloud, out var left, out var right)) return false;
        var pose = Pose(actor, out _);
        if(pose == null || !Root(actor, out var at, out var turn, out var scale)) return false;
        if(!SkinPointNow(BodyFor(actor), pose, cloud, cloud.Vertices[side == 0 ? left : right], out var model, out var normal)) return false;
        var n = SafeNormal(normal, Vector3.UnitZ);
        point = at + Vector3.Transform((model + n * (outBy ?? config.LeashNippleSkinOut)) * scale, turn);
        outWay = SafeNormal(Vector3.Transform(n, turn), Vector3.UnitZ);
        return float.IsFinite(point.X);
    }

    /// <summary>A clamp's place: on its picked spot if it has one, else on the breast's tip (its bones).</summary>
    private bool NippleEnd(nint holder, nint leashed, int side, out Vector3 point, out Vector3 outWay) {
        var line = LeashLineFor(holder, leashed);
        var more = line?.NippleOut ?? 0;   // (this one's own: Ctrl + the wheel over their breasts)
        if(line?.NippleRest is { } rest && NippleSpotNow(leashed, rest, side, out point, out outWay, TuneFor(holder).NippleOut + more)) return true;
        if(!NipplePoint(leashed, side, out point, out outWay)) return false;
        point += outWay * more;
        return true;
    }

    /// <summary>Ctrl over the breasts of one on your nipple chain - or, carrying a nipple chain, of someone in reach: the
    /// dot, and clicking / dragging it (carried: the click picks the spot and clips it on there - the hand reaching to
    /// their chest). True: the mouse is this's (a press on the dot - not a grab).</summary>
    private unsafe bool UpdateNippleSpot() {
        nippleWheelHover = false;
        var down = (GetAsyncKeyState(0x01) & 0x8000) != 0;
        var pressed = down && !nippleMouseWas;
        nippleMouseWas = down;
        var lines = new List<LeashLine>();
        foreach(var line in leashLines) if(TypePart(line.Skin) == "nipple" && ObjectAlive(line.Actor)) lines.Add(line);
        var carried = leashCarry && TypePart(leashCarrySkin) == "nipple" && (leashReachTo == 0 || leashReachClipped);
        var io = ImGui.GetIO();
        var ctrl = io.KeyCtrl || (GetAsyncKeyState(0x11) & 0x8000) != 0;
        // (let go, Ctrl up, or the leash gone: the clamps stay where they were put)
        if(nippleDragging != null && (!down || !ctrl || !lines.Contains(nippleDragging))) {
            if(lines.Contains(nippleDragging) && nippleDragging.NippleRest is { } placed && NippleSpotNow(nippleDragging.Actor, placed, 0, out var clampAt, out _))
                PlaySound("clip_click", clampAt, 0.6f, 0.75f);
            Log.Warning($"[leash] nipple clamps placed on {NameOf(nippleDragging.Actor)}");
            nippleDragging = null;
            return down;   // (the button still down: not a grab starting under it)
        }
        if((lines.Count == 0 && !carried) || !ctrl || typingNow || Client.IsGPosing || Objects.LocalPlayer is not { } self) return false;
        if(io.WantCaptureMouse && !grabOverlayUp) return false;   // (over a window - not our own see-through one, up while Ctrl's held)
        if(!CameraPosition(out var camera)) return false;
        var mouse = ImGui.GetMousePos();
        // whose breasts: theirs on your nipple chain - and, carrying one, whoever in reach the mouse is on
        var who = new List<(nint Actor, LeashLine? Line)>();
        foreach(var line in lines) who.Add((line.Actor, line));
        if(carried && nippleDragging == null)
            foreach(var obj in Objects) {
                if(obj.Address == self.Address || obj is not Dalamud.Game.ClientState.Objects.Types.ICharacter || LeashLineOf(obj.Address) != null) continue;
                if(obj.ObjectKind is not (Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc or Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc or
                    Dalamud.Game.ClientState.Objects.Enums.ObjectKind.BattleNpc)) continue;
                if(Horizontal(obj.Position - self.Position).Length() > config.LeashReach || !Allowed(obj) || !Leashable(obj)) continue;
                if(BodyUnderMouse(obj.Address, mouse) > 1.5f) continue;
                who.Add((obj.Address, null));
            }
        var wide = 40 * ImGuiHelpers.GlobalScale;
        // the breast skin points near the mouse - of the front layer (not the far side), the nearest the mouse
        var candidates = new List<(nint Actor, LeashLine? Line, SkinCloud Cloud, SkinVertex V, float Depth, float Distance)>();
        var nearest = float.MaxValue;
        foreach(var (actor, line) in who) {
            RequestSkin(actor);
            if(!skins.TryGetValue(actor, out var cloud) || !cloud.Done || !Root(actor, out var at, out var turn, out var scale)) continue;
            if(!SkinNow(actor, cloud, nippleScratch, only: ZoneKind.Breasts, which: nippleWhich)) continue;
            for(var i = 0; i < nippleScratch.Count; i++) {
                var world = at + Vector3.Transform(nippleScratch[i].Model * scale, turn);
                if(!GameGui.WorldToScreen(world, out var screen)) continue;
                var distance = Vector2.Distance(mouse, screen);
                if(distance >= wide) continue;
                var depth = Vector3.Distance(camera, world);
                nearest = MathF.Min(nearest, depth);
                candidates.Add((actor, line, cloud, nippleWhich[i], depth, distance));
            }
        }
        (nint Actor, LeashLine? Line, SkinCloud Cloud, SkinVertex V)? pick = null;
        var best = float.MaxValue;
        foreach(var c in candidates)
            if(c.Depth <= nearest + 0.035f && c.Distance < best) { best = c.Distance; pick = (c.Actor, c.Line, c.Cloud, c.V); }
        if(nippleDragging != null && pick is { } other && other.Line != nippleDragging) pick = null;   // (dragging: only on theirs)
        if(pick is not { } hit) return nippleDragging != null;
        // its spot as kept: on the left breast (picked on the right: its mirror there)
        var leftIndex = hit.V.PartBone.EndsWith("_l", StringComparison.Ordinal) ? hit.V.Index : MirroredVertex(hit.Cloud, hit.V.Index);
        if(leftIndex < 0) return nippleDragging != null;
        var rest = hit.Cloud.Vertices[leftIndex].Rest;
        if(hit.Line != null) {
            nippleWheelHover = true;   // (the camera's zoom kept by the leash's wheel code: over their breasts too)
            if(io.MouseWheel == 0 && (DateTime.UtcNow - leashWheelAt).TotalSeconds > 0.5) KeepCameraZoom(true);
            // Ctrl + the wheel: the clamps further out of the skin / in closer (this one's own - not the leash's length)
            if(io.MouseWheel != 0) {
                hit.Line.NippleOut = Math.Clamp(hit.Line.NippleOut + MathF.Sign(io.MouseWheel) * 0.002f, -0.03f, 0.06f);
                leashWheelAt = DateTime.UtcNow;   // (the camera's zoom put back meanwhile - the game zooms on the wheel too)
                KeepCameraZoom(false);
                return true;
            }
            if(pressed) nippleDragging = hit.Line;
            if(nippleDragging == hit.Line) hit.Line.NippleRest = rest;   // (dragged: the clamps follow the dot)
        } else if(pressed) {
            // carried: this spot - and clipped on there (the hand reaching to their chest)
            nipplePicked = (hit.Actor, rest);
            StartLeashReach(hit.Actor);
            if(leashReachTo != hit.Actor) nipplePicked = null;   // (too far after all)
            return true;
        }
        // the dots: under the mouse, and its mirror
        var draw = ImGui.GetForegroundDrawList();
        var r = 4.5f * ImGuiHelpers.GlobalScale;
        for(var side = 0; side < 2; side++) {
            if(!NippleSpotNow(hit.Actor, rest, side, out var spot, out _, 0f) || !GameGui.WorldToScreen(spot, out var onScreen)) continue;
            var mine = hit.V.PartBone.EndsWith(side == 0 ? "_l" : "_r", StringComparison.Ordinal);
            draw.AddCircleFilled(onScreen, mine ? r : r * 0.8f, mine ? 0xE0FFFFFF : 0x90FFFFFF);
            draw.AddCircle(onScreen, mine ? r : r * 0.8f, 0xC0000000, 16, 1.5f);
        }
        return pressed || nippleDragging != null;
    }

    /// <summary>Carrying a nipple chain: the spot picked for its clamps on whoever it's being clipped on (null: the tips).</summary>
    private (nint Actor, Vector3 Spot)? nipplePicked;
    private bool nippleWheelHover;   // (this frame: Ctrl over the breasts of one on your nipple chain - the wheel's theirs)
}
