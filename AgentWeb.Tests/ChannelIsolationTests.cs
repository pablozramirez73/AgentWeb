using AgentWeb.Shared;
using AgentWeb.Shared.Pages;
using AgentWeb.Shared.Services;
using AgentWeb.Shared.Workspace;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Tests;

// Component isolation, derived-state caching, guarded JS interop, and MessageText memoization tests.
public sealed class ChannelIsolationTests : BunitContext
{
    static readonly DateTimeOffset BaseTime = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    readonly FakeWorkspaceClient ws = new();

    public ChannelIsolationTests()
    {
        Services.AddSingleton<IWorkspaceClient>(ws);
        Services.AddSingleton<ComposerDrafts>();
        JSInterop.Mode = JSRuntimeMode.Loose;
        DefaultWaitTimeout = TimeSpan.FromSeconds(10); // 1 s non basta con la suite in parallelo
    }

    [Fact]
    public void TypingInComposer_TriggersZeroRenders_OfChannelsMessageListAndStreamOverlay()
    {
        var cut = Render<Channels>(p => p.Add(c => c.ChannelId, 1));
        var composer = cut.FindComponent<ChannelComposer>();
        var messageList = cut.FindComponent<ChannelMessageList>();
        var streamOverlay = cut.FindComponent<ChannelStreamOverlay>();

        var channelsBefore = cut.Instance.RenderCount;
        var listBefore = messageList.Instance.RenderCount;
        var streamBefore = streamOverlay.Instance.RenderCount;
        var composerBefore = composer.Instance.RenderCount;

        var textarea = composer.Find("textarea");
        textarea.Input("Hello ");
        textarea.Input("Hello @Ca");
        textarea.Input("Hello @Capo how are you?");

        Assert.True(composer.Instance.RenderCount > composerBefore);
        Assert.Equal(channelsBefore, cut.Instance.RenderCount);
        Assert.Equal(listBefore, messageList.Instance.RenderCount);
        Assert.Equal(streamBefore, streamOverlay.Instance.RenderCount);
    }

    [Fact]
    public async Task StreamTypingAndSweepEvents_RenderOnlyStreamOverlay_AndZeroMessageListRenders()
    {
        var cut = Render<Channels>(p => p.Add(c => c.ChannelId, 1));
        var messageList = cut.FindComponent<ChannelMessageList>();
        var streamOverlay = cut.FindComponent<ChannelStreamOverlay>();

        var channelsBefore = cut.Instance.RenderCount;
        var listBefore = messageList.Instance.RenderCount;
        var streamBefore = streamOverlay.Instance.RenderCount;

        ws.Raise(new WorkspaceEvent("typing", 1, Agent: "Capo", Typing: true));
        ws.Raise(new WorkspaceEvent("stream", 1, Agent: "Capo", Typing: true, Text: "Chunk 1 ", Offset: 0));
        ws.Raise(new WorkspaceEvent("stream", 1, Agent: "Capo", Typing: true, Text: "Chunk 2", Offset: 8));
        ws.Raise(new WorkspaceEvent("typing", 1, Agent: "bob@test.it", Typing: true, Human: true));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Chunk 1 Chunk 2", streamOverlay.Markup);
            Assert.Contains("bob@test.it", streamOverlay.Markup);
        });

        var streamAfterEvents = streamOverlay.Instance.RenderCount;
        Assert.True(streamAfterEvents > streamBefore);
        Assert.Equal(channelsBefore, cut.Instance.RenderCount);
        Assert.Equal(listBefore, messageList.Instance.RenderCount);

        // Simulate StartTypingSweep expiration
        await cut.InvokeAsync(() => streamOverlay.Instance.SweepExpiredTyping(DateTimeOffset.UtcNow.AddSeconds(30)));

        Assert.DoesNotContain("bob@test.it", streamOverlay.Markup);
        Assert.True(streamOverlay.Instance.RenderCount > streamAfterEvents);
        Assert.Equal(channelsBefore, cut.Instance.RenderCount);
        Assert.Equal(listBefore, messageList.Instance.RenderCount);
    }

    [Fact]
    public void DerivedCollections_RoomsDirectsAndThreadProjection_AreCachedAcrossUnrelatedUiStateChanges()
    {
        var cut = Render<Channels>(p => p.Add(c => c.ChannelId, 1));

        var rooms1 = cut.Instance.Rooms;
        var directs1 = cut.Instance.Directs;
        var proj1 = cut.Instance.Projection;

        Assert.Single(rooms1);
        Assert.Single(directs1);
        Assert.Equal(2, proj1.Loaded.Count);
        Assert.Single(proj1.Flow);
        Assert.Single(proj1.Replies[10]);

        // Unrelated UI state change: toggle focus mode in header
        cut.FindAll(".head-actions button.head-btn").Last().Click();
        Assert.Equal("true", cut.FindAll(".head-actions button.head-btn").Last().GetAttribute("aria-pressed"));

        var rooms2 = cut.Instance.Rooms;
        var directs2 = cut.Instance.Directs;
        var proj2 = cut.Instance.Projection;

        Assert.Same(rooms1, rooms2);
        Assert.Same(directs1, directs2);
        Assert.Same(proj1, proj2);
        Assert.Same(proj1.Loaded, proj2.Loaded);
        Assert.Same(proj1.Replies, proj2.Replies);
        Assert.Same(proj1.Flow, proj2.Flow);

        // Mutate ChannelList via "channel" event -> Rooms/Directs rebuild, Projection stays cached
        ws.Raise(new WorkspaceEvent("channel", 3, Channel: new ChannelDto(3, "nuovo", false, "alice@test.it")));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.Instance.Rooms.Count));

        Assert.NotSame(rooms1, cut.Instance.Rooms);
        Assert.Same(proj1, cut.Instance.Projection);

        // Mutate messages via "message" event -> Projection rebuilds
        ws.Raise(new WorkspaceEvent("message", 1, Message: new MessageDto(12, 1, "alice@test.it", AuthorKind.User, "nuovo msg", BaseTime.AddMinutes(3))));
        cut.WaitForAssertion(() => Assert.Equal(3, cut.Instance.Projection.Loaded.Count));

        Assert.NotSame(proj1, cut.Instance.Projection);
        Assert.Equal(2, cut.Instance.Projection.Flow.Count);
    }

    [Fact]
    public void EnterToSend_JsInterop_RunsOncePerMountedTextarea_AcrossTypingTabSwitchAndChannelSwitch()
    {
        var module = JSInterop.SetupModule("./_content/AgentWeb.Shared/Pages/Channels.razor.js");
        module.SetupVoid("enterToSend", _ => true);

        // Use mobile shell so switching to the Tasks tab unmounts the composer, then returning remounts it.
        var shell = new NativeShell("iOS");
        var cut = Render<Channels>(p => p
            .AddCascadingValue(shell)
            .Add(c => c.ChannelId, 1));

        Assert.Single(module.Invocations, inv => inv.Identifier == "enterToSend");

        // Typing multiple times in the same mounted textarea must NOT re-invoke enterToSend
        var composer = cut.FindComponent<ChannelComposer>();
        var textarea = composer.Find("textarea");
        textarea.Input("a");
        textarea.Input("ab");
        textarea.Input("abc");
        Assert.Single(module.Invocations, inv => inv.Identifier == "enterToSend");

        // Switch to Tasks tab (unmounts composer) and back to Messages tab (remounts composer) -> +1 invocation
        var tasksToggle = cut.Find("button[aria-pressed]");
        tasksToggle.Click();
        Assert.Empty(cut.FindComponents<ChannelComposer>());
        tasksToggle.Click();
        Assert.Equal(2, module.Invocations.Count(inv => inv.Identifier == "enterToSend"));

        // Switch to another channel -> @key="current.Id" mounts a new composer -> +1 invocation
        cut.Render(p => p.Add(c => c.ChannelId, 2));
        Assert.Equal(3, module.Invocations.Count(inv => inv.Identifier == "enterToSend"));
    }

    // Una bozza per canale: cambiare canale smonta il composer ma non deve perdere ciò che si stava scrivendo.
    [Fact]
    public void Draft_IsKeptPerChannel_AcrossChannelSwitch()
    {
        var cut = Render<Channels>(p => p.Add(c => c.ChannelId, 1));
        cut.Find("form.composer textarea").Input("bozza generale");

        cut.Render(p => p.Add(c => c.ChannelId, 2));
        Assert.Equal("", cut.Find("form.composer textarea").GetAttribute("value") ?? "");
        cut.Find("form.composer textarea").Input("bozza per bob");

        cut.Render(p => p.Add(c => c.ChannelId, 1));
        Assert.Equal("bozza generale", cut.Find("form.composer textarea").GetAttribute("value"));

        cut.Find("form.composer").Submit();
        Assert.Equal((1, "bozza generale", null), Assert.Single(ws.Sent));
        Assert.Equal("", cut.Find("form.composer textarea").GetAttribute("value") ?? "");

        cut.Render(p => p.Add(c => c.ChannelId, 2));
        Assert.Equal("bozza per bob", cut.Find("form.composer textarea").GetAttribute("value"));
    }

    // Sul sito cambiare canale rimonta tutta la pagina; nell'app un altro utente non deve trovare la bozza di chi è uscito.
    [Fact]
    public void Draft_SurvivesPageRemount_ButOnlyForTheSameUser()
    {
        Render<Channels>(p => p.Add(c => c.ChannelId, 1)).Find("form.composer textarea").Input("da riprendere");

        Assert.Equal("da riprendere", Render<Channels>(p => p.Add(c => c.ChannelId, 1)).Find("form.composer textarea").GetAttribute("value"));

        ws.User = "bob@test.it";
        Assert.Equal("", Render<Channels>(p => p.Add(c => c.ChannelId, 1)).Find("form.composer textarea").GetAttribute("value") ?? "");
    }

    // La lista messaggi deve sapere chi è l'utente: le sue reazioni sono evidenziate e può rispondere alle card rivolte a lui.
    [Fact]
    public void MessageList_KnowsTheCurrentUser()
    {
        ws.Reactions.Add(new(10, "👍", ["alice@test.it"]));
        ws.Reactions.Add(new(10, "🎉", ["bob@test.it"]));
        var cut = Render<Channels>(p => p.Add(c => c.ChannelId, 1));

        Assert.Equal("alice@test.it", cut.FindComponent<ChannelMessageList>().Instance.Me);
        Assert.Equal(["true", "false"], cut.FindAll("button.reaction").Select(b => b.GetAttribute("aria-pressed")));
    }

    // Nell'app il composer si smonta anche passando a Task o Memoria.
    [Fact]
    public void DraftAndAsTask_SurviveTabSwitch_OnMobile()
    {
        var cut = Render<Channels>(p => p.AddCascadingValue(new NativeShell("iOS")).Add(c => c.ChannelId, 1));
        cut.Find("form.composer textarea").Input("da finire");
        cut.Find(".as-task input").Change(true);

        cut.Find("button[aria-pressed]").Click();
        Assert.Empty(cut.FindComponents<ChannelComposer>());
        cut.Find("button[aria-pressed]").Click();

        Assert.Equal("da finire", cut.Find("form.composer textarea").GetAttribute("value"));
        Assert.True(cut.Find(".as-task input").HasAttribute("checked"));
    }

    // Documento caricato dal composer: l'esito si vede sotto il composer oppure, con la scheda Memoria aperta, lì. Mai da nessuna parte.
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "disco pieno")]
    [InlineData(true, "disco pieno")]
    public void ComposerUpload_ShowsItsOutcomeOnce(bool memoryTab, string? failure)
    {
        ws.UploadError = failure;
        var cut = Render<Channels>(p => p.Add(c => c.ChannelId, 1));
        if (memoryTab) cut.FindAll("button.details-tab").Last().Click();

        var input = cut.FindComponent<ChannelComposer>().FindComponents<InputFile>().Last();
        input.UploadFiles(InputFileContent.CreateFromText("contenuto", "note.txt"));

        var expected = failure ?? Lang.T("ch.uploaded", "note.txt");
        cut.WaitForAssertion(() =>
        {
            var shown = cut.FindAll(failure is null ? ".text-success" : ".text-danger").Where(x => x.TextContent.Contains(expected)).ToList();
            Assert.Equal(!memoryTab, Assert.Single(shown).ClassList.Contains("composer-status"));
        });
    }

    // L'errore può venire da un'altra parte della pagina (qui "Ferma" su un agente): l'invio successivo lo toglie.
    [Fact]
    public void Sending_ClearsAnErrorRaisedElsewhere()
    {
        ws.StopError = "agente non raggiungibile";
        var cut = Render<Channels>(p => p.Add(c => c.ChannelId, 1));
        ws.Raise(new WorkspaceEvent("typing", 1, Agent: "Capo", Typing: true));
        cut.WaitForElement("button.stop-agent").Click();
        cut.WaitForAssertion(() => Assert.Contains("agente non raggiungibile", cut.Markup));

        cut.Find("form.composer textarea").Input("ciao");
        cut.Find("form.composer").Submit();

        cut.WaitForAssertion(() => Assert.DoesNotContain("agente non raggiungibile", cut.Markup));
        Assert.Equal((1, "ciao", null), Assert.Single(ws.Sent));
    }

    // Invio fallito: testo, thread e "come task" tornano nel composer, prima di ciò che si è scritto nel frattempo.
    [Fact]
    public void FailedSend_RestoresTextAndReply()
    {
        var cut = Render<Channels>(p => p.Add(c => c.ChannelId, 1));
        cut.Find("article.msg button[aria-label='" + Lang.T("chat.replyThread") + "']").Click();
        cut.Find("form.composer textarea").Input("importante");
        ws.SendGate = new();
        cut.Find("form.composer").Submit();
        Assert.Equal("", cut.Find("form.composer textarea").GetAttribute("value") ?? "");
        Assert.Empty(cut.FindAll(".replying"));

        cut.Find("form.composer textarea").Input("dopo");
        ws.SendGate.SetException(new InvalidOperationException("rete assente"));

        cut.WaitForAssertion(() => Assert.Equal("importante\ndopo", cut.Find("form.composer textarea").GetAttribute("value")));
        Assert.Contains("rete assente", cut.Markup);
        Assert.Contains("Messaggio radice", cut.Find(".replying").TextContent);
    }

    [Fact]
    public void FailedSendAsTask_RestoresTheCheckbox()
    {
        var cut = Render<Channels>(p => p.Add(c => c.ChannelId, 1));
        cut.Find("form.composer textarea").Input("da fare");
        cut.Find(".as-task input").Change(true);
        cut.Find("form.composer").Submit(); // il client finto non sa creare task

        Assert.Equal("da fare", cut.Find("form.composer textarea").GetAttribute("value"));
        Assert.True(cut.Find(".as-task input").HasAttribute("checked"));
    }

    // Risposta di un thread la cui radice è più vecchia della pagina caricata: si vede a cosa si risponde e resta nel thread.
    [Fact]
    public void Reply_ToThreadWithUnloadedRoot_KeepsItsParent()
    {
        var cut = Render<Channels>(p => p.Add(c => c.ChannelId, 1));
        ws.Raise(new WorkspaceEvent("message", 1, Message: new MessageDto(12, 1, "bob@test.it", AuthorKind.User, "Risposta orfana", BaseTime.AddMinutes(9), ParentId: 5)));
        cut.WaitForAssertion(() => Assert.Contains("Risposta orfana", cut.Markup));

        cut.FindAll("article.msg").Single(a => a.TextContent.Contains("Risposta orfana")).QuerySelector("button[aria-label='" + Lang.T("chat.replyThread") + "']")!.Click();
        Assert.Contains("Risposta orfana", cut.Find(".replying").TextContent);
        cut.Find("form.composer textarea").Input("nel thread");
        cut.Find("form.composer").Submit();

        Assert.Equal((1, "nel thread", 5L), Assert.Single(ws.Sent));
    }

    // Mentre un'immagine si carica si continua a scrivere: testo e risposta nuovi non sono quelli dell'immagine.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImageUpload_KeepsTextAndReplyStartedMeanwhile(bool fails)
    {
        var cut = Render<Channels>(p => p.Add(c => c.ChannelId, 1));
        ws.SendGate = new();
        cut.Find("form.composer textarea").Input("didascalia");
        cut.Find(".as-task input").Change(true);
        var image = cut.FindComponent<ChannelComposer>().FindComponents<InputFile>().First();
        var upload = Task.Run(() => image.UploadFiles(InputFileContent.CreateFromText("img", "foto.png"))); // bUnit aspetta la fine del caricamento
        // Non WaitForAssertion: ricontrolla solo a ogni ridisegno, e l'invio parte dopo l'ultimo.
        Assert.True(SpinWait.SpinUntil(() => ws.Sent.Count == 1, TimeSpan.FromSeconds(10)));
        Assert.Equal((1, "didascalia", null), ws.Sent[0]);
        cut.WaitForAssertion(() => Assert.Equal("", cut.Find("form.composer textarea").GetAttribute("value") ?? ""));

        Assert.True(cut.Find(".as-task input").HasAttribute("checked")); // un'immagine non diventa un task: la scelta resta
        cut.Find("form.composer textarea").Input("messaggio dopo");
        cut.Find("article.msg button[aria-label='" + Lang.T("chat.replyThread") + "']").Click();
        if (fails) ws.SendGate.SetException(new InvalidOperationException("rete assente")); else ws.SendGate.SetResult();
        await upload.WaitAsync(TimeSpan.FromSeconds(10));

        cut.WaitForAssertion(() => Assert.False(cut.FindComponent<ChannelComposer>().FindComponents<InputFile>().First().Find("input").HasAttribute("disabled")));
        Assert.Equal(fails ? "didascalia\nmessaggio dopo" : "messaggio dopo", cut.Find("form.composer textarea").GetAttribute("value"));
        Assert.Single(cut.FindAll(".replying"));
    }

    // Nell'app la scheda Task smonta la lista messaggi: la risposta a una card non ancora inviata deve restare.
    [Fact]
    public void CardAnswer_SurvivesUnmount_AndIsClearedOnChannelSwitch()
    {
        ws.Cards.Add(new(7, 1, 10, null, "Capo", "Quale?", CardKind.Multiple, ["A", "B"], true, null, BaseTime, null, CardStatus.Open));
        var cut = Render<Channels>(p => p.AddCascadingValue(new NativeShell("iOS")).Add(c => c.ChannelId, 1));
        cut.FindAll(".qcard-option input")[1].Change(true);
        cut.Find(".qcard-form input.form-control").Input("nota");

        cut.Find("button[aria-pressed]").Click();
        Assert.Empty(cut.FindComponents<ChannelMessageList>());
        cut.Find("button[aria-pressed]").Click();

        Assert.True(cut.FindAll(".qcard-option input")[1].HasAttribute("checked"));
        Assert.Equal("nota", cut.Find(".qcard-form input.form-control").GetAttribute("value"));

        cut.Render(p => p.Add(c => c.ChannelId, 2));
        cut.Render(p => p.Add(c => c.ChannelId, 1));
        Assert.DoesNotContain(cut.FindAll(".qcard-option input"), i => i.HasAttribute("checked"));
    }

    // Lo stesso per l'agente al lavoro: gli eventi arrivati con la lista smontata non si ripetono.
    [Fact]
    public void AgentStream_SurvivesUnmount_AndIsClearedOnChannelSwitch()
    {
        var cut = Render<Channels>(p => p.AddCascadingValue(new NativeShell("iOS")).Add(c => c.ChannelId, 1));
        ws.Raise(new WorkspaceEvent("typing", 1, Agent: "Capo", Typing: true));
        ws.Raise(new WorkspaceEvent("stream", 1, Agent: "Capo", Typing: true, Text: "prima ", Offset: 0));
        cut.WaitForAssertion(() => Assert.Contains("prima", cut.Find(".msg-streaming").TextContent));

        cut.Find("button[aria-pressed]").Click();
        Assert.Empty(cut.FindComponents<ChannelStreamOverlay>());
        ws.Raise(new WorkspaceEvent("stream", 1, Agent: "Capo", Typing: true, Text: "seconda", Offset: 6));
        cut.Find("button[aria-pressed]").Click();

        cut.WaitForAssertion(() => Assert.Contains("prima seconda", cut.Find(".msg-streaming").TextContent));
        Assert.Single(cut.FindAll("button.stop-agent"));

        cut.Render(p => p.Add(c => c.ChannelId, 2));
        Assert.Empty(cut.FindAll(".msg-streaming"));
    }

    // Un messaggio mandato a metà lavoro (es. una domanda a un collega) non è la risposta in anteprima: questa continua.
    [Fact]
    public void AgentStream_ContinuesAfterAMidWorkMessage()
    {
        var cut = Render<Channels>(p => p.Add(c => c.ChannelId, 1));
        ws.Raise(new WorkspaceEvent("stream", 1, Agent: "Capo", Typing: true, Text: "Sto ", Offset: 0));
        ws.Raise(new WorkspaceEvent("message", 1, Message: new MessageDto(12, 1, "Capo", AuthorKind.Agent, "@Revisore controlli?", BaseTime.AddMinutes(3))));
        ws.Raise(new WorkspaceEvent("stream", 1, Agent: "Capo", Typing: true, Text: "finendo", Offset: 4));

        cut.WaitForAssertion(() => Assert.Contains("Sto finendo", cut.Find(".msg-streaming").TextContent));
        Assert.Single(cut.FindAll("button.stop-agent"));
    }

    [Fact]
    public void AsTaskChoice_SurvivesAThreadReply()
    {
        var cut = Render<Channels>(p => p.Add(c => c.ChannelId, 1));
        cut.Find(".as-task input").Change(true);
        cut.Find("article.msg button[aria-label='" + Lang.T("chat.replyThread") + "']").Click();
        cut.Find("form.composer textarea").Input("nel thread");
        cut.Find("form.composer").Submit();

        Assert.Equal((1, "nel thread", 10L), Assert.Single(ws.Sent));
        Assert.True(cut.Find(".as-task input").HasAttribute("checked"));
    }

    // Utente non ancora noto: la bozza è una sola, ma il thread di un canale non vale in un altro.
    [Fact]
    public void ReplyTarget_DoesNotFollowToAnotherChannel_WhenTheUserIsUnknown()
    {
        ws.User = null;
        var cut = Render<Channels>(p => p.Add(c => c.ChannelId, 1));
        cut.Find("article.msg button[aria-label='" + Lang.T("chat.replyThread") + "']").Click();
        Assert.Single(cut.FindAll(".replying"));

        cut.Render(p => p.Add(c => c.ChannelId, 2));

        Assert.Empty(cut.FindAll(".replying"));
    }

    [Fact]
    public void NewMessage_IsShownBeforeTheReadRequestCompletes()
    {
        var cut = Render<Channels>(p => p.Add(c => c.ChannelId, 1));
        ws.Raise(new WorkspaceEvent("stream", 1, Agent: "Capo", Typing: true, Text: "risposta fin", Offset: 0));
        cut.WaitForElement(".msg-streaming");
        ws.MarkReadGate = new();
        ws.Raise(new WorkspaceEvent("message", 1, Message: new MessageDto(12, 1, "Capo", AuthorKind.Agent, "risposta finita", BaseTime.AddMinutes(3))));

        cut.WaitForAssertion(() => Assert.Contains("risposta finita", cut.Markup));
        Assert.Empty(cut.FindAll(".msg-streaming")); // mai due volte: salvata e in anteprima
        Assert.False(ws.MarkReadGate.Task.IsCompleted);
        ws.MarkReadGate.SetResult();
    }

    [Fact]
    public void MessageText_SkipsParseAndRender_WhenTextAndClassAreUnchanged()
    {
        var cut = Render<MessageText>(p => p
            .Add(m => m.Text, "Hello **world**")
            .Add(m => m.Class, "msg-text"));

        Assert.Equal(1, cut.Instance.ParseCount);
        Assert.Equal(1, cut.Instance.RenderCount);

        // Re-render with identical Text and Class -> skips both Parse and DOM render
        cut.Render(p => p
            .Add(m => m.Text, "Hello **world**")
            .Add(m => m.Class, "msg-text"));

        Assert.Equal(1, cut.Instance.ParseCount);
        Assert.Equal(1, cut.Instance.RenderCount);

        // Re-render with same Text but different Class -> skips Parse, performs DOM render
        cut.Render(p => p
            .Add(m => m.Text, "Hello **world**")
            .Add(m => m.Class, "msg-text extra"));

        Assert.Equal(1, cut.Instance.ParseCount);
        Assert.Equal(2, cut.Instance.RenderCount);

        // Re-render with changed Text -> parses and renders
        cut.Render(p => p
            .Add(m => m.Text, "Updated **world**")
            .Add(m => m.Class, "msg-text extra"));

        Assert.Equal(2, cut.Instance.ParseCount);
        Assert.Equal(3, cut.Instance.RenderCount);
    }

    sealed class FakeWorkspaceClient : IWorkspaceClient
    {
        public event Action<WorkspaceEvent>? Changed;

        public void Raise(WorkspaceEvent e) => Changed?.Invoke(e);

        public List<(int Channel, string? Text, long? Parent)> Sent { get; } = [];
        public TaskCompletionSource? SendGate { get; set; }
        public TaskCompletionSource? MarkReadGate { get; set; }
        public List<ActionCardDto> Cards { get; } = [];
        public string? UploadError { get; set; }
        public string? StopError { get; set; }
        public string? User { get; set; } = "alice@test.it";
        public List<ReactionDto> Reactions { get; } = [];

        readonly List<ChannelDto> channels =
        [
            new(1, "generale", false, "alice@test.it"),
            new(2, "dm-bob", true, "alice@test.it", With: "bob@test.it"),
        ];

        readonly Dictionary<int, List<MessageDto>> messages = new()
        {
            [1] =
            [
                new(10, 1, "alice@test.it", AuthorKind.User, "Messaggio radice", BaseTime),
                new(11, 1, "bob@test.it", AuthorKind.User, "Risposta nel thread", BaseTime.AddMinutes(1), ParentId: 10),
            ],
            [2] =
            [
                new(20, 2, "bob@test.it", AuthorKind.User, "Ciao in DM", BaseTime),
            ],
        };

        public Task StartAsync() => Task.CompletedTask;
        public Task<ReplayDto?> WatchChannelAsync(int? channelId, long afterId = -1) => Task.FromResult<ReplayDto?>(null);
        public Task SetTypingAsync(int channelId, bool typing) => Task.CompletedTask;
        public Task<bool> StopAgentAsync(int channelId, string agent) => StopError is { } x ? Task.FromException<bool>(new InvalidOperationException(x)) : Task.FromResult(true);
        public Task<ChannelAgentsDto> GetChannelAgentsAsync(int channelId) => Task.FromResult(new ChannelAgentsDto(["Capo"], [], true));
        public Task AddChannelAgentAsync(int channelId, string agent) => Task.CompletedTask;
        public Task RemoveChannelAgentAsync(int channelId, string agent) => Task.CompletedTask;
        public Task<List<MemoryDto>> GetChannelMemoryAsync(int channelId) => Task.FromResult(new List<MemoryDto>());
        public Task UploadDocumentAsync(int channelId, string fileName, string text) => UploadError is { } x ? Task.FromException(new InvalidOperationException(x)) : Task.CompletedTask;
        public Task DeleteMemoryAsync(int channelId, long memoryId) => Task.CompletedTask;
        public Task DeleteDocumentAsync(int channelId, string sourceId) => Task.CompletedTask;
        public Task<List<ChannelDto>> GetChannelsAsync(bool includeCounts = true) => Task.FromResult(new List<ChannelDto>(channels));
        public Task<ChannelDto> CreateChannelAsync(string name, bool isPrivate = false) => Task.FromResult(new ChannelDto(99, name, isPrivate, "alice@test.it"));
        public Task<List<string>> GetMembersAsync(int channelId) => Task.FromResult(new List<string> { "alice@test.it", "bob@test.it" });
        public Task AddMemberAsync(int channelId, string userName) => Task.CompletedTask;
        public Task<List<MessageDto>> GetMessagesAsync(int channelId) => Task.FromResult(new List<MessageDto>(messages.GetValueOrDefault(channelId) ?? []));
        public Task<List<MessageDto>> GetConversationsAsync(int channelId, long? before = null) => Task.FromResult(new List<MessageDto>(messages.GetValueOrDefault(channelId) ?? []));
        public Task<ReplayDto> GetMessagesSinceAsync(int channelId, long afterId) => Task.FromResult(new ReplayDto([], false));
        public Task SendMessageAsync(int channelId, string text, long? parentId = null) { Sent.Add((channelId, text, parentId)); return SendGate?.Task ?? Task.CompletedTask; }
        public Task MarkReadAsync(int channelId, long lastId) => MarkReadGate?.Task ?? Task.CompletedTask;
        public Task<List<SearchHitDto>> SearchAsync(string query) => Task.FromResult(new List<SearchHitDto>());
        public Task<string> WhoAmIAsync() => User is { } u ? Task.FromResult(u) : Task.FromException<string>(new InvalidOperationException("sessione non disponibile"));
        public Task<ActivityDto> GetActivityAsync() => throw new NotImplementedException();
        public Task<List<WorkflowRunDto>> GetWorkflowsAsync() => Task.FromResult(new List<WorkflowRunDto>());
        public Task<WorkflowGraphDto?> GetWorkflowGraphAsync() => Task.FromResult<WorkflowGraphDto?>(null);
        public Task<List<DebateRunDto>> GetDebatesAsync() => Task.FromResult(new List<DebateRunDto>());
        public Task<AuditRunDto> StartAuditAsync(StartAuditRequest request) => throw new NotImplementedException();
        public Task<List<FlowDto>> GetFlowsAsync() => Task.FromResult(new List<FlowDto>());
        public Task<FlowDto> SaveFlowAsync(int? id, SaveFlowRequest flow) => throw new NotImplementedException();
        public Task DeleteFlowAsync(int id) => Task.CompletedTask;
        public Task<TaskDto> RunFlowAsync(int id, RunFlowRequest request) => throw new NotImplementedException();
        public Task<StatsDto> GetStatsAsync(int days) => throw new NotImplementedException();
        public Task<AgentLogDto> GetAgentLogAsync(string agent, int days) => throw new NotImplementedException();
        public Task<List<FeedItemDto>> GetFeedAsync() => Task.FromResult(new List<FeedItemDto>());
        public Task<List<MessageDto>> GetThreadAsync(int channelId, long rootId) => Task.FromResult(new List<MessageDto>());
        public Task MarkThreadReadAsync(int channelId, long rootId, long lastId) => Task.CompletedTask;
        public Task<List<TaskDto>> GetTasksAsync(int channelId) => Task.FromResult(new List<TaskDto>());
        public Task<List<TaskDto>> GetAllTasksAsync() => Task.FromResult(new List<TaskDto>());
        public Task<ChannelNotifyDto> GetChannelNotifyAsync(int channelId) => Task.FromResult(new ChannelNotifyDto("all"));
        public Task SetChannelNotifyAsync(int channelId, string level) => Task.CompletedTask;
        public Task<ChannelDto> OpenDirectAsync(string with) => throw new NotImplementedException();
        public Task<List<string>> GetPeopleAsync() => Task.FromResult(new List<string>());
        public Task<TaskDto> CreateTaskAsync(int channelId, NewTaskRequest task) => throw new NotImplementedException();
        public Task<TaskDto> CreateTaskFromMessageAsync(int channelId, long messageId) => throw new NotImplementedException();
        public Task<TaskDto> SendAsTaskAsync(int channelId, string text) => throw new NotImplementedException();
        public Task SetTaskStatusAsync(int taskId, WorkStatus status) => Task.CompletedTask;
        public Task<List<ActionCardDto>> GetCardsAsync(int channelId) => Task.FromResult(Cards.Where(c => c.ChannelId == channelId).ToList());
        public Task<List<ReactionDto>> GetReactionsAsync(int channelId) => Task.FromResult(new List<ReactionDto>(Reactions));
        public Task ToggleReactionAsync(int channelId, long messageId, string emoji) => Task.CompletedTask;
        public Task SendImageAsync(int channelId, string fileName, byte[] data, string? caption = null, long? parentId = null) { Sent.Add((channelId, caption, parentId)); return SendGate?.Task ?? Task.CompletedTask; }
        public Task<AttachmentDto> GetAttachmentAsync(string id) => throw new NotImplementedException();
        public Task<ActionCardDto> AnswerCardAsync(long cardId, CardAnswerRequest answer) => throw new NotImplementedException();
        public Task<List<string>> GetAgentsAsync() => Task.FromResult(new List<string> { "Capo" });
        public Task<Dictionary<string, string>> GetAgentIconsAsync() => Task.FromResult(new Dictionary<string, string>());
    }
}
