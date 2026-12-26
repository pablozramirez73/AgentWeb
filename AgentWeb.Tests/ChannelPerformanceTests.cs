using System.Diagnostics;
using AgentWeb.Shared.Pages;
using AgentWeb.Shared.Services;
using AgentWeb.Shared.Workspace;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace AgentWeb.Tests;

public sealed class ChannelPerformanceTests
{
    [Fact]
    public void TypingInChannelComposer_TriggersZeroRendersOfChannelsMessageListAndStreamOverlay()
    {
        using var ctx = new TestContext();
        var ws = new FakeWorkspaceClient();
        var js = new CountingJsRuntime();
        ctx.Services.AddSingleton<IWorkspaceClient>(ws);
        ctx.Services.AddSingleton<IJSRuntime>(js);

        var cut = ctx.RenderComponent<Channels>(p => p.Add(c => c.ChannelId, 1));
        var messageList = cut.FindComponent<ChannelMessageList>();
        var streamOverlay = cut.FindComponent<ChannelStreamOverlay>();
        var composer = cut.FindComponent<ChannelComposer>();

        var channelsRendersBefore = cut.Instance.SelfRenderCount;
        var messageListRendersBefore = messageList.Instance.SelfRenderCount;
        var streamOverlayRendersBefore = streamOverlay.Instance.SelfRenderCount;
        var composerRendersBefore = composer.RenderCount;

        var textarea = composer.Find("textarea");
        textarea.Input("Hello");
        textarea.Input("Hello @a");
        textarea.Input("Hello @al");

        Assert.True(composer.RenderCount > composerRendersBefore);
        Assert.Contains("@alpha", composer.Markup);
        Assert.Equal(channelsRendersBefore, cut.Instance.SelfRenderCount);
        Assert.Equal(messageListRendersBefore, messageList.Instance.SelfRenderCount);
        Assert.Equal(streamOverlayRendersBefore, streamOverlay.Instance.SelfRenderCount);
    }

    [Fact]
    public async Task StreamTypingEventsAndTypingSweep_RenderOnlyStreamOverlay_ZeroRendersInMessageList()
    {
        using var ctx = new TestContext();
        var ws = new FakeWorkspaceClient();
        var js = new CountingJsRuntime();
        ctx.Services.AddSingleton<IWorkspaceClient>(ws);
        ctx.Services.AddSingleton<IJSRuntime>(js);

        var cut = ctx.RenderComponent<Channels>(p => p.Add(c => c.ChannelId, 1));
        var messageList = cut.FindComponent<ChannelMessageList>();
        var streamOverlay = cut.FindComponent<ChannelStreamOverlay>();

        var channelsRendersBefore = cut.Instance.SelfRenderCount;
        var messageListRendersBefore = messageList.Instance.SelfRenderCount;
        var streamOverlayRendersBefore = streamOverlay.Instance.SelfRenderCount;

        // Agent typing + multiple 120 ms stream chunks + human typing
        ws.Emit(new WorkspaceEvent("typing", 1, Agent: "alpha", Typing: true));
        ws.Emit(new WorkspaceEvent("stream", 1, Agent: "alpha", Typing: true, Text: "Chunk 1 ", Offset: 0));
        ws.Emit(new WorkspaceEvent("stream", 1, Agent: "alpha", Typing: true, Text: "Chunk 2", Offset: 8));
        ws.Emit(new WorkspaceEvent("typing", 1, Agent: "bob@test.it", Typing: true, Human: true));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Chunk 1 Chunk 2", streamOverlay.Markup);
            Assert.Contains("bob@test.it", streamOverlay.Markup);
        });

        var rendersAfterEvents = streamOverlay.Instance.SelfRenderCount;
        Assert.True(rendersAfterEvents > streamOverlayRendersBefore);
        Assert.Equal(channelsRendersBefore, cut.Instance.SelfRenderCount);
        Assert.Equal(messageListRendersBefore, messageList.Instance.SelfRenderCount);

        // Expire human typing indicator via SweepExpiredTyping (same path invoked by StartTypingSweep timer)
        await streamOverlay.InvokeAsync(() => streamOverlay.Instance.SweepExpiredTyping(DateTimeOffset.UtcNow.AddSeconds(10)));

        Assert.True(streamOverlay.Instance.SelfRenderCount > rendersAfterEvents);
        Assert.DoesNotContain("bob@test.it", streamOverlay.Markup);
        Assert.Equal(channelsRendersBefore, cut.Instance.SelfRenderCount);
        Assert.Equal(messageListRendersBefore, messageList.Instance.SelfRenderCount);
    }

    [Fact]
    public void DerivedCollections_RoomsDirectsAndThreadProjection_AreNotReallocatedOnUnrelatedUiStateChanges()
    {
        using var ctx = new TestContext();
        var ws = new FakeWorkspaceClient();
        var js = new CountingJsRuntime();
        ctx.Services.AddSingleton<IWorkspaceClient>(ws);
        ctx.Services.AddSingleton<IJSRuntime>(js);

        var cut = ctx.RenderComponent<Channels>(p => p.Add(c => c.ChannelId, 1));
        var messageList = cut.FindComponent<ChannelMessageList>();

        var roomsBefore = cut.Instance.Rooms;
        var directsBefore = cut.Instance.Directs;
        var projectionBefore = cut.Instance.ThreadProjection;
        var loadedBefore = projectionBefore.Loaded;
        var repliesBefore = projectionBefore.Replies;
        var flowBefore = projectionBefore.Flow;
        var messageListRendersBefore = messageList.Instance.SelfRenderCount;

        // Trigger unrelated UI state changes on Channels (toggle focus mode, toggle sidebar section, switch details tab)
        cut.Find("button[aria-pressed]").Click();
        cut.Find(".section-toggle").Click();
        cut.FindAll(".details-tab")[1].Click();

        Assert.Same(roomsBefore, cut.Instance.Rooms);
        Assert.Same(directsBefore, cut.Instance.Directs);
        Assert.Same(projectionBefore, cut.Instance.ThreadProjection);
        Assert.Same(loadedBefore, cut.Instance.ThreadProjection.Loaded);
        Assert.Same(repliesBefore, cut.Instance.ThreadProjection.Replies);
        Assert.Same(flowBefore, cut.Instance.ThreadProjection.Flow);
        Assert.Equal(messageListRendersBefore, messageList.Instance.SelfRenderCount);

        // When a new message arrives, thread projection rebuilds and ChannelMessageList updates
        ws.Emit(new WorkspaceEvent("message", 1, Message: new MessageDto(100, 1, "bob@test.it", AuthorKind.User, "nuovo", DateTimeOffset.UtcNow)));
        cut.WaitForAssertion(() => Assert.NotSame(projectionBefore, cut.Instance.ThreadProjection));
        Assert.True(messageList.Instance.SelfRenderCount > messageListRendersBefore);
        Assert.Contains("nuovo", messageList.Markup);

        // When a new channel arrives, Rooms rebuilds
        ws.Emit(new WorkspaceEvent("channel", 3, Channel: new ChannelDto(3, "nuovo-canale")));
        cut.WaitForAssertion(() => Assert.NotSame(roomsBefore, cut.Instance.Rooms));
        Assert.Contains(cut.Instance.Rooms, c => c.Id == 3);
    }

    [Fact]
    public void EnterToSendJsInterop_RunsOnceOnMount_ZeroOnKeystrokes_OnceAfterTabReturn_AndOnceAfterChannelSwitch()
    {
        using var ctx = new TestContext();
        var ws = new FakeWorkspaceClient();
        var js = new CountingJsRuntime();
        ctx.Services.AddSingleton<IWorkspaceClient>(ws);
        ctx.Services.AddSingleton<IJSRuntime>(js);

        // Use iOS shell so switching to tasks tab unmounts and remounts ChannelComposer
        var cut = ctx.RenderComponent<CascadingValue<NativeShell>>(p => p
            .Add(c => c.Value, new NativeShell("iOS"))
            .AddChildContent<Channels>(ch => ch.Add(c => c.ChannelId, 1)));

        Assert.Equal(1, js.EnterToSendCalls);

        // Keystrokes in composer must NOT invoke enterToSend again
        var composer = cut.FindComponent<ChannelComposer>();
        composer.Find("textarea").Input("abc");
        composer.Find("textarea").Input("abcdef");
        Assert.Equal(1, js.EnterToSendCalls);

        // Switch to tasks tab (unmounts composer) and back to messages tab (mounts new textarea) -> +1 call
        var tasksToggle = cut.Find("button.ios-icon-btn[aria-pressed]");
        tasksToggle.Click();
        Assert.Equal(1, js.EnterToSendCalls);
        tasksToggle.Click();
        Assert.Equal(2, js.EnterToSendCalls);

        // Switch channels (ChannelId 1 -> 2) -> keyed ChannelComposer remounts -> +1 call
        var channels = cut.FindComponent<Channels>();
        channels.SetParametersAndRender(p => p.Add(c => c.ChannelId, 2));
        Assert.Equal(3, js.EnterToSendCalls);
    }

    [Fact]
    public void MessageText_SkipsParsingAndDomDiffing_WhenTextAndClassAreUnchanged()
    {
        using var ctx = new TestContext();
        var cut = ctx.RenderComponent<MessageText>(p => p
            .Add(c => c.Text, "Hello **world**\n\n- one\n- two")
            .Add(c => c.Class, "msg-text"));

        Assert.Equal(1, cut.RenderCount);
        Assert.Equal(1, cut.Instance.ParseCount);

        // Re-render with identical Text and Class -> skips both parse and render
        cut.SetParametersAndRender(p => p
            .Add(c => c.Text, "Hello **world**\n\n- one\n- two")
            .Add(c => c.Class, "msg-text"));

        Assert.Equal(1, cut.RenderCount);
        Assert.Equal(1, cut.Instance.ParseCount);

        // Changing Class only -> skips parse, re-renders DOM
        cut.SetParametersAndRender(p => p
            .Add(c => c.Text, "Hello **world**\n\n- one\n- two")
            .Add(c => c.Class, "msg-text extra"));

        Assert.Equal(2, cut.RenderCount);
        Assert.Equal(1, cut.Instance.ParseCount);

        // Changing Text -> parses and re-renders
        cut.SetParametersAndRender(p => p
            .Add(c => c.Text, "Hello **world**\n\n- one\n- two\n- three")
            .Add(c => c.Class, "msg-text extra"));

        Assert.Equal(3, cut.RenderCount);
        Assert.Equal(2, cut.Instance.ParseCount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(19)]
    public void IncrementalMarkdownParser_MatchesFullParseExactly_AcrossMultiChunkStreams(int chunkSize)
    {
        var fullText =
            "# Heading One\n" +
            "Intro with **bold**, *italic*, _under_, ~~strike~~, `code`, and https://example.com/docs.\n" +
            "Second line of same paragraph.\n\n" +
            "## Code Section\n" +
            "```csharp\n" +
            "var a = \"**not bold**\";\n" +
            "Console.WriteLine(a);\n" +
            "```\n\n" +
            "> Quote line 1 with [link](https://example.org)\n" +
            "> Quote line 2\n\n" +
            "- bullet one\n" +
            "- **bullet two**\n" +
            "3. ordered three\n" +
            "4. ordered four\n\n" +
            "Unclosed fence test:\r\n" +
            "```python\r\n" +
            "def f(x):\r\n" +
            "    return x + 1\r\n" +
            "```\r\n" +
            "Final paragraph!";

        var parser = new MessageMarkdown.IncrementalParser();
        for (var pos = chunkSize; pos <= fullText.Length; pos += chunkSize)
        {
            var prefix = fullText[..pos];
            var incremental = parser.Update(prefix);
            var full = MessageMarkdown.Parse(prefix);
            AssertBlocksEqual(full, incremental);
        }

        // Final full text check
        AssertBlocksEqual(MessageMarkdown.Parse(fullText), parser.Update(fullText));

        // Reset and non-prefix edit fallback checks
        AssertBlocksEqual(MessageMarkdown.Parse(""), parser.Update(""));
        AssertBlocksEqual(MessageMarkdown.Parse("Changed entirely"), parser.Update("Changed entirely"));
        AssertBlocksEqual(MessageMarkdown.Parse("Short"), parser.Update("Short"));
    }

    [Fact]
    public void IncrementalMarkdownParser_ScalesLinearly_InsteadOfQuadratically()
    {
        static string BuildLongMarkdown(int paragraphs)
        {
            var sb = new System.Text.StringBuilder(paragraphs * 160);
            for (var i = 0; i < paragraphs; i++)
            {
                if (i % 5 == 0)
                    sb.Append($"```csharp\nvar x{i} = {i};\n```\n\n");
                else
                    sb.Append($"Paragraph **{i}** with `code_{i}` and [link](https://example.com/{i}) and *italic* text.\n\n");
            }
            return sb.ToString();
        }

        static List<string> BuildPrefixes(string text, int chunkSize)
        {
            var list = new List<string>(text.Length / chunkSize + 2);
            for (var pos = chunkSize; pos < text.Length; pos += chunkSize)
                list.Add(text[..pos]);
            list.Add(text);
            return list;
        }

        static double MeasureIncrementalMs(List<string> prefixes)
        {
            var parser = new MessageMarkdown.IncrementalParser();
            var sw = Stopwatch.StartNew();
            foreach (var p in prefixes) parser.Update(p);
            sw.Stop();
            return sw.Elapsed.TotalMilliseconds;
        }

        static double MeasureFullMs(List<string> prefixes)
        {
            var sw = Stopwatch.StartNew();
            foreach (var p in prefixes) MessageMarkdown.Parse(p);
            sw.Stop();
            return sw.Elapsed.TotalMilliseconds;
        }

        const int chunkSize = 24;
        var warmup = BuildPrefixes(BuildLongMarkdown(20), chunkSize);
        var small = BuildPrefixes(BuildLongMarkdown(80), chunkSize);
        var large = BuildPrefixes(BuildLongMarkdown(320), chunkSize); // 4x longer -> quadratic would be ~16x slower, linear ~4x

        // Warmup JIT
        MeasureIncrementalMs(warmup);
        MeasureFullMs(warmup);

        var incSmall = MeasureIncrementalMs(small);
        var incLarge = MeasureIncrementalMs(large);
        var fullLarge = MeasureFullMs(large);

        // Incremental must be dramatically faster than full re-parse on the large stream
        Assert.True(incLarge < fullLarge / 3.0, $"Expected incremental ({incLarge:F2} ms) to be much faster than full ({fullLarge:F2} ms).");

        // Linear scaling check: 4x input size should stay well below quadratic (16x), allowing generous CI jitter (< 9x)
        var ratio = incLarge / Math.Max(incSmall, 0.5);
        Assert.True(ratio < 9.0, $"Expected near-linear scaling for 4x stream length, got {ratio:F2}x (small={incSmall:F2} ms, large={incLarge:F2} ms, fullLarge={fullLarge:F2} ms).");
    }

    static void AssertBlocksEqual(IReadOnlyList<MdBlock> expected, IReadOnlyList<MdBlock> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            switch (expected[i], actual[i])
            {
                case (MdParagraph ep, MdParagraph ap):
                    AssertInlinesEqual(ep.Inlines, ap.Inlines);
                    break;
                case (MdHeading eh, MdHeading ah):
                    Assert.Equal(eh.Level, ah.Level);
                    AssertInlinesEqual(eh.Inlines, ah.Inlines);
                    break;
                case (MdCodeBlock ec, MdCodeBlock ac):
                    Assert.Equal(ec.Code, ac.Code);
                    Assert.Equal(ec.Language, ac.Language);
                    break;
                case (MdQuote eq, MdQuote aq):
                    AssertInlinesEqual(eq.Inlines, aq.Inlines);
                    break;
                case (MdList el, MdList al):
                    Assert.Equal(el.Ordered, al.Ordered);
                    Assert.Equal(el.Start, al.Start);
                    Assert.Equal(el.Items.Count, al.Items.Count);
                    for (var j = 0; j < el.Items.Count; j++) AssertInlinesEqual(el.Items[j], al.Items[j]);
                    break;
                default:
                    Assert.Fail($"Block mismatch at index {i}: expected {expected[i].GetType().Name}, got {actual[i].GetType().Name}");
                    break;
            }
        }
    }

    static void AssertInlinesEqual(IReadOnlyList<MdInline> expected, IReadOnlyList<MdInline> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            switch (expected[i], actual[i])
            {
                case (MdText et, MdText at): Assert.Equal(et.Text, at.Text); break;
                case (MdLineBreak, MdLineBreak): break;
                case (MdCode ec, MdCode ac): Assert.Equal(ec.Code, ac.Code); break;
                case (MdBold eb, MdBold ab): AssertInlinesEqual(eb.Inlines, ab.Inlines); break;
                case (MdItalic ei, MdItalic ai): AssertInlinesEqual(ei.Inlines, ai.Inlines); break;
                case (MdStrike es, MdStrike as_): AssertInlinesEqual(es.Inlines, as_.Inlines); break;
                case (MdLink el, MdLink al):
                    Assert.Equal(el.Url, al.Url);
                    AssertInlinesEqual(el.Inlines, al.Inlines);
                    break;
                case (MdImage eimg, MdImage aimg):
                    Assert.Equal(eimg.AttachmentId, aimg.AttachmentId);
                    Assert.Equal(eimg.Alt, aimg.Alt);
                    break;
                default:
                    Assert.Fail($"Inline mismatch at index {i}: expected {expected[i].GetType().Name}, got {actual[i].GetType().Name}");
                    break;
            }
        }
    }

#pragma warning disable BL0016
    sealed class CountingJsRuntime : IJSRuntime
    {
        public int ImportCalls { get; private set; }
        public int EnterToSendCalls { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "import")
            {
                ImportCalls++;
                return ValueTask.FromResult((TValue)(object)new CountingJsModule(this));
            }
            return ValueTask.FromResult(default(TValue)!);
        }

        sealed class CountingJsModule(CountingJsRuntime parent) : IJSObjectReference
        {
            public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
                InvokeAsync<TValue>(identifier, CancellationToken.None, args);

            public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            {
                if (identifier == "enterToSend") parent.EnterToSendCalls++;
                return ValueTask.FromResult(default(TValue)!);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
#pragma warning restore BL0016

    sealed class FakeWorkspaceClient : IWorkspaceClient
    {
        public event Action<WorkspaceEvent>? Changed;
        public void Emit(WorkspaceEvent e) => Changed?.Invoke(e);

        readonly List<ChannelDto> channels =
        [
            new(1, "generale"),
            new(2, "random"),
            new(10, "dm-bob", IsPrivate: true, With: "bob@test.it"),
        ];

        readonly Dictionary<int, List<MessageDto>> messagesByChannel = new()
        {
            [1] =
            [
                new(1, 1, "alice@test.it", AuthorKind.User, "Messaggio radice", DateTimeOffset.UtcNow.AddMinutes(-5)),
                new(2, 1, "alpha", AuthorKind.Agent, "Risposta in thread", DateTimeOffset.UtcNow.AddMinutes(-4), ParentId: 1),
            ],
            [2] =
            [
                new(3, 2, "alice@test.it", AuthorKind.User, "Ciao random", DateTimeOffset.UtcNow.AddMinutes(-2)),
            ],
        };

        public Task StartAsync() => Task.CompletedTask;
        public Task<ReplayDto?> WatchChannelAsync(int? channelId, long afterId = -1) => Task.FromResult<ReplayDto?>(null);
        public Task SetTypingAsync(int channelId, bool typing) => Task.CompletedTask;
        public Task<bool> StopAgentAsync(int channelId, string agent) => Task.FromResult(true);
        public Task<ChannelAgentsDto> GetChannelAgentsAsync(int channelId) => Task.FromResult(new ChannelAgentsDto(["alpha", "beta"], [], true));
        public Task AddChannelAgentAsync(int channelId, string agent) => Task.CompletedTask;
        public Task RemoveChannelAgentAsync(int channelId, string agent) => Task.CompletedTask;
        public Task<List<MemoryDto>> GetChannelMemoryAsync(int channelId) => Task.FromResult<List<MemoryDto>>([]);
        public Task UploadDocumentAsync(int channelId, string fileName, string text) => Task.CompletedTask;
        public Task DeleteMemoryAsync(int channelId, long memoryId) => Task.CompletedTask;
        public Task DeleteDocumentAsync(int channelId, string sourceId) => Task.CompletedTask;
        public Task<List<ChannelDto>> GetChannelsAsync() => Task.FromResult(new List<ChannelDto>(channels));
        public Task<ChannelDto> CreateChannelAsync(string name, bool isPrivate = false) => Task.FromResult(new ChannelDto(99, name, isPrivate));
        public Task<List<string>> GetMembersAsync(int channelId) => Task.FromResult<List<string>>([]);
        public Task AddMemberAsync(int channelId, string userName) => Task.CompletedTask;
        public Task<List<MessageDto>> GetMessagesAsync(int channelId) => Task.FromResult(new List<MessageDto>(messagesByChannel.GetValueOrDefault(channelId) ?? []));
        public Task<List<MessageDto>> GetConversationsAsync(int channelId, long? before = null) => Task.FromResult(new List<MessageDto>(messagesByChannel.GetValueOrDefault(channelId) ?? []));
        public Task<ReplayDto> GetMessagesSinceAsync(int channelId, long afterId) => Task.FromResult(new ReplayDto([], false));
        public Task SendMessageAsync(int channelId, string text, long? parentId = null) => Task.CompletedTask;
        public Task MarkReadAsync(int channelId, long lastId) => Task.CompletedTask;
        public Task<List<SearchHitDto>> SearchAsync(string query) => Task.FromResult<List<SearchHitDto>>([]);
        public Task<string> WhoAmIAsync() => Task.FromResult("alice@test.it");
        public Task<ActivityDto> GetActivityAsync() => throw new NotImplementedException();
        public Task<List<WorkflowRunDto>> GetWorkflowsAsync() => throw new NotImplementedException();
        public Task<WorkflowGraphDto?> GetWorkflowGraphAsync() => throw new NotImplementedException();
        public Task<List<DebateRunDto>> GetDebatesAsync() => throw new NotImplementedException();
        public Task<AuditRunDto> StartAuditAsync(StartAuditRequest request) => throw new NotImplementedException();
        public Task<List<FlowDto>> GetFlowsAsync() => throw new NotImplementedException();
        public Task<FlowDto> SaveFlowAsync(int? id, SaveFlowRequest flow) => throw new NotImplementedException();
        public Task DeleteFlowAsync(int id) => throw new NotImplementedException();
        public Task<TaskDto> RunFlowAsync(int id, RunFlowRequest request) => throw new NotImplementedException();
        public Task<StatsDto> GetStatsAsync(int days) => throw new NotImplementedException();
        public Task<AgentLogDto> GetAgentLogAsync(string agent, int days) => throw new NotImplementedException();
        public Task<List<FeedItemDto>> GetFeedAsync() => throw new NotImplementedException();
        public Task<List<MessageDto>> GetThreadAsync(int channelId, long rootId) => throw new NotImplementedException();
        public Task MarkThreadReadAsync(int channelId, long rootId, long lastId) => throw new NotImplementedException();
        public Task<List<TaskDto>> GetTasksAsync(int channelId) => Task.FromResult<List<TaskDto>>([]);
        public Task<List<TaskDto>> GetAllTasksAsync() => Task.FromResult<List<TaskDto>>([]);
        public Task<ChannelNotifyDto> GetChannelNotifyAsync(int channelId) => Task.FromResult(new ChannelNotifyDto(""));
        public Task SetChannelNotifyAsync(int channelId, string level) => Task.CompletedTask;
        public Task<ChannelDto> OpenDirectAsync(string with) => throw new NotImplementedException();
        public Task<List<string>> GetPeopleAsync() => Task.FromResult<List<string>>([]);
        public Task<TaskDto> CreateTaskAsync(int channelId, NewTaskRequest task) => throw new NotImplementedException();
        public Task<TaskDto> CreateTaskFromMessageAsync(int channelId, long messageId) => throw new NotImplementedException();
        public Task<TaskDto> SendAsTaskAsync(int channelId, string text) => throw new NotImplementedException();
        public Task SetTaskStatusAsync(int taskId, WorkStatus status) => Task.CompletedTask;
        public Task<List<ActionCardDto>> GetCardsAsync(int channelId) => Task.FromResult<List<ActionCardDto>>([]);
        public Task<List<ReactionDto>> GetReactionsAsync(int channelId) => Task.FromResult<List<ReactionDto>>([]);
        public Task ToggleReactionAsync(int channelId, long messageId, string emoji) => Task.CompletedTask;
        public Task SendImageAsync(int channelId, string fileName, byte[] data, string? caption = null, long? parentId = null) => Task.CompletedTask;
        public Task<AttachmentDto> GetAttachmentAsync(string id) => throw new NotImplementedException();
        public Task<ActionCardDto> AnswerCardAsync(long cardId, CardAnswerRequest answer) => throw new NotImplementedException();
        public Task<List<string>> GetAgentsAsync() => Task.FromResult<List<string>>([]);
        public Task<Dictionary<string, string>> GetAgentIconsAsync() => Task.FromResult(new Dictionary<string, string>());
    }
}
