using System;
using System.IO;
using System.Text;

namespace GrabbySlappy;

// Catching the error that crashes the game - whoever throws it: .NET tells us of every error thrown in the game's
// process the moment it's thrown (before anything catches it, or nothing does and the game goes down). Errors that
// crash games - out of range, null - are written straight to a file next to the plugin's settings (crash_trace.txt),
// with where they were thrown from: which plugin, which function. Written at once, so it's there after a crash.
public sealed partial class Plugin {
    private int crashTraceWritten;
    [ThreadStatic] private static bool inCrashTrace;

    private void StartCrashTrace() => AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
    private void StopCrashTrace() => AppDomain.CurrentDomain.FirstChanceException -= OnFirstChance;

    private void OnFirstChance(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e) {
        if(inCrashTrace) return;
        if(e.Exception is not (IndexOutOfRangeException or ArgumentOutOfRangeException or NullReferenceException or AccessViolationException)) return;
        if(crashTraceWritten >= 40) return;   // (enough - not every frame's)
        if(!config.DebugLog && !IsDev()) return;   // (only while you're looking for a bug: /slappy debug)
        inCrashTrace = true;
        try {
            crashTraceWritten++;
            var text = new StringBuilder();
            text.Append("==== ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append("  ")
                .Append(e.Exception.GetType().Name).Append(": ").Append(e.Exception.Message).AppendLine();
            text.AppendLine(new System.Diagnostics.StackTrace(1, false).ToString());
            var path = Path.Combine(Interface.GetPluginConfigDirectory(), "crash_trace.txt");
            if(File.Exists(path) && new FileInfo(path).Length > 512 * 1024) File.Delete(path);   // (kept small: started over)
            File.AppendAllText(path, text.ToString());
        } catch(Exception) {
        } finally {
            inCrashTrace = false;
        }
    }
}
