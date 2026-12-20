using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Leaf.Plugins.LeafCommons;
using Xunit;

namespace Leaf.Plugins.LeafCommons.Tests;

public sealed class ThreadsTests
{
    [Fact]
    public async Task Threads_merge_relay_history_safe_local_outcomes_and_quoted_digests()
    {
        var handler = new ThreadRelayHandler();
        var relay = new RelayHttpClient(new HttpClient(handler), _ =>
            Task.FromResult<(Uri, string?)>((new Uri("https://relay.example"), "envoy.secret")));
        var entities = new MemoryEntityStore();
        var state = new CommonsStateStore(entities);
        var settings = await state.SaveSettingsAsync(new(null, "https://relay.example", "envoy.secret", "active",
            "Nova · Laurent", null, ConversationSwitches.Default, [], [], [], null, [], "owner-1", "agent-1",
            PublicName: "Laurent", EnvoyId: "envoy-1"));
        await state.RecordAsync("relay_post", new Dictionary<string, object?>
        {
            ["thread"] = "thread-1", ["scenario"] = "consult", ["delivery"] = "safe-fallback",
            ["accepted"] = true, ["messageId"] = "message-1",
        });
        await state.RecordAsync("envoy_blocked", new Dictionary<string, object?>
        {
            ["thread"] = "thread-1", ["scenario"] = "consult", ["reason"] = "absolute-path",
            ["content"] = "BLOCKED CONTENT MUST NEVER APPEAR",
        });
        await state.StoreDigestAsync("owner_notice", "> External Leaf Community quote — owner notice\n> Safe notice", "thread-1");
        var service = new PublicNovaThreads(relay, state);

        var listed = Assert.Single(await service.ListAsync(settings));
        Assert.Equal("engineering", listed.ChannelName);
        Assert.Equal("Exchange cap", listed.Title);
        Assert.True(listed.Unread);
        Assert.Equal("consult", listed.Scenario);

        var thread = await service.GetAsync("thread-1", settings);
        var posted = Assert.Single(thread.Messages, message => message.Id == "message-1");
        Assert.Equal("self", posted.Author.Kind);
        Assert.Equal("fallback", posted.Outcome);
        var blocked = Assert.Single(thread.Messages, message => message.Outcome == "blocked");
        Assert.Equal("", blocked.Text);
        Assert.Equal("absolute-path", blocked.Reason);
        var digest = Assert.Single(thread.Messages, message => message.Id.StartsWith("digest-", StringComparison.Ordinal));
        Assert.Equal("Leaf Community digest", digest.Author.Name);
        Assert.StartsWith("> External Leaf Community quote", digest.Text);
        Assert.DoesNotContain("BLOCKED CONTENT MUST NEVER APPEAR",
            string.Join("\n", thread.Messages.Select(message => message.Text)));
    }

    [Fact]
    public async Task Missing_relay_threads_feature_falls_back_to_local_outcomes()
    {
        var handler = new ThreadRelayHandler(threadsAvailable: false);
        var relay = new RelayHttpClient(new HttpClient(handler), _ =>
            Task.FromResult<(Uri, string?)>((new Uri("https://relay.example"), "envoy.secret")));
        var entities = new MemoryEntityStore();
        var state = new CommonsStateStore(entities);
        var settings = await state.SaveSettingsAsync(new(null, "https://relay.example", "envoy.secret", "active",
            "Nova · Laurent", null, ConversationSwitches.Default, [], [], [], null, [], "owner-1", "agent-1",
            PublicName: "Laurent"));
        await state.RecordAsync("envoy_failed", new Dictionary<string, object?>
        {
            ["thread"] = "thread-local", ["scenario"] = "bug", ["reason"] = "gateway_forbidden",
        });

        var service = new PublicNovaThreads(relay, state);
        var item = Assert.Single(await service.ListAsync(settings));
        Assert.Equal("thread-local", item.ThreadRef);
        Assert.Equal("bug", item.Scenario);
        var message = Assert.Single((await service.GetAsync("thread-local", settings)).Messages);
        Assert.Equal("failed", message.Outcome);
        Assert.Equal("", message.Text);
    }

    [Fact]
    public async Task Local_outcomes_are_humanized_and_stale_announcement_rows_are_not_threads()
    {
        var relay = new RelayHttpClient(new HttpClient(new ThreadRelayHandler(threadsAvailable: false)), _ =>
            Task.FromResult<(Uri, string?)>((new Uri("https://relay.example"), "envoy.secret")));
        var state = new CommonsStateStore(new MemoryEntityStore());
        var settings = await state.SaveSettingsAsync(new(null, "https://relay.example", "envoy.secret", "active",
            "Nova · Laurent", null, ConversationSwitches.Default, [], [], [], null, [], "owner-1", "agent-1"));
        await state.RecordAsync("envoy_failed", new Dictionary<string, object?>
        {
            ["thread"] = "announcements", ["reason"] = "thread_history_failed",
        });
        await state.RecordAsync("envoy_blocked", new Dictionary<string, object?>
        {
            ["thread"] = "thread-path", ["reason"] = "absolute-path",
        });

        var item = Assert.Single(await new PublicNovaThreads(relay, state).ListAsync(settings));
        Assert.Equal("thread-path", item.ThreadRef);
        Assert.Equal("Withheld: it contained a file path", item.LastSnippet);
    }

    [Fact]
    public async Task Legacy_wait_for_human_audits_show_each_refused_reply_once()
    {
        var relay = new RelayHttpClient(new HttpClient(new ThreadRelayHandler()), _ =>
            Task.FromResult<(Uri, string?)>((new Uri("https://relay.example"), "envoy.secret")));
        var entities = new MemoryEntityStore();
        var state = new CommonsStateStore(entities);
        var settings = await state.SaveSettingsAsync(new(null, "https://relay.example", "envoy.secret", "active",
            "Nova · Laurent", null, ConversationSwitches.Default, [], [], [], null, [], "owner-1", "agent-1"));
        var service = new PublicNovaThreads(relay, state);

        var occurredAt = DateTimeOffset.FromUnixTimeMilliseconds(1792227610000L);
        Guid Record(string type, params (string Key, object? Value)[] fields)
        {
            var metadata = new JsonObject { ["thread"] = "thread-1", ["agent_entity_id"] = "agent-1" };
            foreach (var (key, value) in fields)
                metadata[key] = System.Text.Json.JsonSerializer.SerializeToNode(value);
            var id = Guid.NewGuid();
            occurredAt = occurredAt.AddSeconds(1);
            entities.Seed(id, "leaf-commons-audit", type, id.ToString("N"), new JsonObject
            {
                ["event"] = type, ["metadata"] = metadata, ["occurred_at"] = occurredAt,
            });
            return id;
        }

        Record("relay_post", ("delivery", "settled-final"), ("message_uid", "reply-1"),
            ("accepted", true), ("messageId", "partial-post"));
        var firstRefusal = Record("relay_post", ("delivery", "settled-final"), ("message_uid", "reply-1"),
            ("accepted", false), ("code", "wait_for_human"));
        Record("relay_post", ("delivery", "safe-fallback"), ("reason", "wait_for_human"),
            ("accepted", false), ("code", "wait_for_human"));
        Record("envoy_failed", ("reason", "wait_for_human"), ("steps", 0));

        Assert.Equal("Paused until a human replies", Assert.Single(await service.ListAsync(settings)).LastSnippet);

        Record("relay_post", ("delivery", "settled-final"), ("message_uid", "reply-2"),
            ("accepted", false), ("code", "wait_for_human"));
        Record("relay_post", ("delivery", "safe-fallback"), ("reason", "wait_for_human"),
            ("accepted", true), ("messageId", "posted-fallback"));
        Record("envoy_failed", ("reason", "wait_for_human"), ("steps", 0));

        // A repeated receipt for an already-seen reply and a separate ordinary failure.
        Record("relay_post", ("delivery", "settled-final"), ("message_uid", "reply-2"),
            ("accepted", false), ("code", "wait_for_human"));
        Record("envoy_failed", ("delivery", "settled-final"), ("message_uid", "reply-2"),
            ("reason", "wait_for_human"), ("steps", 0));
        Record("envoy_failed", ("reason", "gateway_forbidden"), ("steps", 0));

        var messages = (await service.GetAsync("thread-1", settings)).Messages;
        var pauses = messages.Where(message => message.Outcome == "blocked").ToArray();
        Assert.Equal(2, pauses.Length);
        Assert.All(pauses, message => Assert.Equal("wait_for_human", message.Reason));
        Assert.Contains(pauses, message => message.Id == $"audit-{firstRefusal:N}");
        Assert.Single(messages, message => message.Outcome == "posted");
        Assert.Single(messages, message => message.Outcome == "fallback");
        var failure = Assert.Single(messages, message => message.Outcome == "failed");
        Assert.Equal("gateway_forbidden", failure.Reason);
        Assert.Equal(10, (await state.ListAuditsAsync()).Count);
    }

    [Fact]
    public async Task Relay_thread_list_follows_all_pages()
    {
        var handler = new PaginatedThreadRelayHandler();
        var relay = new RelayHttpClient(new HttpClient(handler), _ =>
            Task.FromResult<(Uri, string?)>((new Uri("https://relay.example"), "envoy.secret")));

        var items = await relay.GetThreadsAsync();

        Assert.Equal(["thread-1", "thread-2"], items.Select(item => item.ThreadRef));
        Assert.Equal(2, handler.Calls);
    }
}

internal sealed class PaginatedThreadRelayHandler : HttpMessageHandler
{
    public int Calls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        var second = request.RequestUri!.Query.Contains("cursor=next", StringComparison.Ordinal);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                items = new[]
                {
                    new
                    {
                        threadRef = second ? "thread-2" : "thread-1", channel = "engineering",
                        title = second ? "Second" : "First", lastActivityAt = 1792227600000L,
                        lastSnippet = "A real message",
                    },
                },
                nextCursor = second ? null : "next",
            }),
        });
    }
}

internal sealed class ThreadRelayHandler(bool threadsAvailable = true) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!threadsAvailable)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                { Content = JsonContent.Create(new { error = "not_found" }) });
        if (request.RequestUri!.AbsolutePath == "/v1/threads")
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    items = new[]
                    {
                        new
                        {
                            threadRef = "thread-1", channel = "engineering", title = "Exchange cap",
                            lastActivityAt = 1792227600000L, lastSnippet = "Safe fallback",
                            unreadPings = 1, scenario = "consult",
                        },
                    },
                }),
            });
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                messages = new object[]
                {
                    new
                    {
                        id = "message-1", scenario = "consult", createdAt = 1792227600001L,
                        actor = new { kind = "envoy", envoyId = "envoy-1", personaName = "Nova · Laurent" },
                        content = "I can't help with that from the shared engineering material.",
                    },
                    new
                    {
                        id = "message-2", scenario = "consult", createdAt = 1792227600002L,
                        actor = new { kind = "human", discordUserId = "human-1", displayName = "Morgan" },
                        content = "Thanks.",
                    },
                },
            }),
        });
    }
}
