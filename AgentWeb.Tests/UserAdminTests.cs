using AgentWeb.Shared.Workspace;
using AgentWeb.Web;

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

    static async Task<int> CountUsersAsync(TestApp app)
    {
        using var http = await app.LoginAsync("capo@test.it");
        return (await new RemoteUserAdminService(http).GetUsersAsync()).Count;
    }
}
