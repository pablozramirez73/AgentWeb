using System.Text.Json;
using AgentWeb.Web;
using Microsoft.Extensions.AI;

namespace AgentWeb.Tests;

// Punto 2 di MAF: la storia della sessione per canale che si salva tra una risposta in chat e la successiva. Solo regole, senza DB.
public sealed class ChannelSessionTests
{
    static FunctionCallContent Call(string id) => new(id, "write_note", new Dictionary<string, object?> { ["text"] = "ciao" });

    [Fact]
    public void Compact_KeepsShortRequests_AndOnlyCompleteToolCalls()
    {
        var prompt = "Conversazione recente:\n" + new string('x', 5000);
        List<ChatMessage> history =
        [
            SessionHistory.Request(prompt, "@Scrivano salva la nota ciao"),
            new(ChatRole.Assistant, [new ToolApprovalRequestContent("req_1", Call("call_1"))]),
            new(ChatRole.User, [new ToolApprovalResponseContent("req_1", true, Call("call_1"))]),
            new(ChatRole.Assistant, [Call("call_1")]), // la stessa chiamata ripetuta dopo l'approvazione: resta una volta
            new(ChatRole.Tool, [new FunctionResultContent("call_1", "nota salvata: ciao")]),
            new(ChatRole.Assistant, [new TextReasoningContent("penso..."), new TextContent("fatto")]),
            new(ChatRole.Assistant, [Call("call_2")]), // senza risultato (giro interrotto): fuori
        ];

        var compact = SessionHistory.Compact(history);

        Assert.Equal([ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.Assistant], compact.Select(m => m.Role));
        Assert.Equal("(Richiesta precedente nel canale: «@Scrivano salva la nota ciao»)", compact[0].Text);
        Assert.DoesNotContain("Conversazione recente", compact[0].Text);
        Assert.Equal("call_1", Assert.IsType<FunctionCallContent>(Assert.Single(compact[1].Contents)).CallId);
        Assert.Equal("nota salvata: ciao", Assert.IsType<FunctionResultContent>(Assert.Single(compact[2].Contents)).Result);
        Assert.Equal("fatto", Assert.IsType<TextContent>(Assert.Single(compact[3].Contents)).Text); // il ragionamento non si conserva
        Assert.DoesNotContain(compact.SelectMany(m => m.Contents), c => c is ToolApprovalRequestContent or ToolApprovalResponseContent);
    }

    [Fact]
    public void Compact_KeepsTheLastTurns_AndShortensLongResults()
    {
        List<ChatMessage> history = [];
        for (var i = 0; i < SessionHistory.MaxTurns + 3; i++)
        {
            history.Add(SessionHistory.Request("prompt", $"richiesta {i}"));
            history.Add(new(ChatRole.Assistant, [Call($"call_{i}")]));
            history.Add(new(ChatRole.Tool, [new FunctionResultContent($"call_{i}", new string('r', SessionHistory.MaxText * 3))]));
            history.Add(new(ChatRole.Assistant, $"risposta {i}"));
        }

        var compact = SessionHistory.Compact(history);

        Assert.Equal(SessionHistory.MaxTurns * 4, compact.Count);
        Assert.Contains("richiesta 3", compact[0].Text); // le prime tre sono uscite
        Assert.Equal(ChatRole.User, compact[0].Role);
        Assert.All(compact.SelectMany(m => m.Contents).OfType<FunctionResultContent>(),
            r => Assert.Equal(SessionHistory.MaxText, Assert.IsType<string>(r.Result).Length));
    }

    // La sessione passa dal JSON (DB, card di approvazione): il marcatore della richiesta deve sopravvivere.
    [Fact]
    public void Compact_RecognisesTheRequest_AfterAJsonRoundTrip()
    {
        List<ChatMessage> history = [SessionHistory.Request("prompt lungo", "che ore sono?"), new(ChatRole.Assistant, "le tre")];
        var json = JsonSerializer.Serialize(history, AIJsonUtilities.DefaultOptions);
        var back = JsonSerializer.Deserialize<List<ChatMessage>>(json, AIJsonUtilities.DefaultOptions)!;

        var compact = SessionHistory.Compact(back);

        Assert.Equal("(Richiesta precedente nel canale: «che ore sono?»)", compact[0].Text);
        Assert.Equal("le tre", compact[1].Text);
    }

    [Fact]
    public void Compact_WithoutARequest_IsEmpty() =>
        Assert.Empty(SessionHistory.Compact([new ChatMessage(ChatRole.Assistant, [Call("c")]), new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c", "x")])]));
}
