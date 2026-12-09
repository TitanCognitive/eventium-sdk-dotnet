// Every gateway path this SDK calls, named once.
//
// Copyright 2026 Titan Virtual Corp.
// SPDX-License-Identifier: Apache-2.0
//
// ContractTests.EveryPathIsPublished asserts each one is in the pinned
// document, so a typo or an operation that was never published cannot reach
// a release. ContractTests.PathTableMatchesPythonSdk asserts this table has
// not diverged from the Python SDK's.
//
// There is deliberately NO /projects entry: the published contract has no
// projects collection. Addressable workspace, project and channel contexts
// come back from /api/me/scopes.

using System.Collections.ObjectModel;
using System.Text;

namespace Eventium;

/// <summary>The gateway paths this SDK calls.</summary>
public static class ApiPaths
{
    /// <summary>Operation name to path. Entries may contain a {placeholder}.</summary>
    public static IReadOnlyDictionary<string, string> All { get; } =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["health"] = "/api/health",
            ["health_deps"] = "/api/health/deps",
            ["public_config"] = "/api/public-config",
            ["auth_session"] = "/api/auth/session",
            ["auth_logout"] = "/api/auth/logout",
            ["me_scopes"] = "/api/me/scopes",
            ["me_capabilities"] = "/api/me/capabilities",
            ["api_keys"] = "/api/api-keys",
            ["api_key_item"] = "/api/api-keys/{key_id}",
            ["chat_threads"] = "/api/chat/threads",
            ["chat_stream"] = "/api/chat/stream",
            ["webhook_events"] = "/api/webhooks/events",
            ["webhook_endpoints"] = "/api/webhooks/endpoints",
            ["webhook_endpoint_item"] = "/api/webhooks/endpoints/{endpoint_id}",
            ["webhook_deliveries"] = "/api/webhooks/deliveries",
            ["webhook_test"] = "/api/webhooks/test",
            ["mcp_tools"] = "/api/mcp/tools",
            ["mcp_tools_install"] = "/api/mcp/tools/install",
            ["mcp_tools_invoke"] = "/api/mcp/tools/invoke",
            ["skills"] = "/api/skills",
            ["skills_install"] = "/api/skills/install",
            ["marketplace_listings"] = "/api/marketplace/listings",
            ["marketplace_install"] = "/api/marketplace/listings/{listing_id}/install",
            ["documents_ingest"] = "/api/documents/ingest",
            ["media_uploads_init"] = "/api/media/uploads/init",
            ["workspace_agent_selection"] = "/api/workspaces/{workspace_id}/agent-selection",
            ["workspace_memory_selection"] = "/api/workspaces/{workspace_id}/memory-selection",
        });

    /// <summary>The path registered under <paramref name="name"/>.</summary>
    /// <exception cref="EventiumException">If the name is unknown.</exception>
    public static string Of(string name)
        => All.TryGetValue(name, out var path)
            ? path
            : throw new EventiumException($"Unknown path name '{name}'.");

    /// <summary>Substitutes one {placeholder}, percent-encoding the value.</summary>
    internal static string Fill(string template, string placeholder, string value)
        => template.Replace($"{{{placeholder}}}", PercentEncode(value), StringComparison.Ordinal);

    /// <summary>Percent-encodes a path segment.</summary>
    /// <remarks>
    /// Everything outside RFC 3986's unreserved set is encoded, <c>/</c>
    /// included: an identifier containing a slash must not be able to add a
    /// path segment, which is how a crafted id reaches an endpoint the
    /// caller never addressed. <c>Uri.EscapeDataString</c> is close but
    /// leaves some characters alone across runtimes, so this is written out
    /// rather than delegated.
    /// </remarks>
    internal static string PercentEncode(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var isUnreserved =
                (b >= (byte)'A' && b <= (byte)'Z') ||
                (b >= (byte)'a' && b <= (byte)'z') ||
                (b >= (byte)'0' && b <= (byte)'9') ||
                b == (byte)'-' || b == (byte)'.' || b == (byte)'_' || b == (byte)'~';

            if (isUnreserved)
            {
                builder.Append((char)b);
            }
            else
            {
                builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"%{b:X2}");
            }
        }
        return builder.ToString();
    }
}
