using System.Net.Http.Json;
using System.Text.Json;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// 👍 e 👎 sulle risposte degli agenti: diventano esempi nelle istruzioni per le richieste simili, solo in quel canale.
public sealed class AgentVotesTests : IAsyncLifetime
{
    const string Request = "prepara listino prezzi cliente Rossi", Similar = "prepara listino prezzi cliente Bianchi";
    const string Liked = "Risposta apprezzata", Disliked = "Risposta non gradita";

    TestApp app = null!;
    FakeLlm llm = null!;
    HttpClient alice = null!, bob = null!;
    int channel;

    public async Task InitializeAsync()
    {
        llm = await FakeLlm.StartAsync("ecco il listino in tabella");
        app = new TestApp();
        LocalAgentConfig Agent(string name, string model, params string[] tools) => new()
        {
            Name = name, Prompt = "p", Tools = [.. tools],
            Llm = new() { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", ApiKey = "k", DefaultModel = model },
        };
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(new AgentSettings
        {
            LocalAgents = [Agent("Vendite", "vendite", AgentTools.Memory), Agent("Smemorato", "smemorato"),
                Agent("Capo", "capo", AgentTools.Collaborate), Agent("Esperto", "esperto", AgentTools.Memory), Agent("Muto", "muto"), Agent("Prende", "prende", AgentTools.Collaborate),
                Agent("Curioso", """tool:ask_question:{"question":"Con IVA?","options":["Sì","No"]}""", AgentTools.Ask, AgentTools.Memory)],
        }));
        app.Services.GetRequiredService<MemoryStore>().UseEmbedder(new FakeEmbedder());
        await app.CreateUserAsync("alice@test.it");
        await app.CreateUserAsync("bob@test.it");
        alice = await app.LoginAsync("alice@test.it");
        bob = await app.LoginAsync("bob@test.it");
        channel = await ChannelAsync("vendite", "Vendite", "Smemorato", "Capo", "Esperto", "Muto", "Curioso", "Prende");
    }

    public async Task DisposeAsync() { alice.Dispose(); bob.Dispose(); app.Dispose(); await llm.DisposeAsync(); }

    async Task<int> ChannelAsync(string name, params string[] agents)
    {
        var id = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest(name))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;
        foreach (var a in agents) (await alice.PostAsJsonAsync($"/api/workspace/channels/{id}/agents", new { name = a })).EnsureSuccessStatusCode();
        return id;
    }

    static async Task<T> UntilAsync<T>(Func<Task<T?>> probe, string what) where T : class
    {
        for (var i = 0; i < 150; i++)
        {
            if (await probe() is { } found) return found;
            await Task.Delay(100);
        }
        throw new TimeoutException(what);
    }

    Task<AppDb> DbAsync() => app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync();

    // Chiede qualcosa in chat e aspetta la risposta registrata di `author` (di solito chi è stato menzionato).
    async Task<AgentReplyEntity> AskAsync(string agent, string text, int? ch = null, string? author = null)
    {
        var c = ch ?? channel;
        await using var before = await DbAsync();
        var last = await before.AgentReplies.MaxAsync(r => (long?)r.MessageId) ?? 0;
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{c}/messages", new NewMessageRequest($"@{agent} {text}"))).EnsureSuccessStatusCode();
        return await UntilAsync(async () =>
        {
            await using var db = await DbAsync();
            return await db.AgentReplies.AsNoTracking().FirstOrDefaultAsync(r => r.MessageId > last && r.Agent == (author ?? agent));
        }, "risposta registrata");
    }

    static async Task ReactAsync(HttpClient who, AgentReplyEntity r, string emoji) =>
        (await who.PostAsJsonAsync($"/api/workspace/channels/{r.ChannelId}/messages/{r.MessageId}/reactions", new ReactionRequest(emoji))).EnsureSuccessStatusCode();

    async Task<bool> IndexedAsync(long messageId)
    {
        await using var db = await DbAsync();
        return await db.Database.SqlQuery<bool>($"""SELECT "Embedding" IS NOT NULL AS "Value" FROM "AgentReplies" WHERE "MessageId" = {messageId}""").SingleAsync();
    }

    Task WaitIndexedAsync(AgentReplyEntity r) => UntilAsync(async () => await IndexedAsync(r.MessageId) ? "" : null, "voto indicizzato");

    [Fact]
    public async Task ALike_BecomesAnExampleForSimilarRequests_UntilRemoved()
    {
        var reply = await AskAsync("Vendite", Request);
        Assert.Equal(($"@Vendite {Request}", "vendite", channel), (reply.Request, reply.Model, reply.ChannelId));
        Assert.False(await IndexedAsync(reply.MessageId)); // senza voti nessun embedding

        await ReactAsync(alice, reply, Reactions.Like);
        await WaitIndexedAsync(reply);
        await AskAsync("Vendite", Similar);
        var seen = llm.SystemSeen["vendite"];
        Assert.Contains(Liked, seen);
        Assert.Contains(Request, seen);
        Assert.Contains("ecco il listino in tabella", seen);
        Assert.DoesNotContain(Disliked, seen);

        await AskAsync("Vendite", "traduci questo paragrafo inglese"); // richiesta diversa
        Assert.DoesNotContain(Liked, llm.SystemSeen["vendite"]);

        await ReactAsync(alice, reply, Reactions.Like); // secondo clic: voto tolto
        await AskAsync("Vendite", Similar);
        Assert.DoesNotContain(Liked, llm.SystemSeen["vendite"]);
    }

    [Fact]
    public async Task VotesStayInTheirChannel()
    {
        var reply = await AskAsync("Vendite", Request);
        await ReactAsync(alice, reply, Reactions.Like);
        await WaitIndexedAsync(reply);
        await AskAsync("Vendite", Similar, await ChannelAsync("altro", "Vendite"));
        Assert.DoesNotContain(Liked, llm.SystemSeen["vendite"]);
    }

    [Fact]
    public async Task OnePersonOneVote_TheLastCounts_AndTiesTeachNothing()
    {
        var reply = await AskAsync("Vendite", Request);
        await ReactAsync(alice, reply, Reactions.Like);
        await ReactAsync(alice, reply, Reactions.Dislike); // ha cambiato idea senza togliere il 👍
        await WaitIndexedAsync(reply);
        var votes = app.Services.GetRequiredService<AgentVotes>();
        var query = (await app.Services.GetRequiredService<MemoryStore>().TryEmbedAsync(Similar))!;
        Assert.False(Assert.Single(await votes.SearchAsync("vendite", channel, query, 5)).Liked); // il nome non distingue le maiuscole

        await AskAsync("Vendite", Similar);
        Assert.Contains(Disliked, llm.SystemSeen["vendite"]);

        await ReactAsync(bob, reply, Reactions.Like); // 1 a 1
        Assert.Empty(await votes.SearchAsync("Vendite", channel, query, 5));
    }

    [Fact]
    public async Task OtherEmoji_AreNotVotes()
    {
        var reply = await AskAsync("Vendite", Request);
        await ReactAsync(alice, reply, "🎉");
        Assert.Equal(0, await app.Services.GetRequiredService<AgentVotes>().IndexAsync());
        Assert.False(await IndexedAsync(reply.MessageId));
    }

    [Fact]
    public async Task WithoutTheMemoryPermission_NoExamples()
    {
        var reply = await AskAsync("Smemorato", Request);
        await ReactAsync(alice, reply, Reactions.Like);
        await WaitIndexedAsync(reply);
        await AskAsync("Smemorato", Similar);
        Assert.DoesNotContain(Liked, llm.SystemSeen["smemorato"]);
    }

    [Fact]
    public async Task ADelegatesAnswer_CanBeVotedToo()
    {
        var reply = await AskAsync("Capo", Request, author: "Esperto"); // Capo consulta Esperto con ask_agent
        Assert.Equal("dammi un parere", reply.Request); // la domanda ricevuta, non la richiesta fatta a Capo
        await ReactAsync(alice, reply, Reactions.Like);
        await WaitIndexedAsync(reply);
        await AskAsync("Esperto", "dammi un parere"); // il voto vale per lui, chiunque gli faccia la richiesta
        Assert.Contains(Liked, llm.SystemSeen["esperto"]);
    }

    [Fact]
    public async Task TaskResults_CanBeVoted()
    {
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/tasks", new NewTaskRequest(Request, "in tabella", "Vendite"))).EnsureSuccessStatusCode();
        var reply = await UntilAsync(async () =>
        {
            await using var db = await DbAsync();
            return await db.AgentReplies.AsNoTracking().FirstOrDefaultAsync(r => r.Agent == "Vendite");
        }, "risultato del task registrato");
        Assert.Equal($"{Request}\nin tabella", reply.Request);
        await ReactAsync(alice, reply, Reactions.Dislike);
        await WaitIndexedAsync(reply);
        await AskAsync("Vendite", Similar);
        Assert.Contains(Disliked, llm.SystemSeen["vendite"]);
    }

    // Una risposta vuota diventa un segnaposto ("nessuna risposta/risultato"): non è un esempio, nemmeno se votata.
    [Fact]
    public async Task EmptyAnswers_AreNotRecorded()
    {
        await AskAsync("Vendite", Request);
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Muto ci sei"))).EnsureSuccessStatusCode();
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/tasks", new NewTaskRequest("lavoro muto", "", "Muto"))).EnsureSuccessStatusCode();
        await UntilAsync(async () =>
        {
            await using var db = await DbAsync();
            return await db.Messages.CountAsync(m => m.Author == "Muto") >= 2 ? "" : null;
        }, "segnaposto pubblicati");
        await AskAsync("Vendite", Similar); // tempo per un'eventuale registrazione di troppo
        await using var check = await DbAsync();
        Assert.False(await check.AgentReplies.AnyAsync(r => r.Agent == "Muto"));
    }

    // L'agente fa una domanda con ask_question: la risposta finale è legata alla richiesta iniziale, non alla scelta sulla card
    // né al messaggio che apre il thread.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterAQuestionCard_TheReplyIsLinkedToTheOriginalRequest(bool inThread)
    {
        long? thread = inThread
            ? (await app.Services.GetRequiredService<WorkspaceStore>().PostAsync(channel, "bob@test.it", AuthorKind.User, "si parla d'altro")).Id : null;
        var text = $"@Curioso {Request}";
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest(text, ParentId: thread))).EnsureSuccessStatusCode();
        var card = await UntilAsync(async () =>
            (await alice.GetFromJsonAsync<List<ActionCardDto>>($"/api/workspace/channels/{channel}/cards"))!.FirstOrDefault(), "card di domanda");
        (await alice.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest(["Sì"], null))).EnsureSuccessStatusCode();
        var replies = await UntilAsync(async () =>
        {
            await using var db = await DbAsync();
            var rows = await db.AgentReplies.AsNoTracking().Where(r => r.Agent == "Curioso").ToListAsync();
            return rows.Count >= 2 ? rows : null; // il messaggio che accompagna la card e la risposta dopo la scelta
        }, "risposte registrate");
        Assert.All(replies, r => Assert.Equal(text, r.Request));

        // Anche gli esempi si cercano con la richiesta iniziale: dopo la scelta sulla seconda card l'agente riceve quello votato.
        await ReactAsync(alice, replies[0], Reactions.Like);
        await WaitIndexedAsync(replies[0]);
        var model = llm.SystemSeen.Keys.Single(k => k.StartsWith("tool:ask_question"));
        var store = app.Services.GetRequiredService<WorkspaceStore>();
        var request = await store.PostAsync(channel, "alice@test.it", AuthorKind.User, Similar, WorkspaceStore.NoMentions);
        var second = await store.CreateCardAsync(channel, "Curioso", "Quale valuta?", CardKind.Single, ["Euro", "Dollari"], false, 24, null, thread, requestId: request.Id);
        llm.SystemSeen.TryRemove(model, out _);
        (await alice.PostAsJsonAsync($"/api/workspace/cards/{second.Id}/answer", new CardAnswerRequest(["Euro"], null))).EnsureSuccessStatusCode();
        Assert.Contains(Liked, await UntilAsync(() => Task.FromResult(llm.SystemSeen.GetValueOrDefault(model)), "esecuzione dopo la seconda card"));
    }

    // Il servizio di embedding è spento quando arriva il voto: il clic riesce lo stesso e il voto si recupera dopo.
    [Fact]
    public async Task AVoteGivenWhileEmbeddingIsDown_IsRecovered()
    {
        var memory = app.Services.GetRequiredService<MemoryStore>();
        var reply = await AskAsync("Vendite", Request);
        var broken = new BrokenEmbedder();
        memory.UseEmbedder(broken);
        await ReactAsync(alice, reply, Reactions.Like);
        await broken.Called.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.False(await IndexedAsync(reply.MessageId));

        memory.UseEmbedder(new FakeEmbedder());
        Assert.Equal(1, await app.Services.GetRequiredService<AgentVotes>().IndexAsync());
        Assert.True(await IndexedAsync(reply.MessageId));
    }

    // Dopo una card l'agente prende il lavoro come task: è della persona e della sua richiesta, non della domanda sulla card.
    [Fact]
    public async Task ATaskTakenAfterACard_IsForTheOriginalRequest()
    {
        var store = app.Services.GetRequiredService<WorkspaceStore>();
        var request = await store.PostAsync(channel, "alice@test.it", AuthorKind.User, $"@Prende {Request}", WorkspaceStore.NoMentions);
        var card = await store.CreateCardAsync(channel, "Prende", "Quale valuta?", CardKind.Single, ["Euro", "Dollari"], false, 24, null, null, requestId: request.Id);
        (await alice.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest(["Euro"], null))).EnsureSuccessStatusCode();
        var task = await UntilAsync(async () =>
        {
            await using var db = await DbAsync();
            return await db.Tasks.AsNoTracking().FirstOrDefaultAsync(t => t.ChannelId == channel);
        }, "task creato");
        Assert.Equal(("alice@test.it", request.Text, (long?)request.Id), (task.CreatedBy, task.Description, task.MessageId));

        // La scelta fatta sulla card arriva al piano e alla composizione, non solo a chi trova il messaggio nel canale.
        var seen = await UntilAsync(() => Task.FromResult(
            llm.PromptsSeen["prende"].Where(p => p.Contains("→ Euro (da alice@test.it)")).ToList() is { Count: >= 2 } found ? found : null), "scelta nel piano e nel task");
        Assert.All(seen, p => Assert.Contains("Quale valuta?", p));
    }

    // Il task lo crea una persona dal messaggio: riceve anche lui la scelta già fatta. Se il collegamento non riesce il task parte lo stesso.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATaskCreatedByAPersonAfterACard_GetsTheChoice(bool linkFails)
    {
        var store = app.Services.GetRequiredService<WorkspaceStore>();
        var request = await store.PostAsync(channel, "alice@test.it", AuthorKind.User, $"@Vendite {Request}", WorkspaceStore.NoMentions);
        var card = await store.CreateCardAsync(channel, "Vendite", "Quale valuta?", CardKind.Single, ["Euro", "Dollari"], false, 24, null, null, requestId: request.Id);
        (await alice.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest(["Euro"], null))).EnsureSuccessStatusCode();
        await using var db = await DbAsync();
        if (linkFails)
            await db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION no_link() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'collegamento rifiutato'; END $$;
                CREATE TRIGGER no_link BEFORE UPDATE OF "TaskId" ON "ActionCards" FOR EACH ROW EXECUTE FUNCTION no_link();
                """);
        var response = await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages/{request.Id}/task", new { });
        response.EnsureSuccessStatusCode();
        var task = (await response.Content.ReadFromJsonAsync<TaskDto>())!;
        await UntilAsync(async () => await db.Tasks.AnyAsync(t => t.Id == task.Id && t.Status == WorkStatus.Done) ? "" : null, "task concluso");
        Assert.Equal(linkFails ? null : task.Id, await db.ActionCards.Where(c => c.Id == card.Id).Select(c => c.TaskId).SingleAsync());
        Assert.Equal(!linkFails, llm.PromptsSeen["vendite"].Any(p => p.Contains("→ Euro (da alice@test.it)")));
    }

    // Una richiesta che il modello di embedding rifiuta sempre non ferma i voti sulle altre, prima o dopo di lei.
    [Fact]
    public async Task ARequestThatCannotBeEmbedded_DoesNotBlockTheOthers()
    {
        var before = await AskAsync("Vendite", Request);
        var bad = await AskAsync("Vendite", "veleno");
        var after = await AskAsync("Vendite", Similar);
        app.Services.GetRequiredService<MemoryStore>().UseEmbedder(new PickyEmbedder());
        foreach (var r in new[] { bad, before, after }) await ReactAsync(alice, r, Reactions.Like);
        await WaitIndexedAsync(before);
        await WaitIndexedAsync(after);
        Assert.False(await IndexedAsync(bad.MessageId));
        Assert.Equal(0, await app.Services.GetRequiredService<AgentVotes>().IndexAsync()); // resta solo quella: il giro finisce
    }

    // Rifiuta l'intera chiamata se contiene "veleno", come un servizio che risponde 500 per un testo.
    sealed class PickyEmbedder : IEmbeddingGenerator<string, Embedding<float>>
    {
        readonly FakeEmbedder inner = new();
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            values.Any(v => v.Contains("veleno")) ? throw new HttpRequestException("testo rifiutato") : inner.GenerateAsync(values, options, cancellationToken);
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    sealed class BrokenEmbedder : IEmbeddingGenerator<string, Embedding<float>>
    {
        public TaskCompletionSource Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            Called.TrySetResult();
            throw new HttpRequestException("embedding spento");
        }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
