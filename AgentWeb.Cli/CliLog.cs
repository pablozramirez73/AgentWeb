using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentWeb.Cli;

public enum CliLogLevel { Trace, Debug, Info, Warn, Error, Off }

// Log della CLI e del daemon, senza librerie esterne.
// - File: una riga JSON per evento in <config>/logs/agentweb.log (0600), ruotato a MaxBytes tenendo Keep file.
// - Terminale (stderr): solo se chiesto (--log-level / -v / AGENTWEB_LOG_LEVEL), testo o JSON. I messaggi per l'utente
//   restano quelli di sempre: il log è in più, non li sostituisce.
// - Ogni evento ha un id di correlazione (il comando, o la consegna del daemon) per seguirlo dall'inizio alla fine.
// Mai nei log: testo dei messaggi, prompt, token, password, valori dei segreti. Email e token che finiscono in un
// messaggio d'errore vengono mascherati da Redact.
public sealed partial class CliLog : IDisposable
{
    public const long MaxBytes = 5 * 1024 * 1024;
    public const int Keep = 7;
    public static readonly CliLog Null = new(CliLogLevel.Off, null, CliLogLevel.Off, null, json: false);

    readonly CliLogLevel consoleLevel;
    CliLogLevel fileLevel;
    readonly TextWriter? console;
    readonly bool consoleJson;
    readonly RollingFile? file;
    static readonly AsyncLocal<string?> Correlation = new();

    public string? FilePath => file?.Path;
    public string? FileError { get; } // perché il log su file non è attivo, se era chiesto

    public CliLog(CliLogLevel fileLevel, string? filePath, CliLogLevel consoleLevel, TextWriter? console, bool json, long maxBytes = MaxBytes)
    {
        this.fileLevel = filePath is null ? CliLogLevel.Off : fileLevel;
        this.consoleLevel = console is null ? CliLogLevel.Off : consoleLevel;
        this.console = console;
        consoleJson = json;
        if (this.fileLevel == CliLogLevel.Off) return;
        // Cartella non scrivibile (disco in sola lettura, permessi): il comando va avanti senza log su file, con un avviso.
        try { file = new RollingFile(filePath!, maxBytes, Keep); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            this.fileLevel = CliLogLevel.Off;
            FileError = ex.Message;
        }
    }

    // trace, debug, info, warn (o warning), error, off. Niente numeri: "3" non è un livello.
    public static bool TryParse(string? s, out CliLogLevel level)
    {
        var v = s?.Trim().ToLowerInvariant() ?? "";
        if (v == "warning") v = "warn";
        level = CliLogLevel.Off;
        return v.Length > 0 && !char.IsDigit(v[0]) && Enum.TryParse(v, ignoreCase: true, out level) && Enum.IsDefined(level);
    }

    public static string DefaultFile(string configDir) => Path.Combine(configDir, "logs", "agentweb.log");

    public bool IsEnabled(CliLogLevel level) => level != CliLogLevel.Off && (level >= fileLevel || level >= consoleLevel);

    // Tutti gli eventi dentro lo scope (anche nei task avviati da lì) portano questo id.
    public static IDisposable Scope(string id)
    {
        var previous = Correlation.Value;
        Correlation.Value = id;
        return new Restore(() => Correlation.Value = previous);
    }

    public static string NewId() => Guid.NewGuid().ToString("N")[..12];

    public void Trace(string category, string message, params (string Key, object? Value)[] fields) => Write(CliLogLevel.Trace, category, message, null, fields);
    public void Debug(string category, string message, params (string Key, object? Value)[] fields) => Write(CliLogLevel.Debug, category, message, null, fields);
    public void Info(string category, string message, params (string Key, object? Value)[] fields) => Write(CliLogLevel.Info, category, message, null, fields);
    public void Warn(string category, string message, params (string Key, object? Value)[] fields) => Write(CliLogLevel.Warn, category, message, null, fields);
    public void Error(string category, string message, Exception? ex = null, params (string Key, object? Value)[] fields) => Write(CliLogLevel.Error, category, message, ex, fields);

    // Misura la durata di un'operazione: l'evento parte alla fine, con ms (e i campi aggiunti nel frattempo).
    public Timed Time(string category, string message, CliLogLevel level = CliLogLevel.Info) => new(this, category, message, level);

    public void Write(CliLogLevel level, string category, string message, Exception? ex, params (string Key, object? Value)[] fields)
    {
        if (!IsEnabled(level)) return;
        try
        {
            var at = DateTimeOffset.Now;
            var cid = Correlation.Value;
            var msg = Redact(message);
            var err = ex is null ? null : Redact($"{ex.GetType().Name}: {ex.Message}");
            if (level >= fileLevel && file is not null) file.Append(Json(at, level, category, msg, cid, fields, err));
            if (level >= consoleLevel && console is not null)
            {
                var line = consoleJson ? Json(at, level, category, msg, cid, fields, err) : Text(at, level, category, msg, cid, fields, err);
                lock (console) console.WriteLine(line);
            }
        }
        catch (Exception) { /* il log non deve mai far fallire un comando (disco pieno, permessi) */ }
    }

    static string Json(DateTimeOffset at, CliLogLevel level, string category, string message, string? cid, (string Key, object? Value)[] fields, string? error)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("t", at.ToString("O"));
            w.WriteString("lvl", Name(level));
            w.WriteString("cat", category);
            w.WriteString("msg", message);
            if (cid is not null) w.WriteString("cid", cid);
            w.WriteNumber("pid", Environment.ProcessId);
            foreach (var (k, v) in fields)
            {
                w.WritePropertyName(k);
                switch (v)
                {
                    case null: w.WriteNullValue(); break;
                    case bool b: w.WriteBooleanValue(b); break;
                    case int or long or short or byte: w.WriteNumberValue(Convert.ToInt64(v)); break;
                    case double or float or decimal: w.WriteNumberValue(Convert.ToDouble(v)); break;
                    default: w.WriteStringValue(Redact(v.ToString() ?? "")); break;
                }
            }
            if (error is not null) w.WriteString("err", error);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    static string Text(DateTimeOffset at, CliLogLevel level, string category, string message, string? cid, (string Key, object? Value)[] fields, string? error)
    {
        var sb = new StringBuilder();
        sb.Append(at.ToString("HH:mm:ss.fff")).Append(' ').Append(Name(level).ToUpperInvariant().PadRight(5)).Append(' ').Append(category).Append(": ").Append(message);
        foreach (var (k, v) in fields) sb.Append(' ').Append(k).Append('=').Append(v is null ? "null" : Redact(v.ToString() ?? ""));
        if (cid is not null) sb.Append(" cid=").Append(cid);
        if (error is not null) sb.Append(" err=\"").Append(error).Append('"');
        return sb.ToString();
    }

    static string Name(CliLogLevel l) => l.ToString().ToLowerInvariant();

    // Email: prime due lettere e dominio (pa***@gmail.com). Token API (awt_…), "Bearer …", JWT e password=…: nascosti.
    public static string Redact(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        s = EmailRx().Replace(s, m => m.Groups[1].Value[..Math.Min(2, m.Groups[1].Value.Length)] + "***@" + m.Groups[2].Value);
        s = ApiTokenRx().Replace(s, "awt_***");
        s = BearerRx().Replace(s, "Bearer ***");
        s = JwtRx().Replace(s, "***jwt***");
        s = SecretKvRx().Replace(s, m => m.Groups[1].Value + "***");
        return s;
    }

    public static string MaskEmail(string email) => Redact(email);

    [GeneratedRegex(@"([A-Za-z0-9._%+-]+)@([A-Za-z0-9.-]+\.[A-Za-z]{2,})")] private static partial Regex EmailRx();
    [GeneratedRegex(@"awt_[A-Za-z0-9_\-]+")] private static partial Regex ApiTokenRx();
    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9._~+/=\-]+", RegexOptions.IgnoreCase)] private static partial Regex BearerRx();
    [GeneratedRegex(@"eyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+")] private static partial Regex JwtRx();
    [GeneratedRegex(@"((?:password|passwd|secret|token|api[_-]?key)\s*[=:]\s*""?)[^\s"",;&]+", RegexOptions.IgnoreCase)] private static partial Regex SecretKvRx();

    public void Dispose() => file?.Dispose();

    sealed class Restore(Action undo) : IDisposable { public void Dispose() => undo(); }

    public sealed class Timed : IDisposable
    {
        readonly CliLog log;
        readonly string category, message;
        readonly Stopwatch sw = Stopwatch.StartNew();
        readonly List<(string, object?)> fields = [];
        CliLogLevel level;
        Exception? error;
        bool done;

        internal Timed(CliLog log, string category, string message, CliLogLevel level) { this.log = log; this.category = category; this.message = message; this.level = level; }

        public Timed With(string key, object? value) { fields.Add((key, value)); return this; }
        public Timed Fail(Exception ex, CliLogLevel at = CliLogLevel.Error) { error = ex; level = at; return this; }
        public Timed Level(CliLogLevel at) { level = at; return this; }

        public void Dispose()
        {
            if (done) return;
            done = true;
            fields.Add(("ms", sw.ElapsedMilliseconds));
            log.Write(level, category, message, error, [.. fields]);
        }
    }

    // File ruotato per dimensione: agentweb.log -> agentweb.1.log -> … -> agentweb.<Keep>.log (il più vecchio si cancella).
    // Più processi (CLI e daemon) possono scrivere lo stesso file: ogni riga è un'unica scrittura in append.
    sealed class RollingFile : IDisposable
    {
        public string Path { get; }
        readonly long maxBytes;
        readonly int keep;
        readonly Lock gate = new();

        public RollingFile(string path, long maxBytes, int keep)
        {
            Path = path; this.maxBytes = maxBytes; this.keep = keep;
            var dir = System.IO.Path.GetDirectoryName(path)!;
            // Solo una cartella creata qui diventa 0700: una scelta dall'utente (--log-file) resta com'è. I file sono sempre 0600.
            if (!Directory.Exists(dir))
            {
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
                else Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        public void Append(string line)
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            lock (gate)
            {
                if (File.Exists(Path) && new FileInfo(Path).Length + bytes.Length > maxBytes) Rotate();
                var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.ReadWrite | FileShare.Delete };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; // 0600
                using var fs = new FileStream(Path, options);
                fs.Write(bytes);
            }
        }

        string Numbered(int i) => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!,
            $"{System.IO.Path.GetFileNameWithoutExtension(Path)}.{i}{System.IO.Path.GetExtension(Path)}");

        void Rotate()
        {
            try
            {
                if (File.Exists(Numbered(keep))) File.Delete(Numbered(keep));
                for (var i = keep - 1; i >= 1; i--)
                    if (File.Exists(Numbered(i))) File.Move(Numbered(i), Numbered(i + 1), overwrite: true);
                File.Move(Path, Numbered(1), overwrite: true);
            }
            catch (IOException) { /* un altro processo ha appena ruotato: si scrive comunque */ }
        }

        public void Dispose() { }
    }

    // `agentweb log tail`: gli ultimi eventi (dal file corrente e, se servono, dai ruotati), filtrati per livello.
    public static List<string> Tail(string path, int count, CliLogLevel minLevel)
    {
        var files = new[] { path }.Concat(Enumerable.Range(1, Keep).Select(i => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!,
            $"{System.IO.Path.GetFileNameWithoutExtension(path)}.{i}{System.IO.Path.GetExtension(path)}"))).Where(File.Exists);
        var result = new List<string>();
        foreach (var f in files)
        {
            string[] lines;
            using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(fs)) lines = r.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (var l in lines.Reverse())
            {
                if (minLevel > CliLogLevel.Trace && LevelOf(l) < minLevel) continue;
                result.Add(l);
                if (result.Count >= count) { result.Reverse(); return result; }
            }
        }
        result.Reverse();
        return result;
    }

    static CliLogLevel LevelOf(string jsonLine)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            return doc.RootElement.TryGetProperty("lvl", out var l) && TryParse(l.GetString(), out var level) ? level : CliLogLevel.Info;
        }
        catch (JsonException) { return CliLogLevel.Info; }
    }

    // Riga JSON -> testo leggibile per il terminale.
    public static string Pretty(string jsonLine)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var e = doc.RootElement;
            string S(string p) => e.TryGetProperty(p, out var v) ? v.ToString() : "";
            var at = DateTimeOffset.TryParse(S("t"), out var t) ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : S("t");
            var sb = new StringBuilder($"{at} {S("lvl").ToUpperInvariant(),-5} {S("cat")}: {S("msg")}");
            foreach (var p in e.EnumerateObject())
                if (p.Name is not ("t" or "lvl" or "cat" or "msg" or "pid")) sb.Append(' ').Append(p.Name).Append('=').Append(p.Value.ToString());
            return sb.ToString();
        }
        catch (JsonException) { return jsonLine; }
    }
}
