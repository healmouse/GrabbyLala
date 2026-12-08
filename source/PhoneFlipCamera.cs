using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace GrabbySlappy;

// (Experimental - Dev: "Camera follows flips") The selfie camera set by hand, right before the frame's drawn: on the
// phone, looking at your face, and "up" the way your chest's up - so it rolls and goes over with you (a backflip, a
// cartwheel), which the game's own camera never does (its horizon's always level, it stops short of straight up / down).
// The game's view is written over: the scene camera's place, what it looks at, its up and its view matrix (and the
// render camera's). Which way round the game builds its view matrix is checked against its own first - if ours doesn't
// match it, nothing's written (and it says so once).
public sealed partial class Plugin {
    private int flipCameraHanded;   // 0: not checked yet, 1: right-handed, 2: left-handed, -1: didn't match - off
    private int flipCameraLogged;

    // (written where the game builds the camera's view for the frame - the scene camera's "update render", its 5th
    // virtual function: our place / look / up go in before it, our matrix over what it made after)
    private unsafe delegate void UpdateRenderDelegate(nint camera);
    private Dalamud.Hooking.Hook<UpdateRenderDelegate>? updateRenderHook;
    private bool updateRenderHookFailed;

    private unsafe void EnsureFlipCameraHook() {
        if(updateRenderHook != null || updateRenderHookFailed || !config.PhoneFlipCamera) return;
        try {
            var manager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
            if(manager == null || manager->CurrentCamera == null) return;
            var table = *(nint**)manager->CurrentCamera;
            if(table == null || table[4] == 0) return;
            updateRenderHook = Interop.HookFromAddress<UpdateRenderDelegate>(table[4], UpdateRenderDetour);
            updateRenderHook.Enable();
            Log.Warning("[phone] flip camera hooked");
        } catch(Exception ex) {
            updateRenderHookFailed = true;
            Log.Warning($"[phone] flip camera couldn't hook ({ex.Message})");
        }
    }

    private void StopFlipCameraHook() {
        updateRenderHook?.Disable();
        updateRenderHook?.Dispose();
        updateRenderHook = null;
    }

    private unsafe void UpdateRenderDetour(nint camera) {
        var ours = false;
        Matrix4x4 matrix = default;
        try { ours = FlipCameraView(camera, out matrix); }
        catch(Exception ex) { Log.Warning($"[phone] flip camera: {ex.Message}"); }
        updateRenderHook!.Original(camera);
        if(!ours || flipCameraLogged >= 2) return;
        // (a couple of looks at what the game made of it - for working out its view)
        try {
            flipCameraLogged++;
            var c = (byte*)camera;
            var v = *(Matrix4x4*)(c + 0xA0);
            var render = *(byte**)(c + 0xE0);
            var rv = render != null ? *(Matrix4x4*)(render + 0x10) : default;
            Log.Warning(FormattableString.Invariant($"[phone] flip camera after: pos {*(Vector3*)(c + 0x50)} look {*(Vector3*)(c + 0x80)} up {*(Vector3*)(c + 0x90)} view {v} render {rv} origin {(render != null ? *(Vector3*)(render + 0x90) : default)}"));
        } catch(Exception) { }
    }

    /// <summary>(Before the game builds the view) our place / look / up put on the camera - and the matrix for after.</summary>
    private unsafe bool FlipCameraView(nint cameraAddress, out Matrix4x4 matrix) {
        matrix = default;
        if(!config.PhoneFlipCamera || !phoneUp || phoneCam != 0 || !myPhoneKnown || flipCameraHanded < 0) return false;
        if(!float.IsFinite(myPhoneAt.X) || !float.IsFinite(myFaceAt.X) || !float.IsFinite(myChestUp.X)) return false;
        var manager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
        if(manager == null || (nint)manager->CurrentCamera != cameraAddress) return false;
        var camera = (byte*)cameraAddress;
        ref var position = ref *(Vector3*)(camera + 0x50);
        ref var lookAt = ref *(Vector3*)(camera + 0x80);
        ref var up = ref *(Vector3*)(camera + 0x90);
        ref var view = ref *(Matrix4x4*)(camera + 0xA0);
        if(flipCameraHanded == 0) {
            flipCameraHanded = 1;
            Log.Warning(FormattableString.Invariant($"[phone] flip camera before: pos {position} look {lookAt} up {up} view {view}"));
        }
        // the view: on the phone (moved off it as set), at your face, up as the phone's top is (as a phone camera's is - it
        // turns with the hand: over in a flip, round in a cartwheel; never along the view, as the chest's up could be)
        var toward = SafeNormal(myFaceAt - myPhoneAt, -Vector3.UnitZ);
        var top = myPhoneUp;
        var chestUp = SafeNormal(top - toward * Vector3.Dot(top, toward), Vector3.UnitY);
        var right = Vector3.Cross(toward, chestUp);
        var scale = myBodyScale;
        var shift = (chestUp * config.PhoneCamUp + right * config.PhoneCamSide * MyPhoneMirror) * scale;
        var at = myPhoneAt + toward * config.PhoneCamToward * scale + shift;
        var target = myFaceAt + shift;
        if((target - at).LengthSquared() < 1e-6f) return false;
        matrix = Matrix4x4.CreateLookAt(at, target, chestUp);
        position = at;
        lookAt = target;
        up = chestUp;
        return true;
    }
}
