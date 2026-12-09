// Reading JSON the gateway does not fully type.
//
// Copyright 2026 Titan Virtual Corp.
// SPDX-License-Identifier: Apache-2.0
//
// Responses are handed back as JsonElement rather than generated DTOs. The
// published schemas do not type every field, and a DTO that silently drops
// what it does not know is worse than a document you can see all of.

using System.Text.Json;

namespace Eventium;

/// <summary>Helpers for reading a <see cref="JsonElement"/> safely.</summary>
/// <remarks>
/// Named JsonReader rather than Json because <c>Eventium.Json</c> collides
/// with <c>System.Net.Http.Json</c> for anyone who has both namespaces in
/// scope, which is most callers of an HTTP client.
/// </remarks>
public static class JsonReader
{
    /// <summary>A string property, or <c>null</c>.</summary>
    public static string? String(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(name, out var value) ||
            value.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        return value.GetString();
    }

    /// <summary>A string property, or <paramref name="fallback"/>.</summary>
    public static string StringOr(JsonElement element, string name, string fallback)
        => String(element, name) ?? fallback;

    /// <summary>A property, or <c>null</c> when absent.</summary>
    public static JsonElement? Get(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(name, out var value))
        {
            return null;
        }
        return value;
    }

    /// <summary>Converts an element to plain CLR objects.</summary>
    public static object? ToObject(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject()
            .ToDictionary(property => property.Name, property => ToObject(property.Value)),
        JsonValueKind.Array => element.EnumerateArray().Select(ToObject).ToList(),
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt64(out var integer)
            ? integer
            : element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };
}
