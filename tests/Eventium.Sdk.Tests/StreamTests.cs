// NDJSON streaming behaviour.
//
// Copyright 2026 Titan Virtual Corp.
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Eventium;
using Xunit;

namespace Eventium.Sdk.Tests;

public sealed class StreamTests
{
    private static EventiumClient ClientFor(Gateway gateway) =>
        new(new EventiumOptions
        {
            BaseUrl = gateway.BaseUrl,
            ApiKey = "evk_live_TOPSECRET",
            MaxRetries = 0,
        });

    private static ChatEvent EventOf(string json)
    {
        using var document = JsonDocument.Parse(json);
        var clone = document.RootElement.Clone();
        // ChatEvent's constructor is internal; InternalsVisibleTo makes it
        // reachable from this assembly.
        return (ChatEvent)Activator.CreateInstance(
            typeof(ChatEvent),
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
            binder: null, args: [clone], culture: null)!;
    }

    [Fact]
    public async Task ACompleteTurnStreamsAndReportsCompleted()
    {
        // The real envelope: the payload is under "data", not at the top
        // level.
        using var gateway = new Gateway(Gateway.Ndjson(
            """{"type":"response.delta","data":{"delta":"Hel"},"sequence":1,"event_id":"e1"}""",
            """{"type":"response.delta","data":{"delta":"lo"},"sequence":2,"event_id":"e2"}""",
            """{"type":"done","sequence":3,"event_id":"e3"}"""));
        using var client = ClientFor(gateway);

        await using var stream = await client.Chat.StreamAsync("hi");
        var text = await stream.CollectTextAsync();

        Assert.Equal("Hello", text);
        Assert.True(stream.Completed);
        Assert.Equal("e3", stream.LastEventId);
        Assert.Equal("application/x-ndjson", gateway.Last.Headers.Get("Accept"));
    }

    [Fact]
    public void ATopLevelTextIsNotThePayload()
    {
        // The assertion that fails if the payload is read from the top
        // level. The Rust SDK shipped that bug with fixtures written to
        // match it -- SDK-DEFECT-01's failure mode, inside the programme
        // built to prevent it.
        Assert.Equal(string.Empty,
            EventOf("""{"type":"response.delta","text":"hi"}""").Text);

        foreach (var key in new[] { "delta", "text", "content" })
        {
            // Built with concatenation rather than an interpolated raw
            // string: the payload ends in two closing braces, which an
            // interpolated raw string reads as an interpolation hole.
            var json = "{\"type\":\"response.delta\",\"data\":{\"" + key + "\":\"hi\"}}";
            Assert.Equal("hi", EventOf(json).Text);
        }

        // Precedence, same as every other official SDK.
        Assert.Equal("d", EventOf(
            """{"type":"response.delta","data":{"content":"c","text":"t","delta":"d"}}""").Text);

        // Only a delta carries text.
        Assert.Equal(string.Empty,
            EventOf("""{"type":"done","data":{"delta":"hi"}}""").Text);
    }

    [Fact]
    public async Task ATurnThatStopsEarlyIsAnErrorNotAnEnd()
    {
        // No done event. A 200 is not a completed turn, and reporting this
        // as a clean end is how a truncated reply gets stored as a complete
        // one.
        using var gateway = new Gateway(Gateway.Ndjson(
            """{"type":"response.delta","data":{"delta":"par"},"sequence":1,"event_id":"e1"}"""));
        using var client = ClientFor(gateway);

        await using var stream = await client.Chat.StreamAsync("hi");
        var exception = await Assert.ThrowsAsync<EventiumStreamException>(
            () => stream.CollectTextAsync());

        Assert.Contains("terminal", exception.Message, StringComparison.Ordinal);
        Assert.False(stream.Completed);
        Assert.Equal("e1", stream.LastEventId);
    }

    [Fact]
    public async Task AnErrorEventInsideA200IsAnError()
    {
        using var gateway = new Gateway(Gateway.Ndjson(
            """{"type":"response.delta","data":{"delta":"x"},"sequence":1}""",
            """{"type":"error","data":{"message":"the model refused"},"sequence":2}"""));
        using var client = ClientFor(gateway);

        await using var stream = await client.Chat.StreamAsync("hi");

        var seen = 0;
        var exception = await Assert.ThrowsAsync<EventiumStreamException>(async () =>
        {
            await foreach (var _ in stream.ReadAsync())
            {
                seen++;
            }
        });

        Assert.Equal(1, seen);
        Assert.Contains("refused", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EventsOutOfOrderAreRefused()
    {
        using var gateway = new Gateway(Gateway.Ndjson(
            """{"type":"response.delta","data":{"delta":"a"},"sequence":2}""",
            """{"type":"response.delta","data":{"delta":"b"},"sequence":1}"""));
        using var client = ClientFor(gateway);

        await using var stream = await client.Chat.StreamAsync("hi");
        var exception = await Assert.ThrowsAsync<EventiumStreamException>(async () =>
        {
            await foreach (var _ in stream.ReadAsync())
            {
            }
        });
        Assert.Contains("backwards", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AResumeSendsTheLastEventId()
    {
        using var gateway = new Gateway(Gateway.Ndjson("""{"type":"done","sequence":1}"""));
        using var client = ClientFor(gateway);

        await using var stream = await client.Chat.StreamAsync("hi", lastEventId: "e7");
        await stream.CollectTextAsync();

        Assert.Equal("e7", gateway.Last.Headers.Get("Last-Event-ID"));
    }

    [Fact]
    public async Task ABlankLineIsAHeartbeatNotAnEnd()
    {
        using var gateway = new Gateway(Gateway.Ndjson(
            """{"type":"response.delta","data":{"delta":"a"},"sequence":1}""",
            "",
            """{"type":"done","sequence":2}"""));
        using var client = ClientFor(gateway);

        await using var stream = await client.Chat.StreamAsync("hi");
        Assert.Equal("a", await stream.CollectTextAsync());
        Assert.True(stream.Completed);
    }

    [Fact]
    public async Task AnAuthFailureIsAnErrorNotAnEmptyStream()
    {
        // The status is checked before the stream is handed back, so a 401
        // throws here rather than yielding a stream that produces nothing.
        using var gateway = new Gateway(Gateway.Json(401, """{"error":"Invalid API key"}"""));
        using var client = ClientFor(gateway);

        var exception = await Assert.ThrowsAsync<EventiumApiException>(
            () => client.Chat.StreamAsync("hi"));
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, exception.StatusCode);
    }

    [Fact]
    public async Task CancellationStopsTheTurn()
    {
        using var gateway = new Gateway(Gateway.Ndjson(
            """{"type":"response.delta","data":{"delta":"a"},"sequence":1}""",
            """{"type":"done","sequence":2}"""));
        using var client = ClientFor(gateway);

        await using var stream = await client.Chat.StreamAsync("hi");
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in stream.ReadAsync(cancellation.Token))
            {
            }
        });
        Assert.False(stream.Completed);
    }
}
