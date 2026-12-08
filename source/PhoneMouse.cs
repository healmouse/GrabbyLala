using System;
using System.Runtime.InteropServices;

namespace GrabbySlappy;

// Selfie: the right mouse button kept from the game - dragging with it turned the camera AND turned you to face where it
// looks (your back to the phone). Left drag still turns the camera. Done on the game window's messages (a subclass, as
// the game reads its mouse from them - it's how ImGui windows keep the mouse from it too): a right press in Selfie isn't
// passed on, nor its release, nor "right held" on mouse moves meanwhile. Only a press that started in Selfie is kept -
// one held from before goes through as it was (its release too: the game never thinks it's still held).
public sealed partial class Plugin {
    private delegate nint SubclassProc(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint window, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint window, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint window, uint message, nint wParam, nint lParam);

    private const uint WmMouseMove = 0x0200, WmRButtonDown = 0x0204, WmRButtonUp = 0x0205, WmRButtonDblClk = 0x0206, WmMouseWheel = 0x020A;
    private static int crouchWheel;          // (the wheel's turns, in 120ths, with the crouch key held - Crouch.cs)
    private static volatile bool crouchWheelWanted;
    private static int phoneWheel;           // (the wheel's turns, in 120ths, since the phone last took them)
    private static volatile bool phoneWheelWanted;   // (the phone camera's up: the wheel is its zoom)

    /// <summary>Wheel notches since last asked (+: away from you - zoom in).</summary>
    private static float TakePhoneWheel() => System.Threading.Interlocked.Exchange(ref phoneWheel, 0) / 120f;
    private const nint MkRButton = 0x0002;
    private const nuint PhoneMouseId = 0x534C4150;   // ("SLAP")

    // (static: if it couldn't be taken off the window on unload, it's kept alive passing everything on - never a call into
    // freed code)
    private static SubclassProc? phoneMouseProc;
    private static nint phoneMouseWindow;
    private static volatile bool rightKeptFromGame;   // (a right press swallowed: its moves / release are too)
    private static volatile bool selfieMouseBlock;     // (set by the UI: Selfie up)
    private static int phoneRightClicks;               // (right clicks kept from the game in Selfie, not yet taken)

    /// <summary>(The game's main thread - it owns the window) the subclass put on once.</summary>
    private unsafe void EnsurePhoneMouse() {
        if(phoneMouseProc != null) return;
        try {
            var framework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance();
            var window = framework != null && framework->GameWindow != null ? framework->GameWindow->WindowHandle : 0;
            if(window == 0) return;
            var proc = new SubclassProc(PhoneMouseDetour);
            if(!SetWindowSubclass(window, proc, PhoneMouseId, 0)) { Log.Warning("[phone] couldn't watch the mouse"); phoneMouseProc = proc; return; }
            phoneMouseProc = proc;
            phoneMouseWindow = window;
        } catch(Exception ex) {
            Log.Warning($"[phone] couldn't watch the mouse ({ex.Message})");
            phoneMouseProc = new SubclassProc(PhoneMouseDetour);   // (not tried again)
        }
    }

    private void StopPhoneMouse() {
        selfieMouseBlock = false;
        if(phoneMouseProc == null || phoneMouseWindow == 0) return;
        var proc = phoneMouseProc;
        var window = phoneMouseWindow;
        try {
            // (taken off on the thread that put it on - the game's main one)
            var task = Framework.RunOnFrameworkThread(() => RemoveWindowSubclass(window, proc, PhoneMouseId));
            if(task.Wait(2000) && task.Result) { phoneMouseWindow = 0; phoneMouseProc = null; rightKeptFromGame = false; return; }
        } catch(Exception ex) { Log.Warning($"[phone] mouse watch: {ex.Message}"); }
        // (couldn't take it off: kept alive - it only passes things on now)
        GCHandle.Alloc(proc);
        Log.Warning("[phone] the mouse watch couldn't be taken off - left passing everything on");
    }

    private static nint PhoneMouseDetour(nint window, uint message, nint wParam, nint lParam, nuint id, nuint data) {
        try {
            switch(message) {
                case WmRButtonDown or WmRButtonDblClk when selfieMouseBlock:
                    rightKeptFromGame = true;
                    System.Threading.Interlocked.Increment(ref phoneRightClicks);   // (a right click in Selfie: the phone to the other hand)
                    return 0;
                case WmRButtonDown or WmRButtonDblClk:
                    rightKeptFromGame = false;   // (a press the game gets: its release is the game's too)
                    break;
                case WmRButtonUp when rightKeptFromGame:
                    rightKeptFromGame = false;
                    return 0;
                case WmMouseWheel when crouchWheelWanted:   // (the crouch key held: the wheel's the crouch's - and not the camera's)
                    System.Threading.Interlocked.Add(ref crouchWheel, (short)(((long)wParam >> 16) & 0xFFFF));
                    return 0;
                case WmMouseWheel when phoneWheelWanted:
                    System.Threading.Interlocked.Add(ref phoneWheel, (short)(((long)wParam >> 16) & 0xFFFF));
                    break;
                case WmMouseMove when rightKeptFromGame:
                    wParam &= ~MkRButton;
                    break;
            }
        } catch(Exception) { }
        return DefSubclassProc(window, message, wParam, lParam);
    }
}
