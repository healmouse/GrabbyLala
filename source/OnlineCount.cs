using System;

namespace GrabbySlappy;

// How many are connected to the sync server now (its /health page) - asked every 30 s while a window showing it is open.
public sealed partial class Plugin {
    private static readonly System.Net.Http.HttpClient health = new() { Timeout = TimeSpan.FromSeconds(8) };
    private DateTime onlineAskedAt = DateTime.MinValue;
    internal volatile string onlineText = "...";
    private volatile bool onlineAsking;

    /// <summary>(A window showing it, every frame:) asked again if it's been 30 s.</summary>
    internal void KeepOnlineCount() {
        if(!onlineAsking && (DateTime.UtcNow - onlineAskedAt).TotalSeconds > 30) AskOnline();
    }

    internal void AskOnline() {
        if(onlineAsking) return;
        onlineAskedAt = DateTime.UtcNow;
        onlineAsking = true;
        // (the server's address: wss://host/ws -> https://host/health)
        var server = string.IsNullOrWhiteSpace(config.SyncServer) ? DefaultSyncServer : config.SyncServer.Trim();
        string url;
        try {
            var uri = new Uri(server);
            url = $"{(uri.Scheme == "ws" ? "http" : "https")}://{uri.Authority}/health";
        } catch { onlineText = "?"; onlineAsking = false; return; }
        System.Threading.Tasks.Task.Run(async () => {
            try {
                var text = (await health.GetStringAsync(url)).Trim();
                onlineText = text.StartsWith("ok ", StringComparison.Ordinal) ? $"{text[3..]} online" : "?";
            } catch(Exception) {
                onlineText = "server not answering";
            } finally {
                onlineAsking = false;
            }
        });
    }
}
