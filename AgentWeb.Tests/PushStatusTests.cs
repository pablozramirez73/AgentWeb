using AgentWeb.Shared.Services;
using AgentWeb.Shared.Workspace;

namespace AgentWeb.Tests;

// Testo di stato della pagina Notifiche: un browser con Web Push non deve mai risultare "non supportato" quando
// la configurazione del server non è ancora arrivata o non si è potuta leggere (era il caso del primo disegno).
public sealed class PushStatusTests
{
    static readonly PushConfigDto WebOnly = new("chiave", ["web"]);
    static readonly PushConfigDto WithApns = new("chiave", ["web", "apns"]);

    [Theory]
    [InlineData(false, false, "web", true, "notif.checking")]
    [InlineData(true, true, "web", true, "notif.on")]
    [InlineData(true, false, "web", true, "notif.off")]
    [InlineData(true, false, "web", false, "notif.browserUnsupported")]
    [InlineData(true, false, "apns", true, "notif.serverOff")]   // server senza APNs: il problema è il server, non l'app
    [InlineData(true, false, "apns", false, "notif.serverOff")]
    public void Status_WithWebOnlyServer(bool checkedDevice, bool subscribed, string kind, bool supported, string expected) =>
        Assert.Equal(expected, PushStatus.Key(checkedDevice, subscribed, WebOnly, kind, supported));

    [Fact]
    public void Status_AppWithoutPushEntitlement_OnAnApnsServer() =>
        Assert.Equal("notif.appUnsupported", PushStatus.Key(true, false, WithApns, "apns", supported: false));

    [Theory]
    [InlineData("web")]
    [InlineData("apns")]
    public void Status_WithoutConfig_IsNeverBlamedOnTheDevice(string kind) =>
        Assert.Equal("notif.configUnavailable", PushStatus.Key(true, false, null, kind, supported: true));
}
