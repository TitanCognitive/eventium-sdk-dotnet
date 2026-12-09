# Eventium .NET SDK

The official .NET client for the [Eventium API](https://api.eventium.ai).

```csharp
using Eventium;

using var client = new EventiumClient(new EventiumOptions().FromEnvironment());

foreach (var scope in await client.Me.ScopesAsync())
{
    Console.WriteLine($"{Json.StringOr(scope, "kind", "")} {Json.StringOr(scope, "id", "")}");
}
```

.NET 8 or newer. **Zero runtime package references** — transport is
`System.Net.Http`, JSON is `System.Text.Json`, and both ship with the
runtime.

---

## Installing

```bash
dotnet add package Eventium.Sdk
```

**Published.** `Eventium.Sdk` 0.1.0 is on NuGet as of 2026-12-09. Install with
`dotnet add package Eventium.Sdk`.

Published from the maintainer workstation, not through CI.

`0.1.0` is pre-release: the API may change before `1.0`.

## What this covers

One method per operation in the **published** Eventium developer contract,
a byte-identical copy of which is embedded so `ContractVersion` needs no
network call. Operations the platform implements but does not publish are
deliberately absent: an undocumented route carries no compatibility
guarantee, and a client that called one would break its users on a
deployment they could not see.

| Namespace | Operations |
|---|---|
| `client.Health` | `CheckAsync`, `DependenciesAsync` |
| `client.Platform` | `ConfigAsync` |
| `client.Me` | `ScopesAsync`, `CapabilitiesAsync`, `VerifyCredentialAsync`, `Allows` |
| `client.ApiKeys` | `ListAsync`, `CreateAsync`, `DeleteAsync` |
| `client.Webhooks` | `EventTypesAsync`, `ListEndpointsAsync`, `CreateEndpointAsync`, `UpdateEndpointAsync`, `DeleteEndpointAsync`, `DeliveriesAsync`, `SendTestAsync` |
| `client.Chat` | `ListThreadsAsync`, `CreateThreadAsync`, `StreamAsync` |
| `client.Mcp` | `ListToolsAsync`, `InstallToolAsync`, `InvokeToolAsync` |
| `client.Skills` | `ListAsync`, `InstallAsync` |
| `client.Marketplace` | `ListingsAsync`, `CreateListingAsync`, `InstallAsync` |
| `client.Documents` | `IngestAsync` |
| `client.Media` | `InitUploadAsync` |
| `client.Workspaces` | `SelectAgentAsync`, `SelectMemoryAsync` |

There is **no `Projects` namespace**, because the published contract has no
projects collection. `client.Me.ScopesAsync()` is the discovery operation.

`client.SendAsync` with a hand-built `ApiRequest` is public for the same
reason: an operation added to the contract after this release stays
reachable without waiting for a new version.

## Reading a response

Responses come back as `JsonElement` rather than generated DTOs. The
gateway's published schemas do not type every field, and a DTO that silently
drops what it does not know is worse than a document you can see all of.

```csharp
var page = await client.SendAsync(new ApiRequest(HttpMethod.Get, "/api/api-keys"));
foreach (var item in Page.Items(page))
{
    Console.WriteLine(Json.StringOr(item, "id", ""));
}
```

**Never read a collection by name.** `GET /api/api-keys` returns its items
under `keys`, while others use `items`, `data`, `endpoints` and more — so a
caller that hardcodes one is correct for one endpoint and silently empty for
the rest. `Page.Items` knows all of them.

## Errors

```csharp
try
{
    var keys = await client.ApiKeys.ListAsync();
}
catch (EventiumApiException exception) when (exception.Status == 401)
{
    // credential rejected
}
```

The gateway speaks three error dialects and documents one. All three
normalise to `EventiumApiException`, so an auth failure is not reported as
"unknown error".

**Read `Retryable` together with `RetryableStated`.** The gateway answers
`503` for a permanently closed entitlement gate as well as for a transient
failure. `RetryableStated` is `true` only when the *server* said so.

## Streaming chat

`/api/chat/stream` is NDJSON, not SSE, and it carries failures *inside* a
200: the status is sent before the first token exists.

```csharp
await using var stream = await client.Chat.StreamAsync("hello");

await foreach (var evt in stream.ReadAsync(cancellationToken))
{
    Console.Write(evt.Text);
}

if (!stream.Completed)
{
    // The connection stopped; the turn did not finish.
    Console.Error.WriteLine($"resume from {stream.LastEventId}");
}
```

`ReadAsync` throws `EventiumStreamException` for an in-stream `error` event,
for events out of sequence, and for a stream that ended without its terminal
`done`. After a clean loop, `Completed` is what separates "the turn
finished" from "the connection stopped".

The event payload lives under `data` (`data.delta`, then `data.text`, then
`data.content`). The envelope is observed behaviour: the contract types this
operation as `application/x-ndjson` with no schema.

## Authentication

`new EventiumOptions().FromEnvironment()` reads `EVENTIUM_API_KEY`,
`EVENTIUM_BEARER_TOKEN` and `EVENTIUM_BASE_URL`. Properties set afterwards
win.

Four refusals, all from the constructor before any request exists: a
credential over plaintext outside loopback; an API key *and* a bearer token
together; a credential in the URL's userinfo; and `Authorization` or
`X-Api-Key` supplied through `DefaultHeaders`, which would bypass the first
three.

`Cookie` is **not** refused — a session cookie against a development gateway
is legitimate. Every official SDK refuses the same two and no more.

`client.IsAuthenticated` reports whether a credential is **configured**, not
whether it is **accepted**. `client.Me.VerifyCredentialAsync()` is the cheap
way to ask, and returns `false` only for a genuine 401 — any other failure
throws, because "the gateway is down" and "your key is wrong" are different
answers.

## Logging and secrets

`EventiumOptions.Logger` takes an `Action<string>`. **No header value is
ever logged**, secret or not. The URL is logged in full, so do not put a
secret in a query parameter. `EventiumClient.ToString()` is overridden so a
client interpolated into a string shows a masked credential rather than the
key.

## Development

```bash
dotnet build -c Release
dotnet test
dotnet pack -c Release
```

The transport tests run a real `HttpListener` on a real loopback port and
reach it through the same `HttpClient` path used in production, because a
stubbed `HttpMessageHandler` would test the stub.

## License

Apache-2.0. See [LICENSE](LICENSE) and [NOTICE](NOTICE).
