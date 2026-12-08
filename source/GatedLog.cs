using System;
using Dalamud.Plugin.Services;

namespace GrabbySlappy;

// The log stays quiet unless logging is on (the dev window, or "/slappy debug" for anyone chasing a bug) - errors
// always get through.
public sealed class GatedLog {
    private readonly Func<IPluginLog> raw;
    public GatedLog(Func<IPluginLog> raw) => this.raw = raw;

    public void Warning(string text) { if(Plugin.LoggingOn) raw().Warning(text); }
    public void Warning(Exception ex, string text) => raw().Warning(ex, text);
    public void Information(string text) { if(Plugin.LoggingOn) raw().Information(text); }
    public void Debug(string text) { if(Plugin.LoggingOn) raw().Debug(text); }
    public void Error(string text) => raw().Error(text);
    public void Error(Exception ex, string text) => raw().Error(ex, text);
}
