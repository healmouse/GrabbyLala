using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace GrabbySlappy;

// Where the time goes: each big step timed, every frame; every few seconds (while something costs time) the log
// gets how many milliseconds each took per frame on average.
public sealed partial class Plugin {
    private readonly Dictionary<string, (long Ticks, int Calls)> perf = new();
    private long perfFrames;
    private DateTime perfSaidAt = DateTime.UtcNow;

    private readonly struct PerfScope : IDisposable {
        private readonly Plugin plugin;
        private readonly string name;
        private readonly long start;
        public PerfScope(Plugin plugin, string name) { this.plugin = plugin; this.name = name; start = Stopwatch.GetTimestamp(); }
        public void Dispose() {
            if(plugin == null) return;   // (timing off)
            var took = Stopwatch.GetTimestamp() - start;
            plugin.perf.TryGetValue(name, out var was);
            plugin.perf[name] = (was.Ticks + took, was.Calls + 1);
        }
    }

    private PerfScope Time(string name) => config.PerfLog && LoggingOn ? new(this, name) : default;

    /// <summary>Once a frame: now and then, the log gets the time per frame of each step.</summary>
    private void PerfFrame() {
        if(!config.PerfLog || !LoggingOn) { if(perf.Count > 0) perf.Clear(); perfFrames = 0; return; }
        perfFrames++;
        if((DateTime.UtcNow - perfSaidAt).TotalSeconds < 4) return;
        var frames = Math.Max(perfFrames, 1);
        var ms = Stopwatch.Frequency / 1000.0;
        var rows = perf.Select(p => (Name: p.Key, Ms: p.Value.Ticks / ms / frames, Calls: p.Value.Calls / (double)frames, Each: p.Value.Ticks / ms / Math.Max(p.Value.Calls, 1)))
            .Where(r => r.Ms > 0.02).OrderByDescending(r => r.Ms).ToList();
        var total = rows.Where(r => !r.Name.Contains(':')).Sum(r => r.Ms);
        if(rows.Count > 0 && rows[0].Ms > 0.3)
            Log.Warning($"[perf] per frame ({frames} frames): " + string.Join(", ", rows.Select(r => $"{r.Name} {r.Ms:0.00} ms{(r.Calls > 1.5 ? $" (x{r.Calls:0})" : "")}{(r.Calls < 0.9 || r.Calls > 1.5 ? $" [{r.Each:0.00} each, {r.Calls * 100:0}%]" : "")}")));
        if(pickCalls > 0) Log.Warning($"[perf] picks: {pickCalls} ({pickCalls / (double)frames * 100:0}% of frames), {pickBodiesSeen / (double)pickCalls:0.0} bodies and {pickPointsSeen / (double)pickCalls:0} skin points looked at each ({pickPatchesNear / (double)pickCalls:0} of {pickPatchesAll / (double)pickCalls:0} patches near the mouse)");
        pickCalls = pickBodiesSeen = pickPointsSeen = pickPatchesAll = pickPatchesNear = 0;
        perf.Clear();
        perfFrames = 0;
        perfSaidAt = DateTime.UtcNow;
    }
}
