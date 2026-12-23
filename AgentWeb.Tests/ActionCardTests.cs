using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// Regole pure delle action card: niente server, niente database.
public sealed class CardRulesTests
{
    [Fact]
    public void NewCard_CleansOptions_AndEnforcesLimits()
    {
        var (q, opts) = CardRules.ValidateNew("  PDF o Markdown? ", [" PDF ", "pdf", "", "Markdown"], CardKind.Single);
        Assert.Equal("PDF o Markdown?", q);
        Assert.Equal(["PDF", "Markdown"], opts); // doppioni (senza maiuscole) e vuote tolte
        Assert.Throws<ArgumentException>(() => CardRules.ValidateNew("q", ["solo una"], CardKind.Single));
        Assert.Throws<ArgumentException>(() => CardRules.ValidateNew("q", Enumerable.Range(0, 9).Select(i => $"o{i}"), CardKind.Multiple));
        Assert.Throws<ArgumentException>(() => CardRules.ValidateNew("q", ["a", new string('x', CardRules.MaxOption + 1)], CardKind.Single));
        Assert.Throws<ArgumentException>(() => CardRules.ValidateNew(" ", ["a", "b"], CardKind.Single));
        Assert.Empty(CardRules.ValidateNew("Come la chiamiamo?", ["ignorata", "anche"], CardKind.Text).Options);
    }

    [Theory]
    [InlineData(CardKind.Single, false, new[] { "PDF" }, null, true)]
    [InlineData(CardKind.Single, false, new[] { "PDF", "Markdown" }, null, false)] // una sola
    [InlineData(CardKind.Single, false, new string[0], "Word", false)]             // "Altro" non consentito
    [InlineData(CardKind.Single, true, new string[0], "Word", true)]
    [InlineData(CardKind.Single, true, new[] { "PDF" }, "Word", false)]            // opzione e testo insieme
    [InlineData(CardKind.Single, false, new[] { "pdf" }, null, false)]             // testo esatto dell'opzione
    [InlineData(CardKind.Multiple, false, new[] { "PDF", "Markdown" }, null, true)]
    [InlineData(CardKind.Multiple, false, new string[0], null, false)]
    [InlineData(CardKind.Multiple, true, new[] { "PDF" }, "Word", true)]
    [InlineData(CardKind.Text, false, new string[0], "Un report breve", true)]
    [InlineData(CardKind.Text, false, new string[0], "   ", false)]
    public void Answer_FollowsTheKindOfTheCard(CardKind kind, bool allowOther, string[] selected, string? other, bool valid)
    {
        List<string> options = kind == CardKind.Text ? [] : ["PDF", "Markdown"];
        var answer = new CardAnswerRequest([.. selected], other);
        if (valid) CardRules.ValidateAnswer(kind, options, allowOther, answer);
        else Assert.Throws<ArgumentException>(() => CardRules.ValidateAnswer(kind, options, allowOther, answer));
    }

    [Fact]
    public void Status_IsDerived_FromAnswerAndExpiry()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(CardStatus.Open, CardRules.StatusOf(new() { ExpiresAt = now.AddHours(1) }, now));
        Assert.Equal(CardStatus.Expired, CardRules.StatusOf(new() { ExpiresAt = now }, now));
        Assert.Equal(CardStatus.Answered, CardRules.StatusOf(new() { ExpiresAt = now.AddHours(-1), AnsweredBy = "a" }, now)); // la risposta resta
    }
}

// Flusso completo: l'agente chiede con ask_question, la persona risponde con la scheda, il task riparte.
public sealed class ActionCardTests : IAsyncLifetime
{
    const string Ask = """tool:ask_question:{"question":"PDF o Markdown?","options":["PDF","Markdown"],"allowOther":false}""";

    TestApp app = null!;
    FakeLlm llm = null!;
    HttpClient alice = null!, bob = null!;
    int channel;

    public async Task InitializeAsync()
    {
        llm = await FakeLlm.StartAsync("risposta");
        app = new TestApp();
        LocalAgentConfig Agent(string name, string model) =>
            new() { Name = name, Prompt = "p", Tools = [AgentTools.Ask], Llm = new() { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", ApiKey = "k", DefaultModel = model } };
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"),
            JsonSerializer.Serialize(new AgentSettings { LocalAgents = [Agent("Cindy", Ask), Agent("Chat", "chat")] }));
        await app.CreateUserAsync("alice@test.it");
        await app.CreateUserAsync("bob@test.it");
        alice = await app.LoginAsync("alice@test.it");
        bob = await app.LoginAsync("bob@test.it");
        channel = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("report"))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;
        foreach (var a in new[] { "Cindy", "Chat" }) (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/agents", new { name = a })).EnsureSuccessStatusCode();
    }

    public async Task DisposeAsync() { alice.Dispose(); bob.Dispose(); app.Dispose(); await llm.DisposeAsync(); }

    int Calls() { lock (llm.Requests) return llm.Requests.Count; }
    Task<List<ActionCardDto>> CardsAsync(HttpClient who) => who.GetFromJsonAsync<List<ActionCardDto>>($"/api/workspace/channels/{channel}/cards")!;
    Task<HttpResponseMessage> AnswerAsync(HttpClient who, long card, List<string>? selected, string? other = null) =>
        who.PostAsJsonAsync($"/api/workspace/cards/{card}/answer", new CardAnswerRequest(selected, other));

    async Task<T> EventuallyAsync<T>(Func<Task<T>> read, Func<T, bool> done)
    {
        for (var i = 0; i < 150; i++) { var v = await read(); if (done(v)) return v; await Task.Delay(100); }
        return await read();
    }

    [Fact]
    public async Task TaskQuestion_HandsTheTaskToTheRequester_AndTheAnswerResumesIt()
    {
        var task = (await (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/tasks/from-text", new { text = "@Cindy prepara il report" })).Content.ReadFromJsonAsync<TaskDto>())!;
        Assert.Equal("Cindy", task.Agent);

        // L'agente ha chiamato ask_question e poi ha risposto con altro testo: il task aspetta comunque la risposta.
        var handed = await EventuallyAsync(async () => (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!.Single(),
            t => t.Assignee == "alice@test.it");
        Assert.Equal(("alice@test.it", false, WorkStatus.Todo), (handed.Assignee, handed.AssigneeIsAgent, handed.Status));
        var card = Assert.Single(await CardsAsync(alice));
        Assert.Equal((task.Id, "alice@test.it", CardKind.Single, CardStatus.Open, "Cindy"), (card.TaskId, card.Audience, card.Kind, card.Status, card.Author));
        Assert.Equal(["PDF", "Markdown"], card.Options);
        // L'avviso del passaggio esce dopo il salvataggio del task: si aspetta anche quello.
        bool HandedOver(MessageDto m) => m.ParentId == task.MessageId && m.Text.Contains("passa a te");
        var messages = await EventuallyAsync(async () => (await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages"))!, all => all.Any(HandedOver));
        Assert.Equal((task.MessageId, "PDF o Markdown?"), messages.Where(m => m.Id == card.MessageId).Select(m => (m.ParentId, m.Text)).Single()); // la domanda è nel thread del task
        Assert.Contains(messages, HandedOver);

        // Solo chi ha chiesto il lavoro risponde; le risposte devono essere tra le opzioni.
        Assert.Equal(HttpStatusCode.Forbidden, (await AnswerAsync(bob, card.Id, ["PDF"])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await AnswerAsync(alice, card.Id, ["Word"])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await AnswerAsync(alice, card.Id, [], "Word")).StatusCode); // "Altro" non consentito

        var before = Calls();
        var answered = await AnswerAsync(alice, card.Id, ["Markdown"]);
        Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
        var dto = (await answered.Content.ReadFromJsonAsync<ActionCardDto>())!;
        Assert.Equal((CardStatus.Answered, "alice@test.it"), (dto.Status, dto.AnsweredBy));
        Assert.Equal(["Markdown"], dto.Selected);
        Assert.Equal(HttpStatusCode.BadRequest, (await AnswerAsync(alice, card.Id, ["PDF"])).StatusCode); // una sola risposta

        // La risposta resta nel thread e il task torna all'agente, con la risposta nel suo prompt.
        messages = (await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages"))!;
        Assert.Contains(messages, m => m.ParentId == task.MessageId && m.Author == "alice@test.it" && m.Text == "Risposta a «PDF o Markdown?»: Markdown");
        await EventuallyAsync(() => Task.FromResult(Calls()), c => c > before);
        Assert.True(Calls() > before);
        Assert.Contains("«PDF o Markdown?» → Markdown (da alice@test.it)", await app.Services.GetRequiredService<WorkspaceStore>().CardAnswersForTaskAsync(task.Id));
    }

    // Risposta salvata fra la lettura della card e il passaggio del task: chi risponde lo vede ancora "In corso" e non lo rimette
    // in coda, quindi deve ripartire dal worker. Il finto LLM, ripartito, fa di nuovo la domanda: la seconda card lo dimostra.
    [Fact]
    public async Task AnswerJustBeforeTheHandover_DoesNotLeaveTheTaskWaiting()
    {
        var dbf = app.Services.GetRequiredService<IDbContextFactory<AppDb>>();
        var fired = 0;
        app.Services.GetRequiredService<WorkspaceBus>().Published += e =>
        {
            if (e is not { Kind: "task", Task: { Status: WorkStatus.Todo, AssigneeIsAgent: false } t } || Interlocked.Exchange(ref fired, 1) == 1) return;
            using var db = dbf.CreateDbContext();
            db.ActionCards.Where(c => c.TaskId == t.Id).ExecuteUpdate(u => u.SetProperty(c => c.AnsweredBy, "alice@test.it")
                .SetProperty(c => c.AnsweredAt, DateTimeOffset.UtcNow).SetProperty(c => c.Selected, new List<string> { "PDF" }));
        };
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/tasks/from-text", new { text = "@Cindy prepara il report" })).EnsureSuccessStatusCode();

        var cards = await EventuallyAsync(() => CardsAsync(alice), c => c.Count == 2);
        Assert.Equal([CardStatus.Answered, CardStatus.Open], cards.Select(c => c.Status));
    }

    // Risposta mentre l'agente sta ancora lavorando (appena la card compare): il task non si chiude con il testo provvisorio,
    // riparte e la risposta è nel suo prompt; l'anteprima del primo giro si svuota.
    [Fact]
    public async Task AnswerWhileTheAgentIsStillWriting_RestartsTheTaskWithTheAnswer()
    {
        var store = app.Services.GetRequiredService<WorkspaceStore>();
        var fired = 0;
        var cleared = 0;
        app.Services.GetRequiredService<WorkspaceBus>().Published += e =>
        {
            if (e is { Kind: "stream", Agent: "Cindy", Text: "", Offset: 0 }) Interlocked.Increment(ref cleared);
            if (e is { Kind: "card", Card: { Status: CardStatus.Open } c } && Interlocked.Exchange(ref fired, 1) == 0)
                store.AnswerCardAsync(c.Id, "alice@test.it", new CardAnswerRequest(["PDF"], null)).GetAwaiter().GetResult();
        };
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/tasks/from-text", new { text = "@Cindy prepara il report" })).EnsureSuccessStatusCode();

        // Il finto LLM, ripartito, fa di nuovo la domanda: stavolta resta aperta e il task aspetta.
        var cards = await EventuallyAsync(() => CardsAsync(alice), c => c.Count == 2);
        Assert.Equal([CardStatus.Answered, CardStatus.Open], cards.Select(c => c.Status));
        Assert.Contains(llm.PromptsSeen[Ask], p => p.Contains("«PDF o Markdown?» → PDF"));
        Assert.Equal(1, cleared);
        var waiting = await EventuallyAsync(async () => (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!.Single(), t => !t.AssigneeIsAgent);
        Assert.Equal((WorkStatus.Todo, "alice@test.it"), (waiting.Status, waiting.Assignee));
    }

    [Fact]
    public async Task ChatQuestion_AnyoneInTheChannelAnswers_OnceOnly_AndTheAgentReplies()
    {
        var store = app.Services.GetRequiredService<WorkspaceStore>();
        await using var live = await app.ConnectAsync((await app.LoginTokensAsync("bob@test.it")).AccessToken);
        Assert.True(await live.WatchAsync(channel));

        var card = await store.CreateCardAsync(channel, "Chat", "Quando ci vediamo?", CardKind.Multiple, ["Lunedì", "Martedì"], true, 24, null, null);
        Assert.Null(card.Audience);
        Assert.Single(await live.CollectAsync(e => e.Kind == "card" && e.Card?.Id == card.Id, TimeSpan.FromSeconds(5), stopAfter: 1));

        // Dieci risposte insieme (due persone, doppio clic): ne passa una sola.
        var before = Calls();
        var codes = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => AnswerAsync(i % 2 == 0 ? alice : bob, card.Id, ["Martedì"], i == 0 ? "anche mercoledì" : null)));
        Assert.Equal(1, codes.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.All(codes.Where(r => r.StatusCode != HttpStatusCode.OK), r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
        Assert.Equal(CardStatus.Answered, Assert.Single(await CardsAsync(bob)).Status);

        // Fuori dai task l'agente che ha chiesto riparte nel thread della domanda.
        var replies = await EventuallyAsync(async () => (await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages"))!
            .Where(m => m.ParentId == card.MessageId).ToList(), r => r.Any(m => m.Author == "Chat"));
        Assert.Contains(replies, m => m.Kind == AuthorKind.User && m.Text.StartsWith("Risposta a «Quando ci vediamo?»"));
        Assert.Contains(replies, m => m.Author == "Chat" && m.Text == "risposta");
        Assert.True(Calls() > before);
    }

    [Fact]
    public async Task ExpiredQuestion_CannotBeAnswered()
    {
        var store = app.Services.GetRequiredService<WorkspaceStore>();
        var card = await store.CreateCardAsync(channel, "Chat", "Va bene venerdì?", CardKind.Single, ["Sì", "No"], false, 1, null, null);
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync())
            await db.ActionCards.Where(c => c.Id == card.Id).ExecuteUpdateAsync(u => u.SetProperty(c => c.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));

        var r = await AnswerAsync(alice, card.Id, ["Sì"]);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("scaduta", await r.Content.ReadAsStringAsync());
        Assert.Equal(CardStatus.Expired, Assert.Single(await CardsAsync(alice)).Status);
    }

    [Fact]
    public async Task PrivateChannelQuestions_DoNotExistForOutsiders()
    {
        var priv = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("riservato", true))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;
        var card = await app.Services.GetRequiredService<WorkspaceStore>().CreateCardAsync(priv, "Chat", "Budget?", CardKind.Text, null, false, 24, null, null);

        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/workspace/channels/{priv}/cards")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await AnswerAsync(bob, card.Id, null, "10k")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AnswerAsync(alice, card.Id, null, "10k")).StatusCode);
    }

    // Un task chiesto da un agente non ha una persona a cui chiedere: lo strumento rifiuta e lo spiega.
    [Fact]
    public async Task TaskRequestedByAnAgent_CannotAskAPerson()
    {
        var store = app.Services.GetRequiredService<WorkspaceStore>();
        var task = (await store.CreateTaskByAgentAsync(channel, "Chat", "sotto-lavoro", "", "Cindy", 5))!;
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            store.CreateCardAsync(channel, "Cindy", "PDF?", CardKind.Single, ["PDF", "MD"], false, 24, task.Id, null));
        Assert.Contains("l'ha chiesto l'agente Chat", ex.Message);
    }
}
