using System.Net.Http.Json;
using System.Text.Json;
using AgentWeb.Shared.Agents;
using AgentWeb.Shared.Workspace;
using AgentWeb.Web;
using Microsoft.Extensions.AI;

namespace AgentWeb.Tests;

// Il ragionamento dei modelli che "pensano" non compare nelle risposte degli agenti.
public sealed class ReasoningFilterTests
{
    [Theory]
    [InlineData("<think>devo salutare</think>\n\nCiao!", "Ciao!")]
    [InlineData("<THINKING>\nragiono\n</THINKING>Risposta", "Risposta")]
    [InlineData("Prima <reasoning type=\"x\">nascosto</reasoning>dopo", "Prima dopo")]
    [InlineData("<thought>a</thought>uno<think>b</think> due", "uno due")]
    [InlineData("ragiono senza tag di apertura\n</think>\nRisposta", "Risposta")] // template che apre <think> nel prompt
    [InlineData("Risposta<think>troncato senza chiusura", "Risposta")]
    [InlineData("Thinking...\nvaluto le opzioni\n...done thinking.\n\nRisposta", "Risposta")] // `ollama run` come runtime del daemon
    [InlineData("<|channel|>analysis<|message|>ragiono<|end|><|start|>assistant<|channel|>final<|message|>Risposta<|return|>", "Risposta")]
    public void Strip_RemovesTheReasoning(string input, string expected) =>
        Assert.Equal(expected, ReasoningFilter.Strip(input));

    [Theory]
    [InlineData("Risposta normale, senza ragionamento.")]
    [InlineData("Usa <b>grassetto</b> e x < y > z")]
    [InlineData("Il tag <thinker> non è ragionamento")]
    [InlineData("")]
    public void Strip_LeavesNormalTextUntouched(string input) =>
        Assert.Equal(input, ReasoningFilter.Strip(input));

    // I tag possono arrivare spezzati in qualsiasi punto tra un chunk e l'altro.
    [Theory]
    [InlineData("Inizio <think>ragiono a lungo</think>fine", "Inizio fine")]
    [InlineData("<think>\nragiono\n</think>Risposta <b>ok</b>", "Risposta <b>ok</b>")]
    [InlineData("a <thinking attr=\"1\">x</thinking>b <thinker>", "a b <thinker>")]
    [InlineData("Risposta<think>troncata", "Risposta")]
    [InlineData("Testo con < e <th finale", "Testo con < e <th finale")]
    public void StreamFilter_HandlesTagsSplitAcrossChunks(string input, string expected)
    {
        for (var size = 1; size <= input.Length; size++)
        {
            var filter = new ReasoningStreamFilter();
            var output = new System.Text.StringBuilder();
            for (var i = 0; i < input.Length; i += size) output.Append(filter.Push(input.Substring(i, Math.Min(size, input.Length - i))));
            output.Append(filter.Flush());
            Assert.Equal(expected, output.ToString().TrimStart('\n'));
        }
    }

    [Fact]
    public async Task ChatClient_FiltersFullAndStreamingResponses_AndKeepsReasoningContentOut()
    {
        var inner = new ScriptedChatClient(["<thi", "nk>ragiono</th", "ink>Ri", "sposta"]);
        using var client = new ReasoningFilterChatClient(inner);

        var full = await client.GetResponseAsync([new(ChatRole.User, "ciao")]);
        Assert.Equal("Risposta", full.Text);

        var streamed = string.Concat(await client.GetStreamingResponseAsync([new(ChatRole.User, "ciao")]).Select(u => u.Text).ToListAsync());
        Assert.Equal("Risposta", streamed);
    }

    // Provider vero (protocollo OpenAI) che mette il ragionamento nel testo: il test delle Impostazioni non lo mostra.
    [Fact]
    public async Task ProviderTest_DoesNotShowTheReasoning()
    {
        await using var fake = await FakeLlm.StartAsync("<think>l'utente vuole una parola</think>\nok");
        var result = await LlmClients.TestAsync(new LlmProviderConfig { Kind = LlmKinds.OpenAI, Url = fake.Url + "/v1", ApiKey = "k", DefaultModel = "finto" }, default);
        Assert.Contains("risponde: ok", result);
        Assert.DoesNotContain("think", result);
        Assert.DoesNotContain("vuole una parola", result);
    }

    sealed class ScriptedChatClient(string[] chunks) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, chunks.Select(c => (AIContent)new TextContent(c)).ToList())));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var c in chunks) { await Task.Yield(); yield return new ChatResponseUpdate(ChatRole.Assistant, c) { MessageId = "m1" }; }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}

// Dal capo alla coda: un agente in un canale con un modello che "pensa" nel testo risponde senza il ragionamento,
// sia nel messaggio salvato sia nel risultato del task.
public sealed class ReasoningInChannelTests : IAsyncLifetime
{
    TestApp app = null!;
    FakeLlm llm = null!;

    public async Task InitializeAsync()
    {
        llm = await FakeLlm.StartAsync("<think>\nL'utente saluta. Rispondo in breve.\n</think>\n\nCiao, come posso aiutarti?");
        app = new TestApp();
        var settings = new AgentSettings
        {
            LocalAgents = [new() { Name = "Pensatore", Prompt = "Rispondi.", Llm = new() { Kind = LlmKinds.OpenAI, Url = llm.Url + "/v1", ApiKey = "k", DefaultModel = "pensatore" } }],
        };
        await File.WriteAllTextAsync(Path.Combine(app.Dir, "agentsettings.json"), JsonSerializer.Serialize(settings));
        await app.CreateUserAsync("alice@test.it");
    }

    public async Task DisposeAsync() { app.Dispose(); await llm.DisposeAsync(); }

    [Fact]
    public async Task AgentReply_AndTaskResult_HaveNoReasoning()
    {
        using var alice = await app.LoginAsync("alice@test.it");
        var c = (await (await alice.PostAsJsonAsync("/api/workspace/channels", new NewChannelRequest("pensieri"))).Content.ReadFromJsonAsync<ChannelDto>())!.Id;
        (await alice.PostAsJsonAsync($"/api/workspace/channels/{c}/agents", new { name = "Pensatore" })).EnsureSuccessStatusCode();

        await alice.PostAsJsonAsync($"/api/workspace/channels/{c}/messages", new NewMessageRequest("@Pensatore ciao"));
        MessageDto? reply = null;
        for (var i = 0; i < 150 && reply is null; i++)
        {
            await Task.Delay(100);
            reply = (await alice.GetFromJsonAsync<List<MessageDto>>($"/api/workspace/channels/{c}/messages"))!.FirstOrDefault(m => m.Author == "Pensatore");
        }
        Assert.NotNull(reply);
        Assert.Equal("Ciao, come posso aiutarti?", reply.Text);

        var task = (await (await alice.PostAsJsonAsync($"/api/workspace/channels/{c}/tasks", new NewTaskRequest("saluto", "saluta", "Pensatore"))).Content.ReadFromJsonAsync<TaskDto>())!;
        TaskDto? done = null;
        for (var i = 0; i < 150 && done is null; i++)
        {
            await Task.Delay(100);
            done = (await alice.GetFromJsonAsync<List<TaskDto>>($"/api/workspace/channels/{c}/tasks"))!
                .FirstOrDefault(t => t.Id == task.Id && t.Status is WorkStatus.Done or WorkStatus.Failed);
        }
        Assert.NotNull(done);
        Assert.Equal(WorkStatus.Done, done.Status);
        Assert.DoesNotContain("think", done.Result);
        Assert.DoesNotContain("Rispondo in breve", done.Result);
    }
}
