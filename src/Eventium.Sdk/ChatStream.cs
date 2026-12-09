// NDJSON streaming for /api/chat/stream.
//
// Copyright 2026 Titan Virtual Corp.
// SPDX-License-Identifier: Apache-2.0
//
// Three things about this endpoint drive the design:
//
//   * It is NDJSON, not SSE. One JSON object per line.
//   * The HTTP status is sent BEFORE the first token exists, so a failure
//     arrives inside a 200 as an error event. A client that checks only the
//     status reports a failed turn as a success with no content.
//   * A stream that stops early looks exactly like one that finished. The
//     difference is the terminal done event, which is why Completed exists
//     and why ending without one throws rather than returning.

using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Eventium;

/// <summary>One event of a chat turn.</summary>
/// <remarks>
/// The payload lives under <c>data</c>, not at the top level: the envelope
/// is <c>{type, event_id, sequence, data: {...}}</c>. That is observed
/// behaviour -- the contract types this operation as
/// <c>application/x-ndjson</c> with no schema -- and it is kept identical to
/// the Python and C SDKs.
/// </remarks>
public readonly struct ChatEvent : IEquatable<ChatEvent>
{
    /// <summary>The raw event.</summary>
    public JsonElement Raw { get; }

    internal ChatEvent(JsonElement raw) => Raw = raw;

    /// <summary>The event's <c>type</c>, or <c>""</c>.</summary>
    public string Type => JsonReader.StringOr(Raw, "type", string.Empty);

    /// <summary>The event's payload object, if it has one.</summary>
    public JsonElement? Data => JsonReader.Get(Raw, "data");

    /// <summary>
    /// The incremental text of a <c>response.delta</c>, or <c>""</c>.
    /// </summary>
    /// <remarks>
    /// The <c>delta</c>, <c>text</c>, <c>content</c> precedence is the same
    /// as every other official SDK's.
    /// </remarks>
    public string Text
    {
        get
        {
            if (Type != "response.delta" || Data is not { } data)
            {
                return string.Empty;
            }
            foreach (var key in new[] { "delta", "text", "content" })
            {
                if (JsonReader.String(data, key) is { } value)
                {
                    return value;
                }
            }
            return string.Empty;
        }
    }

    /// <summary>The event id, used to resume.</summary>
    public string? Id => JsonReader.String(Raw, "event_id");

    /// <summary>The event's monotonic sequence, if it has one.</summary>
    public long? Sequence
    {
        get
        {
            var value = JsonReader.Get(Raw, "sequence");
            return value is { ValueKind: JsonValueKind.Number } number &&
                   number.TryGetInt64(out var sequence)
                ? sequence
                : null;
        }
    }

    /// <summary>Whether this event ends the stream.</summary>
    public bool IsTerminal => Type is "done" or "error" or "request.cancelled";

    /// <inheritdoc />
    public bool Equals(ChatEvent other) => Raw.Equals(other.Raw);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ChatEvent other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Raw.GetHashCode();

    /// <summary>Compares two events.</summary>
    public static bool operator ==(ChatEvent left, ChatEvent right) => left.Equals(right);

    /// <summary>Compares two events.</summary>
    public static bool operator !=(ChatEvent left, ChatEvent right) => !left.Equals(right);
}

/// <summary>A pull iterator over a chat turn. Dispose it when done.</summary>
public sealed class ChatStream : IAsyncDisposable, IDisposable
{
    private readonly HttpResponseMessage _response;
    private readonly Stream _body;
    private readonly StreamReader _reader;
    private long? _lastSequence;
    private bool _disposed;

    internal ChatStream(HttpResponseMessage response, Stream body)
    {
        _response = response;
        _body = body;
        _reader = new StreamReader(body);
        RequestId = response.Headers.TryGetValues("X-Request-ID", out var ids)
            ? ids.FirstOrDefault() ?? string.Empty
            : string.Empty;
    }

    /// <summary>
    /// Whether a terminal event was seen.
    /// </summary>
    /// <remarks>
    /// <c>false</c> after an early exit, which is the honest reading of a
    /// partial answer: it was not finished, it was stopped.
    /// </remarks>
    public bool Completed { get; private set; }

    /// <summary>
    /// The newest event id seen. Pass it back as <c>lastEventId</c> to
    /// <b>resume</b> a turn rather than re-run it.
    /// </summary>
    public string LastEventId { get; private set; } = string.Empty;

    /// <summary>The turn's correlation id, or <c>""</c>.</summary>
    public string RequestId { get; }

    /// <summary>
    /// Reads the turn event by event.
    /// </summary>
    /// <exception cref="EventiumStreamException">
    /// For an in-stream <c>error</c> event, for events out of sequence
    /// order, and for a stream that ended without its terminal event.
    /// </exception>
    public async IAsyncEnumerable<ChatEvent> ReadAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var line = await _reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                if (!Completed)
                {
                    // The connection closed between the last delta and the
                    // terminal event. Reporting this as a clean end is how a
                    // truncated reply gets stored as a complete one.
                    throw new EventiumStreamException(
                        "The stream ended without its terminal event; the turn did not " +
                        $"finish. Resume from last_event_id='{LastEventId}'.");
                }
                yield break;
            }

            if (Handle(line) is not { } evt)
            {
                // A blank or unparseable line is skipped rather than ending
                // the turn: a heartbeat must not look like an end.
                continue;
            }
            yield return evt;
        }
    }

    /// <summary>Accumulates the whole turn's text.</summary>
    /// <exception cref="EventiumStreamException">If the turn did not finish.</exception>
    public async Task<string> CollectTextAsync(CancellationToken cancellationToken = default)
    {
        var builder = new System.Text.StringBuilder();
        await foreach (var evt in ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            builder.Append(evt.Text);
        }
        return builder.ToString();
    }

    private ChatEvent? Handle(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        JsonElement raw;
        try
        {
            raw = JsonDocument.Parse(trimmed).RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }

        var evt = new ChatEvent(raw);

        if (evt.Sequence is { } sequence)
        {
            if (_lastSequence is { } previous && sequence <= previous)
            {
                // Out of order or replayed. Silently accepting it would
                // duplicate or reorder text in the rendered answer.
                throw new EventiumStreamException(
                    $"Event sequence went backwards: {previous} then {sequence}.");
            }
            _lastSequence = sequence;
        }
        if (evt.Id is { Length: > 0 } id)
        {
            LastEventId = id;
        }

        if (evt.Type == "error")
        {
            Completed = true;
            var message = evt.Data is { } data ? JsonReader.String(data, "message") : null;
            throw new EventiumStreamException(
                message ?? "The gateway reported an error inside the stream.");
        }
        if (evt.IsTerminal)
        {
            Completed = true;
        }
        return evt;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _reader.Dispose();
        _body.Dispose();
        _response.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _reader.Dispose();
        await _body.DisposeAsync().ConfigureAwait(false);
        _response.Dispose();
    }
}
