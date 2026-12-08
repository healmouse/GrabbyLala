using System.Collections.Generic;
using Dalamud.Game.ClientState.Keys;

namespace GrabbySlappy;

// Key settings can be combos: Alt + Shift + L, or just Alt + Shift. Stored in the same int as before - the low byte
// is the key (0: modifiers only), these bits the modifiers that go with it. An old single key (Alt, L...) still reads
// the same.
public sealed partial class Plugin {
    internal const int ComboCtrl = 0x100, ComboShift = 0x200, ComboAlt = 0x400, ComboMods = ComboCtrl | ComboShift | ComboAlt;

    private static int ModFlag(VirtualKey key) => key switch {
        VirtualKey.CONTROL or VirtualKey.LCONTROL or VirtualKey.RCONTROL => ComboCtrl,
        VirtualKey.SHIFT or VirtualKey.LSHIFT or VirtualKey.RSHIFT => ComboShift,
        VirtualKey.MENU or VirtualKey.LMENU or VirtualKey.RMENU => ComboAlt,
        _ => 0,
    };

    /// <summary>The modifiers a combo needs, and its key (0: none) - an old single modifier key counted as a modifier.</summary>
    private static (int Mods, VirtualKey Key) SplitCombo(int combo) {
        var key = (VirtualKey)(combo & 0xFF);
        var mods = combo & ComboMods;
        if(ModFlag(key) is var flag and not 0) { mods |= flag; key = 0; }
        return (mods, key);
    }

    private static int ModsDown() =>
        (KeyDown(VirtualKey.CONTROL) ? ComboCtrl : 0) | (KeyDown(VirtualKey.SHIFT) ? ComboShift : 0) | (KeyDown(VirtualKey.MENU) ? ComboAlt : 0);

    /// <summary>The combo held now: all its modifiers and its key down (others may be down too) - never while you're
    /// typing (the chat box, or any text field): the keys are the text's then.</summary>
    private static bool keysOff;   // (the wrong job, the wrong HUD layout, the weapon out: no key of ours - KeyConditions.cs)

    internal static bool ComboDown(int combo) {
        if(combo == 0 || typingNow || keysOff) return false;
        var (mods, key) = SplitCombo(combo);
        if((ModsDown() & mods) != mods) return false;
        return key == 0 ? mods != 0 : KeyDown(key);
    }

    internal static string ComboLabel(int combo) {
        if(combo == 0) return "Not set";
        var (mods, key) = SplitCombo(combo);
        var parts = new List<string>();
        if((mods & ComboCtrl) != 0) parts.Add("Ctrl");
        if((mods & ComboShift) != 0) parts.Add("Shift");
        if((mods & ComboAlt) != 0) parts.Add("Alt");
        if(key != 0) parts.Add(KeyLabel(key));
        return string.Join(" + ", parts);
    }

    // ---- typing: the game's chat box (or any text field of its), or one of ours / another plugin's
    private static bool typingNow;

    /// <summary>Every frame (UI, first): whether you're typing somewhere.</summary>
    private static unsafe void UpdateTyping() {
        var typing = false;
        try {
            if(Dalamud.Bindings.ImGui.ImGui.GetIO().WantTextInput) typing = true;
            var atk = FFXIVClientStructs.FFXIV.Client.UI.RaptureAtkModule.Instance();
            if(!typing && atk != null && atk->AtkModule.IsTextInputActive()) typing = true;
        } catch(System.Exception) { }
        typingNow = typing;
    }

    // ---- hold or toggle: a toggle key is pressed once on, once off
    private sealed class KeyMode { public bool Was, On; }
    private readonly KeyMode holdHandsMode = new();

    /// <summary>The key's on now: held (hold), or pressed on and not off again yet (toggle).</summary>
    private bool KeyOn(KeyMode mode, int combo, bool toggle) {
        var down = combo != 0 && CapturingKey == 0 && ComboDown(combo);
        if(!toggle) { mode.On = false; mode.Was = down; return down; }
        if(down && !mode.Was) mode.On = !mode.On;
        mode.Was = down;
        if(combo == 0) mode.On = false;
        return mode.On;
    }

    // ---- setting one: hold the keys - a key with the modifiers held sets it at once; only modifiers: set when let go
    private int captureMods;

    /// <summary>While a key setting is being set: the combo so far ("Alt + Shift + ..."), or the one chosen (Done).</summary>
    private int captureFor;          // (which setting's being set - a new one: the mouse has to be let go of first)
    private bool captureArmed;
    internal int CaptureMouseGuard;  // (a mouse button was just set: its letting go isn't a click on the setting's button again)
    private static readonly VirtualKey[] MouseKeys = { VirtualKey.LBUTTON, VirtualKey.RBUTTON, VirtualKey.MBUTTON, VirtualKey.XBUTTON1, VirtualKey.XBUTTON2 };

    internal void CaptureGuardTick() {
        if(CaptureMouseGuard <= 0) return;
        foreach(var button in MouseKeys) if(MouseKeyDown(button)) { CaptureMouseGuard = 3; return; }
        CaptureMouseGuard--;
    }

    internal (bool Done, bool Cancelled, int Combo) CaptureCombo() {
        if(KeyDown(VirtualKey.ESCAPE)) { captureMods = 0; captureFor = 0; return (true, true, 0); }
        var mods = ModsDown();
        // a mouse button: any of them - once the click that started this has been let go of
        if(CapturingKey != captureFor) { captureFor = CapturingKey; captureArmed = false; }
        var pressed = (VirtualKey)0;
        foreach(var button in MouseKeys) if(MouseKeyDown(button)) { pressed = button; break; }
        if(!captureArmed) { if(pressed == 0) captureArmed = true; }
        else if(pressed != 0) {
            captureMods = 0; captureFor = 0; CaptureMouseGuard = 3;
            return (true, false, (int)pressed | mods);
        }
        foreach(var key in Keys.GetValidVirtualKeys()) {
            if(MouseKey(key) || key == VirtualKey.ESCAPE || ModFlag(key) != 0 || !Keys[key]) continue;
            var chosen = (int)key | mods;
            captureMods = 0; captureFor = 0;
            return (true, false, chosen);
        }
        captureMods |= mods;
        if(mods == 0 && captureMods != 0) {
            var chosen = captureMods;
            captureMods = 0; captureFor = 0;
            return (true, false, chosen);
        }
        return (false, false, captureMods);
    }
}
