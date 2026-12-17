using System.Net;
using AgentWeb.Shared.Agents;

namespace AgentWeb.Tests;

// Errore senza corpo (es. 404 di una rotta che il server in produzione non ha ancora): il banner dell'app
// deve dire quale chiamata è fallita, non solo "Server: HTTP 404".
public sealed class ErrorMessageTests
{
    [Fact]
    public async Task EmptyBody_MessageNamesMethodAndPath_WithoutQueryString()
    {
        using var r = new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent(""),
            RequestMessage = new(HttpMethod.Get, "https://agent.example/api/workspace/search?q=testo%20privato"),
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RemoteAgentSettingsService.EnsureOkAsync(r, default));

        Assert.Equal("Server: HTTP 404 (GET /api/workspace/search)", ex.Message);
    }

    [Fact]
    public async Task BodyFromServer_IsShownAsIs()
    {
        using var r = new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("Canale 7 inesistente."),
            RequestMessage = new(HttpMethod.Get, "https://agent.example/api/workspace/channels/7/messages"),
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RemoteAgentSettingsService.EnsureOkAsync(r, default));

        Assert.Equal("Canale 7 inesistente.", ex.Message);
    }

    [Fact]
    public void NoRequest_FallsBackToStatusOnly()
    {
        using var r = new HttpResponseMessage(HttpStatusCode.BadGateway);
        Assert.Equal("Server: HTTP 502", RemoteAgentSettingsService.EmptyErrorMessage(r));
    }

    // Contro il server vero: una rotta che non esiste risponde 404 senza corpo e il client nomina la chiamata.
    [Fact]
    public async Task UnknownRoute_OnRealServer_NamesTheCall()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        using var api = await app.LoginAsync("alice@test.it");

        using var r = await api.GetAsync("/api/workspace/rotta-che-non-esiste");
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RemoteAgentSettingsService.EnsureOkAsync(r, default));

        Assert.Equal("Server: HTTP 404 (GET /api/workspace/rotta-che-non-esiste)", ex.Message);
    }
}
