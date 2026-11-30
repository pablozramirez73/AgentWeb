using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentWeb.Shared.Workspace;

namespace AgentWeb.Cli;

// JWE compatto "ECDH-ES" + "A256GCM" (RFC 7516/7518): lo stesso formato che il browser produce con Web Crypto (sealed.js).
// ECDH-ES diretto: la chiave AES nasce dall'accordo tra la chiave effimera del mittente (epk nell'header) e quella del computer,
// passando per la Concat KDF; la parte "encrypted key" del JWE è vuota. L'header protetto è anche il dato autenticato (AAD).
public static partial class Jwe
{
    public const int MaxPlaintext = 4096;

    public static string Seal(DaemonKey recipient, string plaintext)
    {
        using var peer = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = B64.Decode(recipient.X), Y = B64.Decode(recipient.Y) },
        });
        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var e = eph.ExportParameters(false);
        var header = new JsonObject
        {
            ["alg"] = "ECDH-ES", ["enc"] = "A256GCM",
            ["epk"] = new JsonObject { ["kty"] = "EC", ["crv"] = "P-256", ["x"] = B64.Encode(e.Q.X!), ["y"] = B64.Encode(e.Q.Y!) },
        };
        var h64 = B64.Encode(Encoding.UTF8.GetBytes(header.ToJsonString()));
        var cek = ConcatKdf(eph.DeriveRawSecretAgreement(peer.PublicKey));
        var iv = RandomNumberGenerator.GetBytes(12);
        var data = Encoding.UTF8.GetBytes(plaintext);
        var (ct, tag) = (new byte[data.Length], new byte[16]);
        using (var aes = new AesGcm(cek, 16)) aes.Encrypt(iv, data, ct, tag, Encoding.ASCII.GetBytes(h64));
        return $"{h64}..{B64.Encode(iv)}.{B64.Encode(ct)}.{B64.Encode(tag)}";
    }

    // Apre un JWE destinato a questa chiave. CryptographicException se è manomesso, per un'altra chiave o non è nel formato atteso.
    public static string Open(ECDiffieHellman key, string compact)
    {
        var parts = compact.Split('.');
        if (parts.Length != 5 || parts[1].Length != 0) throw new CryptographicException("JWE non valido");
        var header = JsonNode.Parse(B64.Decode(parts[0])) as JsonObject ?? throw new CryptographicException("header JWE non valido");
        if ((string?)header["alg"] != "ECDH-ES" || (string?)header["enc"] != "A256GCM" || header["epk"] is not JsonObject epk
            || (string?)epk["kty"] != "EC" || (string?)epk["crv"] != "P-256")
            throw new CryptographicException("algoritmo JWE non supportato");
        using var peer = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = B64.Decode((string?)epk["x"] ?? ""), Y = B64.Decode((string?)epk["y"] ?? "") },
        });
        var cek = ConcatKdf(key.DeriveRawSecretAgreement(peer.PublicKey));
        var (iv, ct, tag) = (B64.Decode(parts[2]), B64.Decode(parts[3]), B64.Decode(parts[4]));
        if (iv.Length != 12 || tag.Length != 16 || ct.Length > MaxPlaintext) throw new CryptographicException("JWE non valido");
        var plain = new byte[ct.Length];
        using (var aes = new AesGcm(cek, 16)) aes.Decrypt(iv, ct, tag, plain, Encoding.ASCII.GetBytes(parts[0]));
        return Encoding.UTF8.GetString(plain);
    }

    // Concat KDF (NIST SP 800-56A) come la vuole RFC 7518 §4.6 per ECDH-ES diretto: AlgorithmID = "A256GCM",
    // PartyUInfo e PartyVInfo vuoti, SuppPubInfo = 256 (bit). Un solo giro di SHA-256 basta per 32 byte.
    static byte[] ConcatKdf(byte[] z)
    {
        static byte[] Len(int n) => [(byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n];
        var alg = Encoding.ASCII.GetBytes("A256GCM");
        byte[] input = [.. Len(1), .. z, .. Len(alg.Length), .. alg, .. Len(0), .. Len(0), .. Len(256)];
        return SHA256.HashData(input);
    }
}

public static class B64
{
    public static string Encode(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Decode(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        try { return Convert.FromBase64String(s + new string('=', (4 - s.Length % 4) % 4)); }
        catch (FormatException) { throw new CryptographicException("base64url non valido"); }
    }
}

// Chiave P-256 del computer: creata al primo avvio del daemon, privata solo su questo disco (file 0600 nella cartella di configurazione).
// Il server riceve solo la pubblica, con il poll. Cancellare il file = nuova chiave: i segreti cifrati per la vecchia non si aprono più.
public static class DaemonKeys
{
    public const string FileName = "daemon-key.pem";

    public static ECDiffieHellman LoadOrCreate(string configDir)
    {
        var path = Path.Combine(configDir, FileName);
        var key = ECDiffieHellman.Create();
        if (File.Exists(path))
        {
            key.ImportFromPem(File.ReadAllText(path));
            return key;
        }
        key.GenerateKey(ECCurve.NamedCurves.nistP256);
        Directory.CreateDirectory(configDir);
        SecretFiles.WritePrivate(path, key.ExportPkcs8PrivateKeyPem());
        return key;
    }

    public static DaemonKey Public(ECDiffieHellman key)
    {
        var p = key.ExportParameters(false);
        return new(B64.Encode(p.Q.X!), B64.Encode(p.Q.Y!));
    }
}

// Segreti già aperti, per agente: { "Agente": { "NOME": "valore" } }. In chiaro su questo disco, file 0600 come credentials.json
// (stesso livello di protezione di ~/.aws/credentials): il server non li ha mai visti in chiaro e dopo la consegna non li ha più.
public sealed partial class SecretVault(string configDir)
{
    public const string FileName = "daemon-secrets.json";
    readonly Lock gate = new();
    string Path_ => Path.Combine(configDir, FileName);

    // Nomi come variabili d'ambiente, senza quelle di sistema o di AgentWeb (PATH, HOME, AGENTWEB_*…).
    public static bool ValidName(string name) => EnvName().IsMatch(name) && !Reserved.Contains(name) && !name.StartsWith("AGENTWEB_", StringComparison.Ordinal);

    static readonly HashSet<string> Reserved = ["PATH", "HOME", "USER", "LOGNAME", "SHELL", "LANG", "LC_ALL", "LC_CTYPE", "TMPDIR", "TERM", "LD_PRELOAD", "LD_LIBRARY_PATH", "DYLD_INSERT_LIBRARIES"];

    public void Set(string agent, string name, string value)
    {
        lock (gate)
        {
            var all = Load();
            if (!all.TryGetValue(agent, out var vars)) all[agent] = vars = [];
            vars[name] = value;
            Directory.CreateDirectory(configDir);
            SecretFiles.WritePrivate(Path_, JsonSerializer.Serialize(all));
        }
    }

    public IReadOnlyDictionary<string, string> For(string? agent)
    {
        if (agent is null) return new Dictionary<string, string>();
        lock (gate)
            return Load().FirstOrDefault(a => a.Key.Equals(agent, StringComparison.OrdinalIgnoreCase)).Value ?? [];
    }

    Dictionary<string, Dictionary<string, string>> Load()
    {
        try { return File.Exists(Path_) ? JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(Path_)) ?? [] : []; }
        catch (JsonException) { return []; }
    }

    [GeneratedRegex("^[A-Z][A-Z0-9_]{1,63}$")] private static partial Regex EnvName();
}

static class SecretFiles
{
    // Scrittura atomica e con permessi 0600 fin dalla creazione (niente finestra in cui il file è leggibile da altri).
    public static void WritePrivate(string path, string content)
    {
        var tmp = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var w = new StreamWriter(new FileStream(tmp, options))) w.Write(content);
        File.Move(tmp, path, overwrite: true);
    }
}
