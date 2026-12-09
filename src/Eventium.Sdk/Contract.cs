// The pinned API contract, embedded in the assembly.
//
// Copyright 2026 Titan Virtual Corp.
// SPDX-License-Identifier: Apache-2.0
//
// A copy of the document the gateway serves at /api/openapi.json is compiled
// in as an embedded resource, so a client can state which contract it
// implements without a file or a network call.
// sdk/contract/pipeline/pin_contract.py --check asserts this copy is
// byte-identical to the authoritative snapshot.

using System.Reflection;
using System.Text.Json;

namespace Eventium;

/// <summary>The pinned API contract.</summary>
public static class Contract
{
    private const string ResourceName = "Eventium.Sdk.openapi.json";

    private static readonly Lazy<string> RawJson = new(() =>
    {
        var assembly = typeof(Contract).GetTypeInfo().Assembly;
        using var stream = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new EventiumException(
                $"The embedded contract resource '{ResourceName}' is missing from the " +
                "assembly. This is a build error: the SDK cannot state which contract " +
                "it implements.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    private static readonly Lazy<JsonDocument> Parsed = new(() =>
    {
        try
        {
            return JsonDocument.Parse(RawJson.Value);
        }
        catch (JsonException exception)
        {
            // The document is compiled in, so a parse failure is a
            // build-time mistake rather than anything a caller did. Failing
            // loudly is correct: a client that silently reports "contract
            // unknown" is worse than one that cannot start.
            throw new EventiumException("The embedded contract is not valid JSON.", exception);
        }
    });

    /// <summary>The pinned OpenAPI document, as JSON text.</summary>
    public static string Json => RawJson.Value;

    /// <summary>The parsed document's root element.</summary>
    public static JsonElement Document => Parsed.Value.RootElement;

    /// <summary>The contract's <c>info.version</c>, e.g. <c>2026-08-11</c>.</summary>
    public static string Version
    {
        get
        {
            var info = JsonReader.Get(Document, "info");
            return info is null ? string.Empty : JsonReader.StringOr(info.Value, "version", string.Empty);
        }
    }

    /// <summary>Every path the contract publishes.</summary>
    public static IReadOnlyList<string> Paths
    {
        get
        {
            var paths = JsonReader.Get(Document, "paths");
            if (paths is not { ValueKind: JsonValueKind.Object } value)
            {
                return [];
            }
            return value.EnumerateObject().Select(property => property.Name).ToList();
        }
    }

    /// <summary>Whether the contract publishes <paramref name="path"/>.</summary>
    public static bool Publishes(string path) => Paths.Contains(path, StringComparer.Ordinal);
}
