// Resolving the collection out of a page response.
//
// Copyright 2026 Titan Virtual Corp.
// SPDX-License-Identifier: Apache-2.0
//
// The gateway does not use one property name for every collection. Which
// name a given operation uses is part of the contract, and a client that
// hardcodes one is correct for one endpoint and silently empty for the rest.

using System.Collections.ObjectModel;
using System.Text.Json;

namespace Eventium;

/// <summary>Reading a page response's collection.</summary>
public static class Page
{
    /// <summary>
    /// Keys the gateway has used for a page's collection, in precedence
    /// order.
    /// </summary>
    /// <remarks>
    /// New keys are <b>appended, never inserted</b>: precedence is
    /// observable behaviour for a response carrying two of them, so
    /// inserting one would silently change which collection an existing
    /// caller receives.
    /// <para>
    /// <c>keys</c> was missing from this list in all four official SDKs
    /// until 2026-11-12 (SDK-DEFECT-01), which made the API-keys listing
    /// return an empty collection from a perfectly good response --
    /// indistinguishable from an account with no keys. The guard against a
    /// repeat is not vigilance but
    /// <c>ContractTests.EveryContractCollectionKeyIsRecognised</c>, which
    /// derives the required set from the pinned contract instead of
    /// trusting this list to be complete.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<string> CollectionKeys { get; } = new ReadOnlyCollection<string>(
    [
        "items", "data", "results", "threads", "scopes", "tools",
        "skills", "endpoints", "deliveries", "events", "listings", "keys",
    ]);

    /// <summary>
    /// The collection inside a page response, or an empty list.
    /// </summary>
    /// <remarks>
    /// A bare array is a collection. An object is searched for the first
    /// recognised key whose value is <b>an array</b> -- the value check
    /// matters because <c>keys</c> is an ordinary English word and some
    /// other response may use it for a scalar or an object, which is not a
    /// page.
    /// </remarks>
    public static IReadOnlyList<JsonElement> Items(JsonElement page)
    {
        if (page.ValueKind == JsonValueKind.Array)
        {
            return page.EnumerateArray().ToList();
        }
        if (page.ValueKind != JsonValueKind.Object)
        {
            return [];
        }
        foreach (var key in CollectionKeys)
        {
            if (page.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array)
            {
                return value.EnumerateArray().ToList();
            }
        }
        return [];
    }

    /// <summary>Whether the response carries a recognised collection.</summary>
    public static bool HasCollection(JsonElement page)
    {
        if (page.ValueKind == JsonValueKind.Array)
        {
            return true;
        }
        if (page.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        return CollectionKeys.Any(key =>
            page.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array);
    }

    /// <summary>The opaque cursor for the next page, if there is one.</summary>
    public static string? NextCursor(JsonElement page)
    {
        if (page.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        foreach (var key in new[] { "next_cursor", "nextCursor", "cursor", "next" })
        {
            var cursor = JsonReader.String(page, key);
            if (cursor is { Length: > 0 })
            {
                return cursor;
            }
        }
        return null;
    }

    /// <summary>
    /// Whether the gateway reported healthy.
    /// </summary>
    /// <remarks>
    /// <c>/api/health</c> has answered both <c>{"status":"ok"}</c> and
    /// <c>{"ok":true}</c> across releases, so both are accepted and
    /// anything else reads as not healthy rather than being guessed at.
    /// </remarks>
    public static bool HealthIsOk(JsonElement health)
    {
        if (health.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        if (health.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
        {
            return true;
        }
        var status = JsonReader.String(health, "status");
        return status is "ok" or "healthy";
    }
}
