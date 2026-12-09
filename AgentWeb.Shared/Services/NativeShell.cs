namespace AgentWeb.Shared.Services;

// Guscio nativo dell'app MAUI: AppRoot lo passa alle pagine come valore a cascata. Sul sito non c'è (parametro null),
// quindi le pagine condivise disegnano la versione web. Su iPhone/iPad le pagine usano il layout "nativo iOS":
// elenco dei canali a tutto schermo, conversazione a schermo intero con barra in alto e compositore in basso, tab bar.
// Version/Build/Commit: versione dell'app installata (Info.plist / AndroidManifest e commit da cui è stata compilata),
// mostrata in Impostazioni → Account.
public sealed record NativeShell(string Platform, string? Version = null, string? Build = null, string? Commit = null)
{
    // "1.1 (build 2) · a1b2c3d"; null se la versione non è nota.
    public string? VersionLabel => Version is null ? null
        : $"{Version}{(string.IsNullOrEmpty(Build) ? "" : $" (build {Build})")}{(string.IsNullOrEmpty(Commit) ? "" : $" · {Commit}")}";

    // L'SDK scrive il commit in AssemblyInformationalVersion ("1.0.0+<sha completo>"): bastano 7 caratteri.
    public static string? CommitFrom(string? informationalVersion) =>
        informationalVersion?.Split('+') is [_, var sha, ..] && sha.Length > 0 ? sha[..Math.Min(7, sha.Length)] : null;

    // DeviceInfo.Platform: "iOS" su iPhone (e iPad); "iPadOS" per sicurezza se una versione futura lo distingue.
    public bool IsIos => Platform.Equals("iOS", StringComparison.OrdinalIgnoreCase) || Platform.Equals("iPadOS", StringComparison.OrdinalIgnoreCase);

    public bool IsAndroid => Platform.Equals("Android", StringComparison.OrdinalIgnoreCase);

    // Layout "nativo" da telefono (tab bar, canali a tutto schermo, stili di ios.css): uguale su iPhone e Android.
    public bool UsesMobileLayout => IsIos || IsAndroid;
}
