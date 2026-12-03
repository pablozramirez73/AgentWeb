using System.Net;
using System.Net.Http.Json;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// Pagina Impostazioni → Utenti dall'app (MAUI) e dal browser WebAssembly: client HTTP su /api/account/me e /api/admin/users.
public sealed class UserAdminTests
{
    [Fact]
    public async Task Admin_CreatesAUser_ThatCanSignIn()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        using var http = await app.LoginAsync("capo@test.it");
        var admin = new RemoteUserAdminService(http);

        Assert.True(await admin.IsAdminAsync());
        await admin.CreateUserAsync("  nuovo@test.it ", TestApp.Password); // spazi tolti dal server

        Assert.Equal(new[] { "capo@test.it", "nuovo@test.it" }, await admin.GetUsersAsync());
        await app.LoginTokensAsync("nuovo@test.it");
    }

    [Fact]
    public async Task NonAdmin_IsRefused()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        await app.CreateUserAsync("bob@test.it");
        using var http = await app.LoginAsync("bob@test.it");
        var bob = new RemoteUserAdminService(http);

        Assert.False(await bob.IsAdminAsync());
        var list = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => bob.GetUsersAsync());
        Assert.Equal("Solo gli amministratori possono gestire gli utenti.", list.Message);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => bob.CreateUserAsync("altro@test.it", TestApp.Password));
        Assert.Equal(2, await CountUsersAsync(app));
    }

    [Theory]
    [InlineData("non-una-email", "Test123!x")]  // email non valida
    [InlineData("capo@test.it", "Test123!x")]   // già esistente
    [InlineData("debole@test.it", "abc")]       // password che non rispetta le regole di Identity
    public async Task InvalidInput_ShowsTheServerMessage(string email, string password)
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        using var http = await app.LoginAsync("capo@test.it");
        var admin = new RemoteUserAdminService(http);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => admin.CreateUserAsync(email, password));
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        Assert.DoesNotContain("HTTP 400", ex.Message); // il testo del server, non il codice
        Assert.Equal(1, await CountUsersAsync(app));
    }

    [Fact]
    public async Task UserLimit_IsReported()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        for (var i = 1; i < UserLimits.MaxHumanUsers; i++) await app.CreateUserAsync($"u{i}@test.it");
        using var http = await app.LoginAsync("capo@test.it");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new RemoteUserAdminService(http).CreateUserAsync("sesto@test.it", TestApp.Password));
        Assert.Equal($"Limite di {UserLimits.MaxHumanUsers} account raggiunto.", ex.Message);
        Assert.Equal(AccountEndpoints.MaxHumanUsers, UserLimits.MaxHumanUsers);
    }

    [Fact]
    public async Task Admin_EditsNameAndRole_AndTheUsersSessionsAreClosed()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        await app.CreateUserAsync("bob@test.it");
        using var bobBefore = await app.LoginAsync("bob@test.it");
        using var http = await app.LoginAsync("capo@test.it");
        var admin = new RemoteUserAdminService(http);

        await admin.UpdateUserAsync("bob@test.it", new UpdateUserRequest("  Bob Rossi  ", IsAdmin: true));

        var bob = Assert.Single(await admin.GetUserDetailsAsync(), u => u.UserName == "bob@test.it");
        Assert.Equal(new UserAdminDto("bob@test.it", "Bob Rossi", IsAdmin: true, IsYou: false), bob);
        Assert.True(Assert.Single(await admin.GetUserDetailsAsync(), u => u.IsYou).IsAdmin);
        // Ruolo cambiato: il vecchio token non vale più, al prossimo login Bob è amministratore.
        Assert.Equal(HttpStatusCode.Unauthorized, (await bobBefore.GetAsync("api/account/me")).StatusCode);
        using var bobAfter = await app.LoginAsync("bob@test.it");
        Assert.True(await new RemoteUserAdminService(bobAfter).IsAdminAsync());
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("api/account/me")).StatusCode); // l'admin che modifica resta dentro
    }

    [Fact]
    public async Task Admin_ResetsPassword_OldOneStopsWorking()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        await app.CreateUserAsync("bob@test.it");
        using var http = await app.LoginAsync("capo@test.it");
        var admin = new RemoteUserAdminService(http);

        var changed = TestApp.Password + "2"; // derivata da quella di test: niente credenziali letterali nel repo
        await admin.UpdateUserAsync("bob@test.it", new UpdateUserRequest(null, IsAdmin: false, NewPassword: changed));

        Assert.Equal(HttpStatusCode.OK, await LoginStatusAsync(app, "bob@test.it", changed));
        Assert.NotEqual(HttpStatusCode.OK, await LoginStatusAsync(app, "bob@test.it", TestApp.Password));
    }

    [Fact]
    public async Task WeakPassword_IsRefused_AndNothingChanges()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        await app.CreateUserAsync("bob@test.it");
        using var http = await app.LoginAsync("capo@test.it");
        var admin = new RemoteUserAdminService(http);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            admin.UpdateUserAsync("bob@test.it", new UpdateUserRequest("Bob", IsAdmin: true, NewPassword: "abc")));
        Assert.DoesNotContain("HTTP 400", ex.Message);

        Assert.Equal(new UserAdminDto("bob@test.it", null, false, false), Assert.Single(await admin.GetUserDetailsAsync(), u => u.UserName == "bob@test.it"));
        Assert.Equal(HttpStatusCode.OK, await LoginStatusAsync(app, "bob@test.it", TestApp.Password));
    }

    [Fact]
    public async Task DisplayName_TooLong_IsRefused()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        await app.CreateUserAsync("bob@test.it");
        using var http = await app.LoginAsync("capo@test.it");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new RemoteUserAdminService(http).UpdateUserAsync("bob@test.it", new UpdateUserRequest(new string('x', 61), false)));
        Assert.Equal("Nome visualizzato: al massimo 60 caratteri.", ex.Message);
    }

    [Fact]
    public async Task Admin_CannotDemoteOrDeleteThemselves()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        using var http = await app.LoginAsync("capo@test.it");
        var admin = new RemoteUserAdminService(http);

        var demote = await Assert.ThrowsAsync<InvalidOperationException>(() => admin.UpdateUserAsync("capo@test.it", new UpdateUserRequest(null, IsAdmin: false)));
        Assert.Equal("Non puoi toglierti da solo il ruolo di amministratore.", demote.Message);
        var delete = await Assert.ThrowsAsync<InvalidOperationException>(() => admin.DeleteUserAsync("CAPO@test.it")); // stesso account, maiuscole diverse
        Assert.Equal("Non puoi cancellare il tuo account.", delete.Message);

        Assert.True(Assert.Single(await admin.GetUserDetailsAsync()).IsAdmin);
        // Il proprio nome invece si può cambiare, senza perdere la sessione.
        await admin.UpdateUserAsync("capo@test.it", new UpdateUserRequest("Capo", IsAdmin: true));
        Assert.Equal("Capo", Assert.Single(await admin.GetUserDetailsAsync()).DisplayName);
    }

    [Fact]
    public async Task LastAdmin_IsAlwaysKept()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserAdmin>();

        // Chiamante che non è il bersaglio (l'API lo esclude già con "non te stesso"): la regola regge anche da sola.
        var demote = await Assert.ThrowsAsync<ArgumentException>(() => users.UpdateAsync("altro@test.it", null, "capo@test.it", new UpdateUserRequest(null, false)));
        Assert.Equal("Deve restare almeno un amministratore.", demote.Message);
        var delete = await Assert.ThrowsAsync<ArgumentException>(() => users.DeleteAsync("altro@test.it", "capo@test.it"));
        Assert.Equal("Deve restare almeno un amministratore.", delete.Message);
        Assert.True(Assert.Single(await users.ListAsync("capo@test.it")).IsAdmin);
    }

    [Fact]
    public async Task WithTwoAdmins_OneCanDemoteAndDeleteTheOther()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        await app.CreateUserAsync("vice@test.it", admin: true);
        using var http = await app.LoginAsync("capo@test.it");
        var admin = new RemoteUserAdminService(http);

        await admin.UpdateUserAsync("vice@test.it", new UpdateUserRequest(null, IsAdmin: false));
        Assert.False(Assert.Single(await admin.GetUserDetailsAsync(), u => u.UserName == "vice@test.it").IsAdmin);
        await admin.UpdateUserAsync("vice@test.it", new UpdateUserRequest(null, IsAdmin: true));
        await admin.DeleteUserAsync("vice@test.it");
        Assert.Equal(new[] { "capo@test.it" }, await admin.GetUsersAsync());
    }

    [Fact]
    public async Task Admin_DeletesAUser_SessionsAndMembershipsGo()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        await app.CreateUserAsync("bob@test.it");
        using var bob = await app.LoginAsync("bob@test.it");
        var dbf = app.Services.GetRequiredService<IDbContextFactory<AppDb>>();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            var channel = new ChannelEntity { Name = "segreto", IsPrivate = true, CreatedAt = DateTimeOffset.UtcNow, CreatedBy = "capo@test.it" };
            db.Channels.Add(channel);
            await db.SaveChangesAsync();
            db.ChannelMembers.Add(new ChannelMemberEntity { ChannelId = channel.Id, UserName = "bob@test.it", AddedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        using var http = await app.LoginAsync("capo@test.it");
        var admin = new RemoteUserAdminService(http);

        await admin.DeleteUserAsync("bob@test.it");

        Assert.Equal(new[] { "capo@test.it" }, await admin.GetUsersAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await bob.GetAsync("api/account/me")).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, await LoginStatusAsync(app, "bob@test.it", TestApp.Password));
        await using (var db = await dbf.CreateDbContextAsync())
        {
            Assert.False(await db.ChannelMembers.AnyAsync(m => m.UserName == "bob@test.it"));
            Assert.False(await db.UserSessions.AnyAsync(s => s.UserName == "bob@test.it" && s.RevokedAt == null));
        }
        // Di nuovo: non esiste più.
        var again = await Assert.ThrowsAsync<InvalidOperationException>(() => admin.DeleteUserAsync("bob@test.it"));
        Assert.Equal("Utente non trovato.", again.Message);
    }

    [Fact]
    public async Task NonAdmin_CannotEditOrDelete()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        await app.CreateUserAsync("bob@test.it");
        using var http = await app.LoginAsync("bob@test.it");
        var bob = new RemoteUserAdminService(http);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => bob.GetUserDetailsAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => bob.UpdateUserAsync("bob@test.it", new UpdateUserRequest(null, IsAdmin: true)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => bob.DeleteUserAsync("capo@test.it"));

        using var capo = await app.LoginAsync("capo@test.it");
        var all = await new RemoteUserAdminService(capo).GetUserDetailsAsync();
        Assert.Equal(2, all.Count);
        Assert.False(Assert.Single(all, u => u.UserName == "bob@test.it").IsAdmin);
    }

    [Fact]
    public async Task UnknownUser_IsReported()
    {
        using var app = new TestApp();
        await app.CreateUserAsync("capo@test.it", admin: true);
        using var http = await app.LoginAsync("capo@test.it");

        var r = await http.PutAsJsonAsync("api/admin/users/nessuno%40test.it", new UpdateUserRequest(null, false));
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        Assert.Equal("Utente non trovato.", await r.Content.ReadAsStringAsync());
    }

    static async Task<HttpStatusCode> LoginStatusAsync(TestApp app, string email, string password)
    {
        using var http = app.CreateClient();
        return (await http.PostAsJsonAsync("/identity/login", new { email, password })).StatusCode;
    }

    static async Task<int> CountUsersAsync(TestApp app)
    {
        using var http = await app.LoginAsync("capo@test.it");
        return (await new RemoteUserAdminService(http).GetUsersAsync()).Count;
    }
}
