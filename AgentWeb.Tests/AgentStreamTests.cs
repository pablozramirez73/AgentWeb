using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;

namespace AgentWeb.Tests;

// Anteprima delle risposte (eventi "stream"): regole su delta, raggruppamento, marcatori e ragionamento, senza I/O.
public sealed class AgentStreamTests
{
    // Orologio manuale: il raggruppamento dei delta dipende solo da quanto tempo "passa" nel test.
    sealed class ManualClock : TimeProvider
    {
        long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public void Advance(TimeSpan by) => ticks += by.Ticks;
    }

    readonly ManualClock clock = new();
    readonly List<WorkspaceEvent> events = [];

    AgentStream New(long? parentId = null) =>
        new(events.Add, clock, channelId: 7, agent: "Capo", parentId, ["TASK:", "PER TE:", "SECRET:"]);

    // Il testo che vede un client applicando gli eventi come Channels.razor (Offset 0 = riparti, altrimenti accoda).
    static string Replay(IEnumerable<WorkspaceEvent> events)
    {
        var text = new StringBuilder();
        foreach (var e in events.Where(e => e.Typing))
        {
            if (e.Offset is null or 0) text.Clear();
            Assert.Equal(text.Length, e.Offset ?? 0); // nessun buco, nessuna sovrapposizione
            text.Append(e.Text);
        }
        return text.ToString();
    }

    [Fact]
    public void Deltas_AreGroupedByInterval_AndRebuildTheText()
    {
        var s = New(parentId: 42);
        s.Push("Ciao");                   // il primo pezzo esce subito
        s.Push(", come");                 // entro l'intervallo: trattenuto
        s.Push(" stai");
        Assert.Single(events);
        clock.Advance(AgentStream.Interval);
        s.Push("?");                      // intervallo passato: esce tutto quello in attesa
        Assert.Equal(2, events.Count);
        s.Push(" Bene");
        s.Flush();                        // es. prima di uno strumento
        s.End();

        Assert.Equal("Ciao, come stai? Bene", Replay(events));
        Assert.All(events, e => Assert.Equal(("stream", 7, "Capo", (long?)42), (e.Kind, e.ChannelId, e.Agent, e.ParentId)));
        Assert.False(events[^1].Typing); // la fine
        Assert.Equal("Ciao, come stai? Bene", s.Sent);
    }

    [Theory]
    [InlineData("TASK: preparo il piano")]
    [InlineData("  task: in minuscolo")]
    [InlineData("PER TE: serve la tua chiave")]
    [InlineData("SECRET: API_KEY | dammi la chiave")]
    [InlineData("<|channel|>analysis<|message|>ragiono<|end|><|start|>assistant<|channel|>final<|message|>Risposta")]
    public void Markers_NeverLeaveAsText_EvenSplitIntoSingleCharacters(string reply)
    {
        var s = New();
        foreach (var c in reply) { s.Push(c.ToString()); clock.Advance(AgentStream.Interval); }
        s.Flush();
        s.End();
        Assert.Empty(events); // niente anteprima, neppure la fine (non era mai iniziata)
    }

    [Fact]
    public void TextThatOnlyStartsLikeAMarker_IsReleasedWhenItDiffers()
    {
        var s = New();
        s.Push("Tas");                    // potrebbe essere "TASK:"
        Assert.Empty(events);
        s.Push("kforce pronta");
        Assert.Equal("Taskforce pronta", Replay(events));
    }

    // "ragionamento…</think>risposta" (template che apre il tag nel prompt): appena arriva la chiusura l'anteprima riparte pulita.
    [Fact]
    public void OrphanClosingTag_RestartsThePreviewWithoutTheReasoning()
    {
        var s = New();
        s.Push("devo salutare");
        clock.Advance(AgentStream.Interval);
        s.Push("\n</th");
        clock.Advance(AgentStream.Interval);
        s.Push("ink>\n\nCiao!");
        clock.Advance(AgentStream.Interval);
        s.Push(" Come va?");
        s.Flush();

        Assert.Equal("Ciao! Come va?", Replay(events));
        Assert.Equal(0, events.Last(e => e.Text!.StartsWith("Ciao")).Offset);
    }

    [Fact]
    public void Reset_EmptiesThePreview_AndEndIsSentOnce()
    {
        var s = New();
        s.Push("primo tentativo");
        s.Reset();                        // il modello riparte (es. senza strumenti)
        s.Push("secondo");
        s.End();
        s.End();
        s.Push("dopo la fine");           // ignorato

        Assert.Equal("secondo", Replay(events));
        Assert.Single(events, e => !e.Typing);
    }
}

// Dal capo alla coda: la risposta di un agente arriva sull'hub a pezzi mentre la scrive (MessagePack, come l'app MAUI),
// senza ragionamento né marcatori, e il messaggio salvato ha lo stesso testo.
public sealed class AgentStreamInChannelTests : IAsyncLifetime
{
    const string Reasoning = "L'utente saluta, rispondo con calma";
    const string Answer = "Ciao! Ti rispondo un pezzo alla volta, mentre scrivo la risposta.";

    TestApp app = null!;
    FakeLlm llm = null!, planner = null!;

    public async Task InitializeAsync()
    {
        llm = await FakeLlm.StartAsync($"<think>\n{Reasoning}\n</think>\n\n{Answer}");
        planner = await FakeLlm.StartAsync("TASK: preparo la scaletta");
        app = new TestApp();
        LlmProviderConfig Llm(FakeLlm f) => new() { Kind = LlmKinds.OpenAI, Url = f.Url + "/v1", ApiKey = "k", DefaultModel = "scrittore" };
        var settings = new AgentSettings
        {
            LocalAgents =
            [
                new() { Name = "Scrittore", Prompt = "Rispondi.", Llm = Llm(llm) },
                new() { Name = "Pianificatore", Prompt = "Pianifica.", Llm = Llm(planner) },
            ],
        };
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(settings));
        await app.CreateUserAsync("alice@test.it");
    }

    public async Task DisposeAsync() { app.Dispose(); await llm.DisposeAsync(); await planner.DisposeAsync(); }

    async Task<(HttpClient Http, Live Live, int Channel)> ChannelWithAsync(string agent)
    {
        var token = (await app.LoginTokensAsync("alice@test.it")).AccessToken;
        var http = app.Bearer(token);
        var channel = (await (await http.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("anteprima-" + agent))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;
        (await http.PostAsJsonAsync($"/api/workspace/channels/{channel}/agents", new { name = agent })).EnsureSuccessStatusCode();
        var live = await app.ConnectAsync(token, messagePack: true);
        Assert.True(await live.WatchAsync(channel));
        return (http, live, channel);
    }

    // Gli eventi del canale fino al messaggio dell'agente che soddisfa done (incluso), poi ancora un attimo per la fine dello stream.
    static async Task<List<WorkspaceEvent>> UntilAsync(Live live, int channel, Func<MessageDto, bool> done)
    {
        var got = new List<WorkspaceEvent>();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && !got.Any(e => e is { Kind: "message", Message: { } m } && done(m)))
            got.AddRange(await live.CollectAsync(e => e.ChannelId == channel, TimeSpan.FromMilliseconds(200)));
        got.AddRange(await live.CollectAsync(e => e.ChannelId == channel, TimeSpan.FromMilliseconds(500)));
        return got;
    }

    [Fact]
    public async Task Reply_ArrivesAsDeltas_WithoutReasoning_ThenTheSavedMessage()
    {
        var (http, live, channel) = await ChannelWithAsync("Scrittore");
        await using var _ = live;
        using var __ = http;
        (await http.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Scrittore ciao"))).EnsureSuccessStatusCode();

        var events = await UntilAsync(live, channel, m => m.Author == "Scrittore");
        var stream = events.Where(e => e.Kind == "stream").ToList();
        var deltas = stream.Where(e => e.Typing).ToList();
        Assert.NotEmpty(deltas);
        Assert.All(stream, e => Assert.Equal(("Scrittore", (long?)null), (e.Agent, e.ParentId)));

        // Applicati in ordine, i delta ricompongono la risposta: nessun pezzo perso o doppio.
        var text = new StringBuilder();
        foreach (var d in deltas)
        {
            if (d.Offset is null or 0) text.Clear();
            Assert.Equal(text.Length, d.Offset ?? 0);
            text.Append(d.Text);
        }
        var saved = Assert.Single(events, e => e is { Kind: "message", Message.Author: "Scrittore" }).Message!;
        Assert.Equal(Answer, saved.Text);
        Assert.Equal(saved.Text, text.ToString().Trim());
        Assert.DoesNotContain(deltas, d => d.Text!.Contains("think") || d.Text.Contains(Reasoning));

        // La fine dello stream arriva dopo il messaggio salvato: l'anteprima non sparisce prima che ci sia il messaggio.
        var end = events.FindIndex(e => e is { Kind: "stream", Typing: false });
        Assert.True(end > events.FindIndex(e => e is { Kind: "message", Message.Author: "Scrittore" }), "fine prima del messaggio");
    }

    // "TASK: …" diventa un task (e poi il suo risultato nel thread): il marcatore non compare mai come anteprima.
    [Fact]
    public async Task ReplyThatBecomesATask_IsNeverPreviewed()
    {
        var (http, live, channel) = await ChannelWithAsync("Pianificatore");
        await using var _ = live;
        using var __ = http;
        (await http.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Pianificatore organizza la riunione"))).EnsureSuccessStatusCode();

        // Il task riceve la stessa risposta: il risultato arriva nel thread della richiesta.
        var events = await UntilAsync(live, channel, m => m.Author == "Pianificatore" && m.ParentId is not null && m.Text.Contains("scaletta"));
        Assert.Contains(events, e => e is { Kind: "message", Message.Author: "Pianificatore" });
        Assert.DoesNotContain(events, e => e.Kind == "stream" && e.Typing);
    }
}
