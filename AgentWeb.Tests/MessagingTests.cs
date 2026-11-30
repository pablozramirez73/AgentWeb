using System.Net;
using System.Net.Http.Json;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;

namespace AgentWeb.Tests;

// Markdown dei messaggi: struttura, sottoinsieme supportato e soprattutto cosa NON diventa link, immagine o HTML.
public sealed class MessageMarkdownTests
{
    static IReadOnlyList<MdInline> Line(string text) => Assert.IsType<MdParagraph>(Assert.Single(MessageMarkdown.Parse(text))).Inlines;

    [Fact]
    public void Paragraphs_KeepLineBreaks_AndBlankLinesSplitThem()
    {
        var blocks = MessageMarkdown.Parse("uno\ndue\n\ntre");
        Assert.Equal(2, blocks.Count);
        Assert.Equal([new MdText("uno"), MdLineBreak.Instance, new MdText("due")], ((MdParagraph)blocks[0]).Inlines);
    }

    [Fact]
    public void InlineFormatting()
    {
        var i = Line("**g** *c* _c2_ ~~b~~ `x < y`");
        Assert.IsType<MdBold>(i[0]);
        Assert.IsType<MdItalic>(i[2]);
        Assert.IsType<MdItalic>(i[4]);
        Assert.IsType<MdStrike>(i[6]);
        Assert.Equal(new MdCode("x < y"), i[8]);
    }

    [Theory]
    [InlineData("nome_di_variabile_lungo")] // trattini bassi dentro le parole
    [InlineData("2 * 3 * 4")]               // asterischi tra spazi
    [InlineData("costa 5*")]                // asterisco senza chiusura
    [InlineData("<script>alert(1)</script>")]
    public void PlainText_StaysText(string text) => Assert.Equal([new MdText(text)], Line(text));

    [Fact]
    public void Links_OnlyHttp_AndBareUrlsWithoutTrailingPunctuation()
    {
        var link = Assert.IsType<MdLink>(Line("[sito](https://esempio.it/a?b=1)")[0]);
        Assert.Equal("https://esempio.it/a?b=1", link.Url);
        Assert.All(Line("[x](javascript:alert(1)) [y](data:text/html,hi) [z](file:///etc/passwd)"), i => Assert.IsNotType<MdLink>(i));
        var bare = Line("vedi https://esempio.it/doc.");
        Assert.Equal("https://esempio.it/doc", Assert.IsType<MdLink>(bare[1]).Url);
        Assert.Equal(new MdText("."), bare[2]);
    }

    [Fact]
    public void Images_OnlyAttachments()
    {
        var id = new string('a', 32);
        Assert.Equal(new MdImage(id, "foto.png"), Line($"![foto.png](attachment:{id})")[0]);
        Assert.All(Line("![x](https://evil.example/t.png) ![y](attachment:../../etc)"), i => Assert.IsNotType<MdImage>(i));
        Assert.Equal([id], MessageMarkdown.AttachmentIds($"didascalia\n![f](attachment:{id})"));
    }

    [Fact]
    public void Blocks_CodeHeadingsListsQuotes()
    {
        var b = MessageMarkdown.Parse("# Titolo\n```csharp\nvar x = \"**no**\";\n```\n- a\n- **b**\n3. tre\n4. quattro\n> citato\n> ancora");
        Assert.Equal(1, Assert.IsType<MdHeading>(b[0]).Level);
        var code = Assert.IsType<MdCodeBlock>(b[1]);
        Assert.Equal(("var x = \"**no**\";", "csharp"), (code.Code, code.Language)); // dentro il codice niente formattazione
        Assert.Equal(2, Assert.IsType<MdList>(b[2]).Items.Count);
        var ordered = Assert.IsType<MdList>(b[3]);
        Assert.Equal((true, 3, 2), (ordered.Ordered, ordered.Start, ordered.Items.Count));
        Assert.Equal(3, Assert.IsType<MdQuote>(b[4]).Inlines.Count); // due righe + a capo
    }

    [Fact]
    public void PlainText_ForPreviewsAndNotifications()
    {
        var id = new string('b', 32);
        Assert.Equal("Ecco il report pronto 🖼 grafico.png", MessageMarkdown.PlainText($"**Ecco** il _report_ pronto\n![grafico.png](attachment:{id})"));
    }

    [Fact]
    public void DeepNesting_DoesNotRecurseForever()
    {
        var text = string.Concat(Enumerable.Repeat("**_~~", 200)) + "x";
        Assert.NotEmpty(MessageMarkdown.Parse(text));
    }
}

public sealed class MessageMediaTests
{
    static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];

    [Fact]
    public void Sniff_AcceptsRasterImages_RejectsEverythingElse()
    {
        Assert.Equal("image/png", MessageMedia.Sniff(Png));
        Assert.Equal("image/gif", MessageMedia.Sniff("GIF89a......"u8));
        Assert.Null(MessageMedia.Sniff("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"u8));
        Assert.Null(MessageMedia.Sniff("<html>"u8));
    }

    [Theory]
    [InlineData("foto.png", "foto.png")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("C:\\Users\\me\\x](javascript:1).png", "x__javascript:1_.png")] // niente chiusure del Markdown
    [InlineData("", "immagine")]
    public void SafeFileName(string input, string expected) => Assert.Equal(expected, MessageMedia.SafeFileName(input));
}

// Reazioni e immagini via API, con visibilità dei canali ed eventi realtime.
public sealed class ReactionsAndImagesTests : IAsyncLifetime
{
    static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52];

    TestApp app = null!;
    HttpClient alice = null!, bob = null!;
    int channel;

    public async Task InitializeAsync()
    {
        app = new TestApp();
        await app.CreateUserAsync("alice@test.it");
        await app.CreateUserAsync("bob@test.it");
        alice = await app.LoginAsync("alice@test.it");
        bob = await app.LoginAsync("bob@test.it");
        channel = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("foto"))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;
    }

    public Task DisposeAsync() { alice.Dispose(); bob.Dispose(); app.Dispose(); return Task.CompletedTask; }

    async Task<MessageDto> PostAsync(HttpClient who, string text, int? ch = null)
    {
        var c = ch ?? channel;
        (await who.PostAsJsonAsync($"/api/workspace/channels/{c}/messages", new NewMessageRequest(text))).EnsureSuccessStatusCode();
        return (await who.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{c}/messages"))!.Last(m => m.Kind == AuthorKind.User);
    }

    Task<HttpResponseMessage> ReactAsync(HttpClient who, MessageDto m, string emoji) =>
        who.PostAsJsonAsync($"/api/workspace/channels/{m.ChannelId}/messages/{m.Id}/reactions", new ReactionRequest(emoji));

    [Fact]
    public async Task Reactions_Toggle_AreGrouped_AndBroadcast()
    {
        var m = await PostAsync(alice, "si pranza?");
        await using var live = await app.ConnectAsync((await app.LoginTokensAsync("alice@test.it")).AccessToken);
        Assert.True(await live.WatchAsync(channel));

        (await ReactAsync(alice, m, "👍")).EnsureSuccessStatusCode();
        (await ReactAsync(bob, m, "👍")).EnsureSuccessStatusCode();
        (await ReactAsync(bob, m, "🎉")).EnsureSuccessStatusCode();
        var all = (await alice.GetFromJsonAsync<List<ReactionDto>>($"/api/workspace/channels/{channel}/reactions"))!;
        Assert.Equal(["alice@test.it", "bob@test.it"], all.Single(r => r.Emoji == "👍").Users);
        Assert.Equal(["bob@test.it"], all.Single(r => r.Emoji == "🎉").Users);

        (await ReactAsync(bob, m, "🎉")).EnsureSuccessStatusCode(); // secondo clic: tolta
        Assert.DoesNotContain((await alice.GetFromJsonAsync<List<ReactionDto>>($"/api/workspace/channels/{channel}/reactions"))!, r => r.Emoji == "🎉");

        var events = await live.CollectAsync(e => e.Kind == "reactions" && e.MessageId == m.Id, TimeSpan.FromSeconds(5), stopAfter: 4);
        Assert.Equal(4, events.Count);
        Assert.DoesNotContain(events[^1].Reactions!, r => r.Emoji == "🎉");
    }

    [Fact]
    public async Task Reactions_OnlyAllowedEmoji_AndOnlyInVisibleChannels()
    {
        var m = await PostAsync(alice, "ciao");
        Assert.Equal(HttpStatusCode.BadRequest, (await ReactAsync(alice, m, "<b>x</b>")).StatusCode);

        var priv = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("segreto", true))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;
        var secret = await PostAsync(alice, "riservato", priv);
        Assert.Equal(HttpStatusCode.NotFound, (await ReactAsync(bob, secret, "👍")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/workspace/channels/{priv}/reactions")).StatusCode);
        // Un id di un altro canale: il messaggio "non esiste" in questo
        Assert.Equal(HttpStatusCode.NotFound, (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages/{secret.Id}/reactions", new ReactionRequest("👍"))).StatusCode);
    }

    [Fact]
    public async Task Image_BecomesAMessage_AndIsServedOnlyToWhoSeesTheChannel()
    {
        var r = await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/images",
            new NewImageRequest("../vacanze [mare].png", Convert.ToBase64String(Png), "Guardate!"));
        Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
        var m = (await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages"))!.Last();
        var id = Assert.Single(MessageMarkdown.AttachmentIds(m.Text));
        Assert.Equal($"Guardate!\n![vacanze _mare_.png](attachment:{id})", m.Text);

        var img = await bob.GetAsync($"/api/workspace/attachments/{id}");
        Assert.Equal(HttpStatusCode.OK, img.StatusCode);
        Assert.Equal("image/png", img.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", img.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(Png, await img.Content.ReadAsByteArrayAsync());

        // Canale privato: chi non è membro non vede l'immagine nemmeno conoscendo l'id
        var priv = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("privato", true))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{priv}/images", new NewImageRequest("s.png", Convert.ToBase64String(Png)))).EnsureSuccessStatusCode();
        var privId = MessageMarkdown.AttachmentIds((await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{priv}/messages"))!.Last().Text).Single();
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/workspace/attachments/{privId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await alice.GetAsync($"/api/workspace/attachments/{privId}")).StatusCode);
    }

    [Fact]
    public async Task Image_RejectsDisguisedFiles_AndOversize()
    {
        var svg = "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"u8.ToArray();
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/images",
            new NewImageRequest("x.png", Convert.ToBase64String(svg)))).StatusCode);
        var big = new byte[MessageMedia.MaxBytes + 1];
        Png.CopyTo(big, 0);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/images",
            new NewImageRequest("big.png", Convert.ToBase64String(big)))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/images",
            new NewImageRequest("x.png", "non-base64!!"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.GetAsync($"/api/workspace/attachments/{new string('0', 32)}")).StatusCode);
    }
}
