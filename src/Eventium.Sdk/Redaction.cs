// Secret redaction for logs and exception text.
//
// Copyright 2026 Titan Virtual Corp.
// SPDX-License-Identifier: Apache-2.0
//
// A secret is redacted by WHERE it appears, not by trying to recognise it:
// an allow-list of body fields is a fixed, auditable set, whereas a pattern
// that spots "things that look like keys" fails open the first time the
// format changes.
//
// There is no header list here. This client logs no header value at all,
// which is stronger than redacting a set of known names -- a header this
// SDK has never heard of still cannot leak. The narrower question of which
// headers a caller may not SET is ManagedCredentialHeaders, and it is
// deliberately only the two this SDK sends itself, matching every other
// official SDK.

using System.Globalization;
using System.Text.Json;

namespace Eventium;

internal static class Redaction
{
    internal const string Redacted = "[REDACTED]";

    /// <summary>
    /// JSON keys whose value is never printed. The same list every official
    /// Eventium SDK uses: a value redacted in one language must be redacted
    /// in all of them.
    /// </summary>
    internal static readonly HashSet<string> SecretBodyKeys =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "key", "api_key", "apikey", "secret", "client_secret",
            "signing_secret", "password", "new_password", "token",
            "access_token", "refresh_token", "id_token", "authorization",
            "session",
        };

    /// <summary>
    /// The two headers this SDK sets itself, and so the two a caller may
    /// not set through the options.
    /// </summary>
    internal static readonly HashSet<string> ManagedCredentialHeaders =
        new(StringComparer.OrdinalIgnoreCase) { "authorization", "x-api-key" };

    internal static bool IsManagedCredentialHeader(string name)
        => ManagedCredentialHeaders.Contains(name);

    /// <summary>
    /// Renders a known credential as a short, non-reusable fingerprint.
    /// </summary>
    /// <remarks>
    /// The length is kept because "the key I configured is 0 characters
    /// long" is the single most common cause of a 401, and it cannot be
    /// read off a fully blanked value.
    /// </remarks>
    internal static string Mask(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "[empty]";
        }
        // Text elements, not chars: slicing a surrogate pair in half would
        // produce mojibake, and a redaction helper must never be the thing
        // that corrupts a log line.
        var elements = new List<string>();
        var enumerator = StringInfo.GetTextElementEnumerator(value);
        while (enumerator.MoveNext())
        {
            elements.Add((string)enumerator.Current);
        }

        const int Keep = 4;
        if (elements.Count <= Keep)
        {
            return $"[redacted, len={elements.Count}]";
        }
        var prefix = string.Concat(elements.Take(Keep));
        return $"{prefix}...[redacted, len={elements.Count}]";
    }

    /// <summary>Replaces the value of every secret key, at any depth.</summary>
    internal static IReadOnlyDictionary<string, object?> RedactObject(JsonElement element)
    {
        var output = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object)
        {
            return output;
        }
        foreach (var property in element.EnumerateObject())
        {
            output[property.Name] = SecretBodyKeys.Contains(property.Name)
                ? Redacted
                : RedactValue(property.Value);
        }
        return output;
    }

    private static object? RedactValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => RedactObject(element),
        // Arrays are walked too. A list of credential objects is exactly
        // the shape the API-keys listing returns, so stopping at the top
        // level would redact nothing on the one response that most needs it.
        JsonValueKind.Array => element.EnumerateArray().Select(RedactValue).ToList(),
        _ => JsonReader.ToObject(element),
    };
}
