using static AgentWeb.Shared.Lang;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AgentWeb.Cli;

// Errore con codice di uscita: 1 = errore del server/richiesta, 2 = uso sbagliato, 3 = non autenticato.
public sealed class CliException(string message, int exitCode = 1) : Exception(message)
{
    public int ExitCode { get; } = exitCode;
}

public static class ExitCodes
{
    public const int Ok = 0, Error = 1, Usage = 2, Unauthenticated = 3;
}

// Credenziali salvate dopo il login: refresh token incluso, file leggibile solo dal proprietario (0600).
public sealed record Credentials(string Server, string UserName, string AccessToken, string RefreshToken);

public sealed class CredentialStore(string dir)
{
    string FilePath => Path.Combine(dir, "credentials.json");

    public Credentials? Load() =>
        File.Exists(FilePath) ? JsonSerializer.Deserialize<Credentials>(File.ReadAllText(FilePath), CliJson.Options) : null;

    public void Save(Credentials c)
    {
        Directory.CreateDirectory(dir);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(c, CliJson.Options));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, FilePath, overwrite: true);
    }

    public void Delete() { if (File.Exists(FilePath)) File.Delete(FilePath); }
}

public static class CliJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
}

// Client delle API del server: stesse rotte e stessa autorizzazione delle app (nessuna rotta riservata alla CLI).
// Su 401 prova una volta il refresh del token; se la sessione è revocata -> CliException con codice 3.
public sealed class ApiClient(HttpClient http, CredentialStore store, Credentials creds, CliLog? log = null)
{
    sealed record TokenResponse(string AccessToken, string RefreshToken);

    Credentials current = creds;

    public string UserName => current.UserName;
    public string Server => http.BaseAddress!.ToString();

    public async Task<T> GetAsync<T>(string path) => await ReadAsync<T>(await SendAsync(() => new(HttpMethod.Get, path)));

    public async Task<T> PostAsync<T>(string path, object? body) =>
        await ReadAsync<T>(await SendAsync(() => new(HttpMethod.Post, path) { Content = body is null ? null : JsonContent.Create(body, options: CliJson.Options) }));

    public async Task PostAsync(string path, object? body) =>
        (await SendAsync(() => new(HttpMethod.Post, path) { Content = body is null ? null : JsonContent.Create(body, options: CliJson.Options) })).Dispose();

    public async Task<T> PutAsync<T>(string path, object? body) =>
        await ReadAsync<T>(await SendAsync(() => new(HttpMethod.Put, path) { Content = body is null ? null : JsonContent.Create(body, options: CliJson.Options) }));

    public async Task DeleteAsync(string path) => (await SendAsync(() => new(HttpMethod.Delete, path))).Dispose();

    // Come le altre chiamate (refresh, 401 -> codice 3), ma restituisce la risposta qualunque sia lo stato: 204, 404… li gestisce chi chiama.
    public Task<HttpResponseMessage> SendRawAsync(HttpMethod method, string path, object? body, CancellationToken ct) =>
        SendCoreAsync(() => new(method, path) { Content = body is null ? null : JsonContent.Create(body, options: CliJson.Options) }, ct);

    async Task<HttpResponseMessage> SendCoreAsync(Func<HttpRequestMessage> make, CancellationToken ct)
    {
        var r = await SendOnceAsync(make(), ct);
        if (r.StatusCode == HttpStatusCode.Unauthorized && await TryRefreshAsync())
        {
            r.Dispose();
            r = await SendOnceAsync(make(), ct);
        }
        if (r.StatusCode == HttpStatusCode.Unauthorized)
        {
            r.Dispose();
            Log.Warn("http", "session expired");
            throw new CliException(T("cli.sessionExpired"), ExitCodes.Unauthenticated);
        }
        return r;
    }

    async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> make)
    {
        var r = await SendCoreAsync(make, default);
        if (!r.IsSuccessStatusCode)
        {
            var text = await r.Content.ReadAsStringAsync();
            throw new CliException(text.Length > 0 && text.Length < 500 ? text : $"Server: HTTP {(int)r.StatusCode}");
        }
        return r;
    }

    CliLog Log => log ?? CliLog.Null;

    // Ogni richiesta a livello debug: metodo, percorso senza query (la ricerca contiene testo dell'utente), stato e durata.
    async Task<HttpResponseMessage> SendOnceAsync(HttpRequestMessage req, CancellationToken ct)
    {
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", current.AccessToken);
        if (!Log.IsEnabled(CliLogLevel.Debug)) return await http.SendAsync(req, ct);
        using var t = Log.Time("http", "request", CliLogLevel.Debug).With("method", req.Method.Method).With("path", req.RequestUri?.OriginalString.Split('?')[0]);
        try
        {
            var r = await http.SendAsync(req, ct);
            t.With("status", (int)r.StatusCode);
            if (!r.IsSuccessStatusCode && r.StatusCode != HttpStatusCode.Unauthorized && r.StatusCode != HttpStatusCode.NotFound) t.Level(CliLogLevel.Warn);
            return r;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { t.Fail(ex, CliLogLevel.Warn); throw; }
    }

    readonly SemaphoreSlim refreshGate = new(1, 1); // il daemon usa il client da più worker: un refresh alla volta

    async Task<bool> TryRefreshAsync()
    {
        await refreshGate.WaitAsync();
        try { return await RefreshOnceAsync(); }
        finally { refreshGate.Release(); }
    }

    async Task<bool> RefreshOnceAsync()
    {
        using var r = await http.PostAsJsonAsync("identity/refresh", new { refreshToken = current.RefreshToken });
        if (!r.IsSuccessStatusCode) { Log.Warn("http", "token refresh refused", ("status", (int)r.StatusCode)); return false; }
        Log.Info("http", "access token refreshed");
        var t = (await r.Content.ReadFromJsonAsync<TokenResponse>())!;
        current = current with { AccessToken = t.AccessToken, RefreshToken = t.RefreshToken };
        store.Save(current);
        return true;
    }

    static async Task<T> ReadAsync<T>(HttpResponseMessage r)
    {
        using (r) return (await r.Content.ReadFromJsonAsync<T>(CliJson.Options))!;
    }
}
