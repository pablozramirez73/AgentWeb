using System.Net;
using System.Net.Http.Json;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// Profilo: nome visualizzato, foto (solo immagini vere), verifica email, accessi esterni (solo se configurati, solo per account collegati).
public sealed class ProfileTests
{
    const string Alice = "alice@test.it";
    static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13];

    [Fact]
    public async Task DisplayName_AndPhoto_AreSaved_AndOnlyRealImagesAreAccepted()
    {
        using var app = new TestApp();
        await app.CreateUserAsync(Alice);
        using var http = await app.LoginAsync(Alice);

        Assert.Equal(HttpStatusCode.NoContent, (await http.PutAsJsonAsync("/api/account/profile", new ProfileRequest("  Alice Rossi  "))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PutAsJsonAsync("/api/account/profile", new ProfileRequest(new string('x', 61)))).StatusCode);

        var svg = "<svg onload=alert(1)>"u8.ToArray();
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PutAsJsonAsync("/api/account/avatar", new AvatarRequest("image/png", Convert.ToBase64String(svg)))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PutAsJsonAsync("/api/account/avatar", new AvatarRequest("image/png", Convert.ToBase64String(new byte[Profile.MaxAvatarBytes + 1])))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await http.PutAsJsonAsync("/api/account/avatar", new AvatarRequest("image/gif", Convert.ToBase64String(Png)))).StatusCode);

        var p = (await http.GetFromJsonAsync<ProfileDto>("/api/account/profile"))!;
        Assert.Equal("Alice Rossi", p.DisplayName);
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(Png), p.Avatar); // il tipo viene dai byte, non dal client
        Assert.False(p.EmailConfirmed);
        Assert.False(p.CanSendEmail);
        Assert.Empty(p.Providers);

        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync("/api/account/avatar")).StatusCode);
        Assert.Null((await http.GetFromJsonAsync<ProfileDto>("/api/account/profile"))!.Avatar);
    }

    [Fact]
    public async Task EmailConfirmation_NeedsSmtp_AndTheLinkConfirmsOnce()
    {
        using var app = new TestApp();
        await app.CreateUserAsync(Alice);
        using var http = await app.LoginAsync(Alice);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync("/api/account/email/confirm", null)).StatusCode); // niente SMTP configurato

        string token;
        using (var scope = app.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            token = await users.GenerateEmailConfirmationTokenAsync((await users.FindByNameAsync(Alice))!);
        }
        using var browser = app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var bad = await browser.GetAsync($"/account/confirm-email?user={Uri.EscapeDataString(Alice)}&token=sbagliato");
        Assert.Equal("/account?email=invalid", bad.Headers.Location!.ToString());
        var ok = await browser.GetAsync($"/account/confirm-email?user={Uri.EscapeDataString(Alice)}&token={Uri.EscapeDataString(token)}");
        Assert.Equal("/account?email=confirmed", ok.Headers.Location!.ToString());
        Assert.True((await http.GetFromJsonAsync<ProfileDto>("/api/account/profile"))!.EmailConfirmed);
    }

    // Il link dell'email non segue l'Host della richiesta: origine configurata, o solo Development.
    [Fact]
    public void EmailLinkBase_UsesTheConfiguredOrigin_AndOutsideDevelopmentRequiresIt()
    {
        static DefaultHttpContext Request(Dictionary<string, string?> config)
        {
            var http = new DefaultHttpContext
            {
                RequestServices = new ServiceCollection()
                    .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(config).Build())
                    .BuildServiceProvider(),
            };
            http.Request.Scheme = "http";
            http.Request.Host = new HostString("evil.example");
            return http;
        }

        var configured = Request(new() { ["App:PublicOrigin"] = "https://agentweb.example.com/agentweb" });
        Assert.Equal("https://agentweb.example.com/agentweb/", Profile.BaseUri(configured, isDevelopment: false).ToString());

        var bare = Request(new());
        Assert.Equal("http://evil.example/", Profile.BaseUri(bare, isDevelopment: true).ToString()); // Development: come prima
        Assert.Throws<InvalidOperationException>(() => Profile.BaseUri(bare, isDevelopment: false)); // fuori: l'Host della richiesta non si usa
        Assert.Throws<InvalidOperationException>(() => Profile.BaseUri(Request(new() { ["App:PublicOrigin"] = "ftp://x" }), isDevelopment: true));
    }

    [Fact]
    public async Task ExternalProviders_ExistOnlyWhenConfigured()
    {
        using (var plain = new TestApp())
        {
            using var anon = plain.CreateClient();
            Assert.Equal(HttpStatusCode.NotFound, (await anon.GetAsync("/account/external/GitHub")).StatusCode);
            Assert.DoesNotContain("Continua con", await anon.GetStringAsync("/login"));
        }

        using var app = new TestApp(new() { ["Auth:GitHub:ClientId"] = "cid", ["Auth:GitHub:ClientSecret"] = "secret" });
        using var browser = app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        Assert.Contains("Continua con GitHub", await browser.GetStringAsync("/login"));
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/account/external/Google")).StatusCode);

        var challenge = await browser.GetAsync("/account/external/GitHub");
        var location = challenge.Headers.Location!.ToString();
        Assert.StartsWith("https://github.com/login/oauth/authorize?", location);
        Assert.Contains("client_id=cid", location);
        Assert.Contains("code_challenge=", location); // PKCE
        Assert.Contains("redirect_uri=" + Uri.EscapeDataString("http://localhost/signin-github"), location);

        // Senza il cookie esterno (nessun ritorno da GitHub) il callback non fa entrare nessuno.
        var callback = await browser.GetAsync("/account/external-callback?mode=login");
        Assert.StartsWith("/login?error=", callback.Headers.Location!.ToString());

        await app.CreateUserAsync(Alice);
        using var http = await app.LoginAsync(Alice);
        Assert.Equal(["GitHub"], (await http.GetFromJsonAsync<ProfileDto>("/api/account/profile"))!.Providers);
    }

    [Fact]
    public async Task Apple_ShowsOnLogin_AndSignsClientSecretWithP8Key()
    {
        using var ec = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var pem = ec.ExportPkcs8PrivateKeyPem().Replace("\n", "\\n"); // come arriva da una variabile d'ambiente
        using (var app = new TestApp(new() { ["Auth:Apple:ClientId"] = "work.example.web", ["Auth:Apple:TeamId"] = "TEAM123", ["Auth:Apple:KeyId"] = "KEY456", ["Auth:Apple:PrivateKey"] = pem }))
        using (var anon = app.CreateClient())
            Assert.Contains("Continua con Apple", await anon.GetStringAsync("/login"));

        var now = DateTime.UtcNow;
        var jwt = ExternalProviders.AppleClientSecret("work.example.web", "TEAM123", "KEY456", pem, now);
        var key = new Microsoft.IdentityModel.Tokens.ECDsaSecurityKey(ec);
        var r = await new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().ValidateTokenAsync(jwt, new Microsoft.IdentityModel.Tokens.TokenValidationParameters
        {
            ValidIssuer = "TEAM123", ValidAudience = "https://appleid.apple.com", IssuerSigningKey = key,
        });
        Assert.True(r.IsValid, r.Exception?.Message);
        var token = (Microsoft.IdentityModel.JsonWebTokens.JsonWebToken)r.SecurityToken;
        Assert.Equal("ES256", token.Alg);
        Assert.Equal("KEY456", token.Kid);
        Assert.Equal("work.example.web", token.Subject);
        Assert.True(token.ValidTo <= now.AddMinutes(6)); // Apple rifiuta secret più lunghi di 6 mesi: qui durano minuti
    }
}
