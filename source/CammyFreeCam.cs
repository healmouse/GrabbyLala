using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace GrabbySlappy;

// Cammy's free cam takes your movement keys for the camera - holding hands you'd be stuck. So taking someone's hand
// (or them yours) with Cammy's free cam on and not locked: it's switched off (its own "/cammy freecam"). Cammy's lock
// (its "cycle through enemies" key) leaves you free to walk, and is left alone.
public sealed partial class Plugin {
    private PropertyInfo? cammyEnabled;
    private FieldInfo? cammyLocked;
    private DateTime cammyLookedAt, cammyToggledAt;
    private bool cammyMissing;

    /// <summary>Cammy's free cam: on, and not locked (taking your movement keys). (Read from Cammy itself, if loaded.)</summary>
    private bool CammyFreeCamTakingKeys() {
        if(cammyEnabled == null) {
            // (looked for now and then - Cammy may load after us)
            if(cammyMissing && (DateTime.UtcNow - cammyLookedAt).TotalSeconds < 10) return false;
            cammyLookedAt = DateTime.UtcNow;
            var type = AssemblyLoadContext.All.SelectMany(c => c.Assemblies)
                .Where(a => a.GetName().Name == "Cammy").Select(a => a.GetType("Cammy.FreeCam")).FirstOrDefault(t => t != null);
            cammyEnabled = type?.GetProperty("Enabled", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            cammyLocked = type?.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .FirstOrDefault(f => f.FieldType == typeof(bool) && f.Name.Contains("lock", StringComparison.OrdinalIgnoreCase));
            cammyMissing = cammyEnabled == null;
            if(cammyEnabled == null) return false;
            Log.Warning($"[cammy] found Cammy's free cam (lock: {(cammyLocked != null ? cammyLocked.Name : "not found")})");
        }
        try {
            if(cammyEnabled.GetValue(null) is not true) return false;
            return cammyLocked?.GetValue(null) is not true;
        } catch(Exception) { cammyEnabled = null; cammyMissing = true; return false; }
    }

    /// <summary>Every frame, holding hands: Cammy's free cam (taking your keys) off.</summary>
    private void FreeCamOffWhileHoldingHands(bool holdingHands) {
        if(!holdingHands || (DateTime.UtcNow - cammyToggledAt).TotalSeconds < 2) return;
        if(!CammyFreeCamTakingKeys()) return;
        cammyToggledAt = DateTime.UtcNow;
        try {
            Commands.ProcessCommand("/cammy freecam");
            Chat.Print("[Slappy & Grabby] free cam off while holding hands");
            Log.Warning("[cammy] holding hands: Cammy's free cam switched off");
        } catch(Exception ex) { Log.Warning(ex, "Couldn't switch Cammy's free cam off."); }
    }
}
