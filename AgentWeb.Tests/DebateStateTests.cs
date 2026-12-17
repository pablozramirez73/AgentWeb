using System.Text.Json;
using System.Text.Json.Nodes;
using AGUI.Abstractions;
using AgentWeb.Shared.Debate;

namespace AgentWeb.Tests;

// JSON Patch (RFC 6902) e riduttore dello stato condiviso del dibattito, come li usa il client AG-UI.
public sealed class DebateStateTests
{
    static JsonElement Patch(string json) => JsonDocument.Parse(json).RootElement.Clone();

    static string Apply(string document, string patch) =>
        JsonPatch.Apply(JsonNode.Parse(document), Patch(patch))!.ToJsonString();

    [Theory]
    [InlineData("""{"a":1}""", """[{"op":"replace","path":"/a","value":2}]""", """{"a":2}""")]
    [InlineData("""{"a":1}""", """[{"op":"add","path":"/b","value":[1]}]""", """{"a":1,"b":[1]}""")]
    [InlineData("""{"l":[1,3]}""", """[{"op":"add","path":"/l/1","value":2}]""", """{"l":[1,2,3]}""")]
    [InlineData("""{"l":[1]}""", """[{"op":"add","path":"/l/-","value":2}]""", """{"l":[1,2]}""")]
    [InlineData("""{"a":1,"b":2}""", """[{"op":"remove","path":"/a"}]""", """{"b":2}""")]
    [InlineData("""{"l":[1,2,3]}""", """[{"op":"remove","path":"/l/0"}]""", """{"l":[2,3]}""")]
    [InlineData("""{"a":{"x":1},"b":{}}""", """[{"op":"move","from":"/a/x","path":"/b/y"}]""", """{"a":{},"b":{"y":1}}""")]
    [InlineData("""{"a":[1]}""", """[{"op":"copy","from":"/a","path":"/b"}]""", """{"a":[1],"b":[1]}""")]
    [InlineData("""{"a/b":1,"c~d":2}""", """[{"op":"replace","path":"/a~1b","value":3},{"op":"remove","path":"/c~0d"}]""", """{"a/b":3}""")]
    [InlineData("""{"a":1}""", """[{"op":"test","path":"/a","value":1},{"op":"replace","path":"","value":{"z":0}}]""", """{"z":0}""")]
    [InlineData("""{"s":null}""", """[{"op":"replace","path":"/s","value":"x"}]""", """{"s":"x"}""")]
    public void JsonPatch_AppliesRfc6902Operations(string document, string patch, string expected) =>
        Assert.Equal(JsonNode.Parse(expected)!.ToJsonString(), Apply(document, patch));

    [Theory]
    [InlineData("""[{"op":"replace","path":"/missing","value":1}]""")]
    [InlineData("""[{"op":"remove","path":"/l/5"}]""")]
    [InlineData("""[{"op":"add","path":"/l/01","value":1}]""")]
    [InlineData("""[{"op":"test","path":"/a","value":2}]""")]
    [InlineData("""[{"op":"move","from":"/a","path":"/a/x"}]""")]
    [InlineData("""[{"op":"jump","path":"/a"}]""")]
    [InlineData("""[{"op":"replace","path":"/a"}]""")]
    [InlineData("""{"op":"replace","path":"/a","value":1}""")]
    public void JsonPatch_RejectsInvalidPatches_WithoutTouchingTheDocument(string patch)
    {
        var document = JsonNode.Parse("""{"a":1,"l":[1]}""");
        Assert.Throws<JsonPatchException>(() => JsonPatch.Apply(document, Patch(patch)));
        Assert.Equal("""{"a":1,"l":[1]}""", document!.ToJsonString());
    }

    [Fact]
    public void Reducer_AppliesSnapshotThenDelta()
    {
        var snapshot = JsonSerializer.SerializeToElement(new DebateState
        {
            Status = DebateStatus.Running, Rounds = 1, TotalTurns = 2,
            Participants = [new() { Name = "Alfa" }, new() { Name = "Beta", Kind = DebateSpeakerKind.A2A }],
        }, DebateProtocol.Json);
        Assert.True(DebateStateReducer.TryReduce(new StateSnapshotEvent { Snapshot = snapshot }, new DebateState(), out var state));
        Assert.Equal(["Alfa", "Beta"], state.Participants.Select(p => p.Name));

        var delta = Patch("""[{"op":"replace","path":"/speaker","value":"Beta"},{"op":"replace","path":"/participants/1/status","value":"speaking"}]""");
        Assert.True(DebateStateReducer.TryReduce(new StateDeltaEvent { Delta = delta }, state, out var next));
        Assert.Equal("Beta", next.Speaker);
        Assert.Equal(DebateSpeakerStatus.Speaking, next.Participants[1].Status);
        Assert.Equal(DebateSpeakerStatus.Waiting, state.Participants[1].Status); // lo stato precedente non cambia
    }

    // Una patch fuori sequenza non rompe la pagina: si tiene lo stato corrente fino al prossimo snapshot.
    [Fact]
    public void Reducer_IgnoresPatchesThatDoNotApply_AndOtherEvents()
    {
        var current = new DebateState { Status = DebateStatus.Running };
        Assert.False(DebateStateReducer.TryReduce(new StateDeltaEvent { Delta = Patch("""[{"op":"replace","path":"/participants/3/turns","value":1}]""") }, current, out var next));
        Assert.Same(current, next);
        Assert.False(DebateStateReducer.TryReduce(new TextMessageContentEvent { MessageId = "m", Delta = "x" }, current, out next));
        Assert.False(DebateStateReducer.TryReduce(null, current, out next));
        Assert.Same(current, next);
    }
}
