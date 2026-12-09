// The twelve namespaces, one method per published operation.
//
// Copyright 2026 Titan Virtual Corp.
// SPDX-License-Identifier: Apache-2.0
//
// Operations the platform implements but does not publish are ABSENT. That
// is a boundary, not an omission: an undocumented route carries no
// compatibility guarantee, and a client that called one would break its
// users on a deployment they could not see.
//
// There is no Projects namespace, because the published contract has no
// projects collection. Me.ScopesAsync is the discovery operation.

using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Eventium;

/// <summary>Base for the twelve namespaces.</summary>
public abstract class ApiNamespace
{
    internal ApiNamespace(EventiumClient client) => Client = client;

    /// <summary>The owning client.</summary>
    protected EventiumClient Client { get; }

    internal static void RequireText(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new EventiumArgumentException($"{name} must not be empty.");
        }
    }

    internal static void RequireUuid(string? value, string name)
    {
        RequireText(value, name);
        if (!Guid.TryParseExact(value, "D", out _))
        {
            throw new EventiumArgumentException($"{name} must be a UUID, got '{value}'.");
        }
    }

    /// <summary>
    /// Mints a UUIDv4 from the OS entropy source, formatted as the gateway
    /// expects.
    /// </summary>
    internal static string NewClientThreadId()
    {
        var bytes = RandomNumberGenerator.GetBytes(16);
        bytes[6] = (byte)((bytes[6] & 0x0f) | 0x40); // version 4
        bytes[8] = (byte)((bytes[8] & 0x3f) | 0x80); // variant 1
        var hex = Convert.ToHexString(bytes).ToLowerInvariant();
        return string.Create(CultureInfo.InvariantCulture,
            $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..32]}");
    }
}

/// <summary>Liveness and dependency status. No credential required.</summary>
public sealed class HealthNamespace : ApiNamespace
{
    internal HealthNamespace(EventiumClient client) : base(client) { }

    /// <summary><c>GET /api/health</c>.</summary>
    public Task<JsonElement> CheckAsync(CancellationToken cancellationToken = default)
        => Client.SendAsync(new ApiRequest(HttpMethod.Get, ApiPaths.Of("health")), cancellationToken);

    /// <summary><c>GET /api/health/deps</c>.</summary>
    public Task<JsonElement> DependenciesAsync(CancellationToken cancellationToken = default)
        => Client.SendAsync(new ApiRequest(HttpMethod.Get, ApiPaths.Of("health_deps")), cancellationToken);
}

/// <summary>Public configuration. No credential required.</summary>
public sealed class PlatformNamespace : ApiNamespace
{
    internal PlatformNamespace(EventiumClient client) : base(client) { }

    /// <summary><c>GET /api/public-config</c>.</summary>
    public Task<JsonElement> ConfigAsync(CancellationToken cancellationToken = default)
        => Client.SendAsync(new ApiRequest(HttpMethod.Get, ApiPaths.Of("public_config")), cancellationToken);
}

/// <summary>Identity, scopes and capabilities.</summary>
public sealed class MeNamespace : ApiNamespace
{
    internal MeNamespace(EventiumClient client) : base(client) { }

    /// <summary>
    /// <c>GET /api/me/scopes</c> -- the contexts this credential can
    /// address. This is the project-discovery operation; the published
    /// contract has no <c>/projects</c> collection.
    /// </summary>
    public async Task<IReadOnlyList<JsonElement>> ScopesAsync(
        CancellationToken cancellationToken = default)
    {
        var body = await Client
            .SendAsync(new ApiRequest(HttpMethod.Get, ApiPaths.Of("me_scopes")), cancellationToken)
            .ConfigureAwait(false);
        return Page.Items(body);
    }

    /// <summary>
    /// <c>GET /api/me/capabilities</c>. Answers 404 for a scope the
    /// credential does not own, and <b>503 when the entitlement authority
    /// is unreachable</b> -- it fails closed, so do not read a 503 as "no
    /// access".
    /// </summary>
    public Task<JsonElement> CapabilitiesAsync(
        string? workspaceId = null, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrEmpty(workspaceId))
        {
            RequireUuid(workspaceId, nameof(workspaceId));
        }
        var request = new ApiRequest(HttpMethod.Get, ApiPaths.Of("me_capabilities"))
            .WithQuery("workspace_id", workspaceId);
        return Client.SendAsync(request, cancellationToken);
    }

    /// <summary>
    /// Confirms the configured credential is accepted, cheaply.
    /// </summary>
    /// <remarks>
    /// Returns <c>false</c> only for a genuine 401. Any other failure
    /// throws, because "the gateway is down" and "your key is wrong" are
    /// different answers, and collapsing them is how a service tells
    /// someone to rotate a key that was fine.
    /// </remarks>
    public async Task<bool> VerifyCredentialAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await Client
                .SendAsync(new ApiRequest(HttpMethod.Get, ApiPaths.Of("me_scopes")), cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (EventiumApiException exception) when (exception.StatusCode == HttpStatusCode.Unauthorized)
        {
            return false;
        }
    }

    /// <summary>Whether a capability document grants a capability.</summary>
    public static bool Allows(JsonElement document, string capability)
    {
        var granted = JsonReader.Get(document, "capabilities");
        if (granted is null)
        {
            return false;
        }
        return Page.Items(granted.Value)
            .Any(item => item.ValueKind == JsonValueKind.String &&
                         string.Equals(item.GetString(), capability, StringComparison.Ordinal));
    }
}

/// <summary>Developer API keys.</summary>
public sealed class ApiKeysNamespace : ApiNamespace
{
    internal ApiKeysNamespace(EventiumClient client) : base(client) { }

    /// <summary>
    /// <c>GET /api/api-keys</c>.
    /// </summary>
    /// <remarks>
    /// The collection is read through <see cref="Page.Items"/> rather than
    /// by naming <c>keys</c> here. Reaching past that abstraction is how
    /// SDK-DEFECT-01 happened.
    /// </remarks>
    public async Task<IReadOnlyList<JsonElement>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        var body = await Client
            .SendAsync(new ApiRequest(HttpMethod.Get, ApiPaths.Of("api_keys")), cancellationToken)
            .ConfigureAwait(false);
        return Page.Items(body);
    }

    /// <summary>
    /// <c>POST /api/api-keys</c>. The response carries the secret <b>once
    /// and never again</b>; store it before discarding the value.
    /// </summary>
    public Task<JsonElement> CreateAsync(
        string name, IReadOnlyList<string>? scopes = null,
        CancellationToken cancellationToken = default)
    {
        RequireText(name, nameof(name));
        var body = new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = name };
        if (scopes is { Count: > 0 })
        {
            body["scopes"] = scopes;
        }
        return Client.SendAsync(
            new ApiRequest(HttpMethod.Post, ApiPaths.Of("api_keys")).WithBody(body),
            cancellationToken);
    }

    /// <summary><c>DELETE /api/api-keys/{key_id}</c>.</summary>
    public Task<JsonElement> DeleteAsync(string keyId, CancellationToken cancellationToken = default)
    {
        RequireText(keyId, nameof(keyId));
        var path = ApiPaths.Fill(ApiPaths.Of("api_key_item"), "key_id", keyId);
        return Client.SendAsync(new ApiRequest(HttpMethod.Delete, path), cancellationToken);
    }
}

/// <summary>Webhook endpoints, event types and deliveries.</summary>
public sealed class WebhooksNamespace : ApiNamespace
{
    internal WebhooksNamespace(EventiumClient client) : base(client) { }

    /// <summary><c>GET /api/webhooks/events</c>.</summary>
    public async Task<IReadOnlyList<JsonElement>> EventTypesAsync(
        CancellationToken cancellationToken = default)
        => Page.Items(await Client
            .SendAsync(new ApiRequest(HttpMethod.Get, ApiPaths.Of("webhook_events")), cancellationToken)
            .ConfigureAwait(false));

    /// <summary><c>GET /api/webhooks/endpoints</c>.</summary>
    public async Task<IReadOnlyList<JsonElement>> ListEndpointsAsync(
        CancellationToken cancellationToken = default)
        => Page.Items(await Client
            .SendAsync(new ApiRequest(HttpMethod.Get, ApiPaths.Of("webhook_endpoints")), cancellationToken)
            .ConfigureAwait(false));

    /// <summary><c>POST /api/webhooks/endpoints</c>.</summary>
    public Task<JsonElement> CreateEndpointAsync(
        string url, IReadOnlyList<string> events, string? description = null,
        CancellationToken cancellationToken = default)
    {
        RequireText(url, nameof(url));
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new EventiumArgumentException(
                "A webhook destination must be https://: the gateway posts signed payloads to it.");
        }
        var body = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["url"] = url,
            ["events"] = events,
        };
        if (!string.IsNullOrEmpty(description))
        {
            body["description"] = description;
        }
        return Client.SendAsync(
            new ApiRequest(HttpMethod.Post, ApiPaths.Of("webhook_endpoints")).WithBody(body),
            cancellationToken);
    }

    /// <summary><c>PATCH /api/webhooks/endpoints/{endpoint_id}</c>.</summary>
    public Task<JsonElement> UpdateEndpointAsync(
        string endpointId, IReadOnlyDictionary<string, object?> patch,
        CancellationToken cancellationToken = default)
    {
        RequireText(endpointId, nameof(endpointId));
        var path = ApiPaths.Fill(ApiPaths.Of("webhook_endpoint_item"), "endpoint_id", endpointId);
        return Client.SendAsync(
            new ApiRequest(HttpMethod.Patch, path).WithBody(patch), cancellationToken);
    }

    /// <summary>
    /// <c>DELETE /api/webhooks/endpoints/{endpoint_id}</c>.
    /// <paramref name="hard"/> requests permanent removal; the default
    /// deactivates and is reversible.
    /// </summary>
    public Task<JsonElement> DeleteEndpointAsync(
        string endpointId, bool hard = false, CancellationToken cancellationToken = default)
    {
        RequireText(endpointId, nameof(endpointId));
        var path = ApiPaths.Fill(ApiPaths.Of("webhook_endpoint_item"), "endpoint_id", endpointId);
        var request = new ApiRequest(HttpMethod.Delete, path);
        if (hard)
        {
            request.WithQuery("hard", "true");
        }
        return Client.SendAsync(request, cancellationToken);
    }

    /// <summary><c>GET /api/webhooks/deliveries</c>. A limit of 0 or less is omitted.</summary>
    public async Task<IReadOnlyList<JsonElement>> DeliveriesAsync(
        int limit = 0, CancellationToken cancellationToken = default)
    {
        var request = new ApiRequest(HttpMethod.Get, ApiPaths.Of("webhook_deliveries"));
        if (limit > 0)
        {
            request.WithQuery("limit", limit.ToString(CultureInfo.InvariantCulture));
        }
        return Page.Items(await Client.SendAsync(request, cancellationToken).ConfigureAwait(false));
    }

    /// <summary><c>POST /api/webhooks/test</c>. Every argument is optional.</summary>
    public Task<JsonElement> SendTestAsync(
        string? eventType = null, string? endpointId = null,
        IReadOnlyDictionary<string, object?>? data = null,
        CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(eventType))
        {
            body["event_type"] = eventType;
        }
        if (!string.IsNullOrEmpty(endpointId))
        {
            body["endpoint_id"] = endpointId;
        }
        if (data is not null)
        {
            body["data"] = data;
        }
        return Client.SendAsync(
            new ApiRequest(HttpMethod.Post, ApiPaths.Of("webhook_test")).WithBody(body),
            cancellationToken);
    }
}

/// <summary>Threads and streamed turns.</summary>
public sealed class ChatNamespace : ApiNamespace
{
    internal ChatNamespace(EventiumClient client) : base(client) { }

    /// <summary><c>GET /api/chat/threads</c>.</summary>
    public async Task<IReadOnlyList<JsonElement>> ListThreadsAsync(
        CancellationToken cancellationToken = default)
        => Page.Items(await Client
            .SendAsync(new ApiRequest(HttpMethod.Get, ApiPaths.Of("chat_threads")), cancellationToken)
            .ConfigureAwait(false));

    /// <summary>
    /// <c>POST /api/chat/threads</c>.
    /// </summary>
    /// <remarks>
    /// <paramref name="clientThreadId"/> is stored by the gateway as the
    /// thread's <c>source_id</c>, so re-sending the same value returns the
    /// existing thread rather than creating a second one -- which is what
    /// makes a retried create safe. One is minted when omitted.
    /// <para>
    /// No <c>Idempotency-Key</c> is sent, matching every other official
    /// SDK: the idempotency here is the gateway's, and an operation that
    /// retries in one language and not another is a portability trap.
    /// </para>
    /// </remarks>
    public Task<JsonElement> CreateThreadAsync(
        string? mode = null, string? clientThreadId = null, string? title = null,
        string? workspaceId = null, string? projectId = null, string? channelId = null,
        CancellationToken cancellationToken = default)
    {
        mode ??= "single";
        if (mode is not ("single" or "multi"))
        {
            throw new EventiumArgumentException(
                $"mode must be \"single\" or \"multi\", got '{mode}'.");
        }
        if (!string.IsNullOrEmpty(workspaceId))
        {
            RequireUuid(workspaceId, nameof(workspaceId));
        }
        // project_id is validated like workspace_id: the server 422s a non-UUID,
        // and nameof(projectId) keeps a projectId refusal distinguishable from a
        // workspaceId one rather than arriving as an opaque gateway 422.
        if (!string.IsNullOrEmpty(projectId))
        {
            RequireUuid(projectId, nameof(projectId));
        }

        var body = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["mode"] = mode,
            ["client_thread_id"] = string.IsNullOrEmpty(clientThreadId)
                ? NewClientThreadId()
                : clientThreadId,
        };
        foreach (var (key, value) in new[]
        {
            ("title", title), ("workspace_id", workspaceId),
            ("project_id", projectId), ("channel_id", channelId),
        })
        {
            if (!string.IsNullOrEmpty(value))
            {
                body[key] = value;
            }
        }
        return Client.SendAsync(
            new ApiRequest(HttpMethod.Post, ApiPaths.Of("chat_threads")).WithBody(body),
            cancellationToken);
    }

    /// <summary>
    /// Opens a streamed turn with <c>POST /api/chat/stream</c>.
    /// </summary>
    /// <remarks>
    /// The HTTP status is checked before this returns, so an authentication
    /// or entitlement failure throws here rather than yielding an empty
    /// stream. Dispose the returned stream when done.
    /// </remarks>
    public async Task<ChatStream> StreamAsync(
        string message, string? threadId = null, string? workspaceId = null,
        string? lastEventId = null, CancellationToken cancellationToken = default)
    {
        RequireText(message, nameof(message));
        if (!string.IsNullOrEmpty(workspaceId))
        {
            RequireUuid(workspaceId, nameof(workspaceId));
        }

        var body = new Dictionary<string, object?>(StringComparer.Ordinal) { ["message"] = message };
        if (!string.IsNullOrEmpty(threadId))
        {
            body["thread_id"] = threadId;
        }
        if (!string.IsNullOrEmpty(workspaceId))
        {
            body["workspace_id"] = workspaceId;
        }

        var request = new ApiRequest(HttpMethod.Post, ApiPaths.Of("chat_stream"))
        {
            Accept = "application/x-ndjson",
        };
        request.WithBody(body);

        var message2 = Client.BuildMessage(request);
        if (!string.IsNullOrEmpty(lastEventId))
        {
            message2.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        }

        HttpResponseMessage response;
        try
        {
            response = await Client.Http
                .SendAsync(message2, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw new EventiumTransportException(
                "POST /api/chat/stream failed before a response arrived.", exception);
        }
        finally
        {
            message2.Dispose();
        }

        var status = (int)response.StatusCode;
        if (status is < 200 or >= 300)
        {
            using (response)
            {
                var text = await response.Content
                    .ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                JsonElement? parsed = null;
                try
                {
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        parsed = JsonDocument.Parse(text).RootElement.Clone();
                    }
                }
                catch (JsonException)
                {
                    parsed = null;
                }
                throw EventiumApiException.From(response, parsed, null);
            }
        }

        var stream = await response.Content
            .ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return new ChatStream(response, stream);
    }
}

/// <summary>MCP tools.</summary>
public sealed class McpNamespace : ApiNamespace
{
    internal McpNamespace(EventiumClient client) : base(client) { }

    /// <summary><c>GET /api/mcp/tools</c>.</summary>
    public async Task<IReadOnlyList<JsonElement>> ListToolsAsync(
        CancellationToken cancellationToken = default)
        => Page.Items(await Client
            .SendAsync(new ApiRequest(HttpMethod.Get, ApiPaths.Of("mcp_tools")), cancellationToken)
            .ConfigureAwait(false));

    /// <summary><c>POST /api/mcp/tools/install</c>.</summary>
    public Task<JsonElement> InstallToolAsync(
        string tool, string? scope = null, CancellationToken cancellationToken = default)
    {
        RequireText(tool, nameof(tool));
        var body = new Dictionary<string, object?>(StringComparer.Ordinal) { ["tool"] = tool };
        if (!string.IsNullOrEmpty(scope))
        {
            body["scope"] = scope;
        }
        return Client.SendAsync(
            new ApiRequest(HttpMethod.Post, ApiPaths.Of("mcp_tools_install")).WithBody(body),
            cancellationToken);
    }

    /// <summary><c>POST /api/mcp/tools/invoke</c>.</summary>
    public Task<JsonElement> InvokeToolAsync(
        string tool, IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default)
    {
        RequireText(tool, nameof(tool));
        var body = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["tool"] = tool,
            ["arguments"] = arguments,
        };
        return Client.SendAsync(
            new ApiRequest(HttpMethod.Post, ApiPaths.Of("mcp_tools_invoke")).WithBody(body),
            cancellationToken);
    }
}

/// <summary>Installable skills.</summary>
public sealed class SkillsNamespace : ApiNamespace
{
    internal SkillsNamespace(EventiumClient client) : base(client) { }

    /// <summary><c>GET /api/skills</c>.</summary>
    public async Task<IReadOnlyList<JsonElement>> ListAsync(
        CancellationToken cancellationToken = default)
        => Page.Items(await Client
            .SendAsync(new ApiRequest(HttpMethod.Get, ApiPaths.Of("skills")), cancellationToken)
            .ConfigureAwait(false));

    /// <summary><c>POST /api/skills/install</c>.</summary>
    public Task<JsonElement> InstallAsync(
        string skill, string? scope = null, CancellationToken cancellationToken = default)
    {
        RequireText(skill, nameof(skill));
        var body = new Dictionary<string, object?>(StringComparer.Ordinal) { ["skill"] = skill };
        if (!string.IsNullOrEmpty(scope))
        {
            body["scope"] = scope;
        }
        return Client.SendAsync(
            new ApiRequest(HttpMethod.Post, ApiPaths.Of("skills_install")).WithBody(body),
            cancellationToken);
    }
}

/// <summary>Listings and installation.</summary>
public sealed class MarketplaceNamespace : ApiNamespace
{
    internal MarketplaceNamespace(EventiumClient client) : base(client) { }

    /// <summary><c>GET /api/marketplace/listings</c>.</summary>
    public async Task<IReadOnlyList<JsonElement>> ListingsAsync(
        CancellationToken cancellationToken = default)
        => Page.Items(await Client
            .SendAsync(new ApiRequest(HttpMethod.Get, ApiPaths.Of("marketplace_listings")), cancellationToken)
            .ConfigureAwait(false));

    /// <summary><c>POST /api/marketplace/listings</c>.</summary>
    public Task<JsonElement> CreateListingAsync(
        IReadOnlyDictionary<string, object?> listing, CancellationToken cancellationToken = default)
        => Client.SendAsync(
            new ApiRequest(HttpMethod.Post, ApiPaths.Of("marketplace_listings")).WithBody(listing),
            cancellationToken);

    /// <summary><c>POST /api/marketplace/listings/{listing_id}/install</c>.</summary>
    public Task<JsonElement> InstallAsync(
        string listingId, IReadOnlyDictionary<string, object?>? options = null,
        CancellationToken cancellationToken = default)
    {
        RequireText(listingId, nameof(listingId));
        var path = ApiPaths.Fill(ApiPaths.Of("marketplace_install"), "listing_id", listingId);
        return Client.SendAsync(
            new ApiRequest(HttpMethod.Post, path).WithBody(options), cancellationToken);
    }
}

/// <summary>Document ingestion.</summary>
public sealed class DocumentsNamespace : ApiNamespace
{
    internal DocumentsNamespace(EventiumClient client) : base(client) { }

    /// <summary><c>POST /api/documents/ingest</c>. Supply content or url.</summary>
    public Task<JsonElement> IngestAsync(
        IReadOnlyDictionary<string, object?> document, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!document.ContainsKey("content") && !document.ContainsKey("url"))
        {
            throw new EventiumArgumentException("Document ingestion needs content or url.");
        }
        return Client.SendAsync(
            new ApiRequest(HttpMethod.Post, ApiPaths.Of("documents_ingest")).WithBody(document),
            cancellationToken);
    }
}

/// <summary>Media uploads.</summary>
public sealed class MediaNamespace : ApiNamespace
{
    internal MediaNamespace(EventiumClient client) : base(client) { }

    /// <summary><c>POST /api/media/uploads/init</c>.</summary>
    public Task<JsonElement> InitUploadAsync(
        IReadOnlyDictionary<string, object?> descriptor, string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        var request = new ApiRequest(HttpMethod.Post, ApiPaths.Of("media_uploads_init"))
            .WithBody(descriptor);
        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            request.WithIdempotencyKey(idempotencyKey);
        }
        return Client.SendAsync(request, cancellationToken);
    }
}

/// <summary>Per-workspace agent and memory selection.</summary>
public sealed class WorkspacesNamespace : ApiNamespace
{
    internal WorkspacesNamespace(EventiumClient client) : base(client) { }

    /// <summary><c>PUT /api/workspaces/{workspace_id}/agent-selection</c>.</summary>
    public Task<JsonElement> SelectAgentAsync(
        string workspaceId, IReadOnlyDictionary<string, object?> selection,
        CancellationToken cancellationToken = default)
    {
        RequireUuid(workspaceId, nameof(workspaceId));
        var path = ApiPaths.Fill(ApiPaths.Of("workspace_agent_selection"), "workspace_id", workspaceId);
        return Client.SendAsync(
            new ApiRequest(HttpMethod.Put, path).WithBody(selection), cancellationToken);
    }

    /// <summary><c>PUT /api/workspaces/{workspace_id}/memory-selection</c>.</summary>
    public Task<JsonElement> SelectMemoryAsync(
        string workspaceId, IReadOnlyDictionary<string, object?> selection,
        CancellationToken cancellationToken = default)
    {
        RequireUuid(workspaceId, nameof(workspaceId));
        var path = ApiPaths.Fill(ApiPaths.Of("workspace_memory_selection"), "workspace_id", workspaceId);
        return Client.SendAsync(
            new ApiRequest(HttpMethod.Put, path).WithBody(selection), cancellationToken);
    }
}

/// <summary>The twelve namespaces, hung off the client.</summary>
public sealed partial class EventiumClient
{
    /// <summary>Liveness and dependency status.</summary>
    public HealthNamespace Health => new(this);

    /// <summary>Public configuration.</summary>
    public PlatformNamespace Platform => new(this);

    /// <summary>Identity, scopes and capabilities.</summary>
    public MeNamespace Me => new(this);

    /// <summary>Developer API keys.</summary>
    public ApiKeysNamespace ApiKeys => new(this);

    /// <summary>Webhook endpoints and deliveries.</summary>
    public WebhooksNamespace Webhooks => new(this);

    /// <summary>Threads and streamed turns.</summary>
    public ChatNamespace Chat => new(this);

    /// <summary>MCP tools.</summary>
    public McpNamespace Mcp => new(this);

    /// <summary>Installable skills.</summary>
    public SkillsNamespace Skills => new(this);

    /// <summary>Listings and installation.</summary>
    public MarketplaceNamespace Marketplace => new(this);

    /// <summary>Document ingestion.</summary>
    public DocumentsNamespace Documents => new(this);

    /// <summary>Media uploads.</summary>
    public MediaNamespace Media => new(this);

    /// <summary>Agent and memory selection.</summary>
    public WorkspacesNamespace Workspaces => new(this);
}
