using System.Net.Http.Json;
using System.Text.Json;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// Approvazione dei tool nelle deleghe: Capo chiede a Esperto (ask_agent), Esperto vuole write_note. La card Approva/Rifiuta
// va a chi ha avviato la catena (in chat chi ha menzionato Capo, in un task chi l'ha creato); dopo la risposta Esperto
// riprende la sua sessione, la sua risposta compare nel canale e diventa il risultato di ask_agent per Capo, che conclude.
public sealed class DelegationApprovalTests : IAsyncLifetime
{
    TestApp app = null!;
    FakeLlm llm = null!;
    FakeMcp mcp = null!;
    HttpClient alice = null!;
    int channel;

    const string WriteNote = """tool:write_note:{"text":"ciao"}""";

    public async Task InitializeAsync()
    {
        llm = await FakeLlm.StartAsync("risposta");
        mcp = await FakeMcp.StartAsync();
        app = new TestApp();
    }

    public async Task DisposeAsync() { alice?.Dispose(); app.Dispose(); await mcp.DisposeAsync(); await llm.DisposeAsync(); }

    async Task SetupAsync()
    {
        LlmProviderConfig Llm(string model) => new() { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", ApiKey = "k", DefaultModel = model };
        var settings = new AgentSettings
        {
            McpServers = [new McpServerConfig { Name = "note", Url = mcp.Url + "/mcp" }],
            LocalAgents =
            [
                // Il finto LLM "capo" chiama ask_agent verso Esperto e poi risponde "sintesi: <risultato>".
                new LocalAgentConfig { Name = "Capo", Prompt = "Coordini.", Tools = [AgentTools.Collaborate], Llm = Llm("capo") },
                new LocalAgentConfig { Name = "Esperto", Prompt = "Scrivi note.", Tools = [AgentTools.McpPrefix + "note"], Llm = Llm(WriteNote) },
            ],
        };
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(settings));
        await app.CreateUserAsync("alice@test.it");
        alice = await app.LoginAsync("alice@test.it");
        channel = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("deleghe"))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;
        foreach (var agent in new[] { "Capo", "Esperto" })
            (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/agents", new { name = agent })).EnsureSuccessStatusCode();
    }

    async Task<T> WaitAsync<T>(Func<Task<T?>> probe) where T : class
    {
        for (var i = 0; i < 150; i++)
        {
            if (await probe() is { } found) return found;
            await Task.Delay(100);
        }
        throw new TimeoutException("condizione non raggiunta");
    }

    Task<List<MessageDto>> MessagesAsync() => alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{channel}/messages")!;

    Task<ActionCardDto> OpenCardAsync() => WaitAsync(async () =>
        (await alice.GetFromJsonAsync<List<ActionCardDto>>($"/api/workspace/channels/{channel}/cards"))!.FirstOrDefault(c => c.Status == CardStatus.Open));

    async Task AnswerAsync(ActionCardDto card, string choice) =>
        (await alice.PostAsJsonAsync($"/api/workspace/cards/{card.Id}/answer", new CardAnswerRequest([choice], null))).EnsureSuccessStatusCode();

    async Task<(MessageDto Request, ActionCardDto Card)> MentionAndWaitForCardAsync()
    {
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/messages", new NewMessageRequest("@Capo serve una nota"))).EnsureSuccessStatusCode();
        var card = await OpenCardAsync();
        var request = (await MessagesAsync()).Single(m => m.Text == "@Capo serve una nota");
        return (request, card);
    }

    [Fact]
    public async Task InChat_TheDelegatesToolWaitsForTheRequester_ThenTheChainResumes()
    {
        await SetupAsync();
        var (request, card) = await MentionAndWaitForCardAsync();

        Assert.Equal("Capo", card.Author); // la card è di chi ha avviato la catena...
        Assert.Equal("alice@test.it", card.Audience); // ...e la approva chi l'ha menzionato
        Assert.Null(card.TaskId);
        Assert.Contains("Esperto", card.Question); // dice chi vuole lo strumento
        Assert.Contains("write_note", card.Question);
        Assert.Equal(request.Id, (await MessagesAsync()).Single(m => m.Id == card.MessageId).ParentId); // nel thread della richiesta
        Assert.Empty(mcp.Calls);
        // Capo si è fermato con la delega (Terminate): nessuna sintesi prima della risposta, nessun rifiuto "chiedimelo come task".
        Assert.DoesNotContain(await MessagesAsync(), m => m.Author == "Capo" && m.Text.StartsWith("sintesi:"));
        Assert.DoesNotContain(await MessagesAsync(), m => m.Text.Contains("chiedimelo come task"));

        await AnswerAsync(card, "Approva");

        var reply = await WaitAsync(async () => (await MessagesAsync()).FirstOrDefault(m => m.Author == "Capo" && m.Text.StartsWith("sintesi:")));
        Assert.Equal(request.Id, reply.ParentId); // la risposta finale nel thread della richiesta
        Assert.Contains("nota salvata: ciao", reply.Text); // il risultato di ask_agent è la risposta vera di Esperto
        Assert.Equal(["ciao"], mcp.Calls.ToArray()); // eseguito una volta
        Assert.Contains(await MessagesAsync(), m => m.Author == "Esperto" && m.Text.Contains("nota salvata: ciao")); // la delega si vede nel canale
        Assert.DoesNotContain((await alice.GetFromJsonAsync<List<ActionCardDto>>($"/api/workspace/channels/{channel}/cards"))!, c => c.Status == CardStatus.Open);
    }

    // I voti si legano alla domanda che ognuno ha ricevuto, non alla risposta alla card ("Approva") che riattiva la catena.
    [Fact]
    public async Task AfterTheApproval_EachReplyIsLinkedToItsOwnRequest()
    {
        await SetupAsync();
        var (_, card) = await MentionAndWaitForCardAsync();
        await AnswerAsync(card, "Approva");
        var replies = await WaitAsync(async () =>
        {
            await using var db = await app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContextAsync();
            var rows = await db.AgentReplies.AsNoTracking().OrderBy(r => r.MessageId).ToListAsync();
            return rows.Count >= 2 ? rows : null;
        });
        Assert.Equal([("Esperto", "dammi un parere"), ("Capo", "@Capo serve una nota")], replies.Select(r => (r.Agent, r.Request)));
    }

    [Fact]
    public async Task InChat_Rejected_TheDelegatesToolDoesNotRun_AndTheChainIsTold()
    {
        await SetupAsync();
        var (request, card) = await MentionAndWaitForCardAsync();

        await AnswerAsync(card, "Rifiuta");

        var reply = await WaitAsync(async () => (await MessagesAsync()).FirstOrDefault(m => m.Author == "Capo" && m.Text.StartsWith("sintesi:")));
        Assert.Equal(request.Id, reply.ParentId);
        Assert.Contains("alice@test.it", reply.Text); // il rifiuto arriva a Esperto e, tramite la sua risposta, a Capo
        Assert.Empty(mcp.Calls);
    }

    [Fact]
    public async Task InATask_TheDelegatesToolWaitsInTheTaskThread_ThenTheTaskCompletes()
    {
        await SetupAsync();
        var task = (await (await alice.PostAsJsonAsync($"/api/workspace/channels/{channel}/tasks", new NewTaskRequest("prepara la nota", "", "Capo")))
            .Content.ReadFromJsonAsync<TaskDto>())!;

        var card = await OpenCardAsync();
        Assert.Equal(task.Id, card.TaskId);
        Assert.Equal("Capo", card.Author);
        Assert.Contains("Esperto", card.Question);
        Assert.Empty(mcp.Calls);

        await AnswerAsync(card, "Approva");

        var done = await WaitAsync(async () => (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{channel}/tasks"))!
            .FirstOrDefault(t => t.Id == task.Id && t.Status is WorkStatus.Done or WorkStatus.Failed));
        Assert.Equal(WorkStatus.Done, done.Status);
        Assert.StartsWith("sintesi:", done.Result);
        Assert.Contains("nota salvata: ciao", done.Result);
        Assert.Equal(["ciao"], mcp.Calls.ToArray());
    }
}
