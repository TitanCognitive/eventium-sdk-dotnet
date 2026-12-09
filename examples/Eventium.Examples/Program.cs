// Runnable examples for the Eventium .NET SDK.
//
// Copyright 2026 Titan Virtual Corp.
// SPDX-License-Identifier: Apache-2.0
//
//     dotnet run --project examples/Eventium.Examples -- health
//     EVENTIUM_API_KEY=evk_... dotnet run --project examples/Eventium.Examples -- api-keys
//     EVENTIUM_API_KEY=evk_... dotnet run --project examples/Eventium.Examples -- chat "hello"
//
// One project with three commands rather than three projects: in .NET each
// extra project is another restore and another build in CI, and the point
// here is the code, not the project layout.

using System.Text.Json;
using Eventium;

var command = args.Length > 0 ? args[0] : "health";

using var client = new EventiumClient(new EventiumOptions().FromEnvironment());

switch (command)
{
    case "health":
        return await HealthAsync(client).ConfigureAwait(false);
    case "api-keys":
        return await ApiKeysAsync(client).ConfigureAwait(false);
    case "chat":
        return await ChatAsync(client, args.Length > 1 ? args[1] : "Hello.").ConfigureAwait(false);
    default:
        Console.Error.WriteLine($"Unknown command '{command}'. Try: health, api-keys, chat.");
        return 2;
}

// Is the gateway reachable, and what does this build implement?
//
// The smallest complete program: /api/health needs no credential.
static async Task<int> HealthAsync(EventiumClient client)
{
    Console.WriteLine(
        $"eventium {EventiumClient.Version}, contract {client.ContractVersion}");
    Console.WriteLine($"gateway: {client.BaseUrl}");

    JsonElement health;
    try
    {
        health = await client.Health.CheckAsync().ConfigureAwait(false);
    }
    catch (EventiumException exception)
    {
        Console.Error.WriteLine($"GET /api/health: {exception.Message}");
        return 1;
    }

    // Not "the call returned". A 200 says the gateway answered, not that it
    // is well; the body says that, and it has used two shapes across
    // releases -- which is why this is a function and not a field read.
    if (Page.HealthIsOk(health))
    {
        Console.WriteLine("health: ok");
        return 0;
    }
    Console.WriteLine($"health: NOT ok\n{health}");
    return 1;
}

// List the API keys this credential can see.
//
// Note what this does NOT do: it never reads the response's "keys" property
// by name. ApiKeys.ListAsync goes through Page.Items, which knows every
// collection key the gateway uses. Reaching past it is how SDK-DEFECT-01
// happened.
static async Task<int> ApiKeysAsync(EventiumClient client)
{
    // Whether a credential is CONFIGURED, not whether it is accepted.
    if (!client.IsAuthenticated)
    {
        Console.Error.WriteLine(
            "No credential. Set EVENTIUM_API_KEY or EVENTIUM_BEARER_TOKEN.");
        return 2;
    }

    IReadOnlyList<JsonElement> keys;
    try
    {
        keys = await client.ApiKeys.ListAsync().ConfigureAwait(false);
    }
    catch (EventiumException exception)
    {
        Console.Error.WriteLine($"GET /api/api-keys: {exception.Message}");
        return 1;
    }

    Console.WriteLine($"{keys.Count} key{(keys.Count == 1 ? "" : "s")}");
    foreach (var key in keys)
    {
        // The secret is returned once, at creation, and never again -- so
        // there is nothing here to redact.
        Console.WriteLine(
            $"  {JsonReader.StringOr(key, "id", "(no id)"),-28} " +
            $"{JsonReader.StringOr(key, "name", "(unnamed)"),-24} " +
            $"{JsonReader.StringOr(key, "created_at", "")}");
    }
    return 0;
}

// Stream one chat turn and print it as it arrives.
//
// The thing worth copying is the end. /api/chat/stream sends its 200 before
// the first token exists, so a failure arrives INSIDE the stream and a turn
// that was cut off looks exactly like one that finished.
static async Task<int> ChatAsync(EventiumClient client, string message)
{
    if (!client.IsAuthenticated)
    {
        Console.Error.WriteLine(
            "No credential. Set EVENTIUM_API_KEY or EVENTIUM_BEARER_TOKEN.");
        return 2;
    }

    // Ctrl-C cancels the turn rather than killing the process mid-write.
    using var cancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cancellation.Cancel();
    };

    ChatStream stream;
    try
    {
        stream = await client.Chat
            .StreamAsync(message, cancellationToken: cancellation.Token)
            .ConfigureAwait(false);
    }
    catch (EventiumException exception)
    {
        Console.Error.WriteLine($"POST /api/chat/stream: {exception.Message}");
        return 1;
    }

    await using (stream.ConfigureAwait(false))
    {
        try
        {
            await foreach (var evt in stream.ReadAsync(cancellation.Token).ConfigureAwait(false))
            {
                Console.Write(evt.Text);
            }
        }
        catch (EventiumStreamException exception)
        {
            // Includes an in-stream error event and a stream that stopped
            // early -- both arrive long after the 200.
            Console.WriteLine();
            Console.Error.WriteLine($"stream: {exception.Message}");
            return 1;
        }
        Console.WriteLine();

        // Ending without error is still not the same as the turn having
        // finished: a connection dropped between the last delta and the
        // terminal event ends the loop cleanly with a partial answer.
        if (!stream.Completed)
        {
            Console.Error.WriteLine(
                "warning: the stream ended without its terminal event; the answer " +
                $"above is incomplete. Resume from last_event_id={stream.LastEventId}");
            return 1;
        }
        if (!string.IsNullOrEmpty(stream.RequestId))
        {
            Console.Error.WriteLine($"request_id={stream.RequestId}");
        }
    }
    return 0;
}
