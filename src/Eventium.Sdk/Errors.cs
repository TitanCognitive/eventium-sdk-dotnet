// One exception type over three wire dialects.
//
// Copyright 2026 Titan Virtual Corp.
// SPDX-License-Identifier: Apache-2.0
//
// The gateway speaks three and documents one:
//
//   1. eventium.error.v1 -- {"error": {"code", "message", "retryable", ...}},
//      the documented envelope.
//   2. A flat {"error": "Invalid API key"}, produced by the credential layer
//      before any handler runs. Every 401 looks like this.
//   3. The framework's own {"code": 405, "message": ...} for an unrouted path.
//
// A client that understands only the documented envelope reports every
// authentication failure as "unknown error".

using System.Net;
using System.Text.Json;

namespace Eventium;

/// <summary>Base type for everything this SDK throws.</summary>
public class EventiumException : Exception
{
    /// <summary>Creates an exception with a message.</summary>
    public EventiumException(string message) : base(message) { }

    /// <summary>Creates an exception wrapping an inner cause.</summary>
    public EventiumException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>A local misconfiguration. No request was sent.</summary>
public sealed class EventiumConfigurationException : EventiumException
{
    /// <summary>Creates a configuration exception.</summary>
    public EventiumConfigurationException(string message) : base(message) { }
}

/// <summary>An argument was empty or malformed. No request was sent.</summary>
public sealed class EventiumArgumentException : EventiumException
{
    /// <summary>Creates an argument exception.</summary>
    public EventiumArgumentException(string message) : base(message) { }
}

/// <summary>No HTTP response was produced.</summary>
public sealed class EventiumTransportException : EventiumException
{
    /// <summary>Creates a transport exception.</summary>
    public EventiumTransportException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// A redirect was refused. Following it would have sent the credential to a
/// host the caller never named.
/// </summary>
public sealed class EventiumRedirectException : EventiumException
{
    /// <summary>Where the gateway tried to send the request.</summary>
    public string Location { get; }

    /// <summary>Creates a redirect exception.</summary>
    public EventiumRedirectException(string location)
        : base($"Refused a redirect to {location}.") => Location = location;
}

/// <summary>
/// A stream failed after its 200. A 200 is not a completed turn.
/// </summary>
public sealed class EventiumStreamException : EventiumException
{
    /// <summary>Creates a stream exception.</summary>
    public EventiumStreamException(string message) : base(message) { }
}

/// <summary>A non-2xx response, normalised across all three dialects.</summary>
public sealed class EventiumApiException : EventiumException
{
    /// <summary>The HTTP status.</summary>
    public HttpStatusCode StatusCode { get; }

    /// <summary>The numeric HTTP status.</summary>
    public int Status => (int)StatusCode;

    /// <summary>The server's code, or a synthetic <c>HTTP_&lt;status&gt;</c>.</summary>
    public string Code { get; }

    /// <summary>
    /// Whether a retry may succeed. Read it together with
    /// <see cref="RetryableStated"/>: the gateway answers 503 both for a
    /// transient failure and for a permanently closed entitlement gate, so
    /// this is only trustworthy when the server actually said it.
    /// </summary>
    public bool Retryable { get; }

    /// <summary>
    /// <c>true</c> when the <em>server</em> stated retryability;
    /// <c>false</c> when this SDK inferred it from the status.
    /// </summary>
    public bool RetryableStated { get; }

    /// <summary>The gateway's correlation id, if it gave one.</summary>
    public string? RequestId { get; }

    /// <summary>The capability a 403 named, if it named one.</summary>
    public string? Capability { get; }

    /// <summary>A server-stated wait before retrying.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>The remaining error fields, with secrets redacted.</summary>
    public IReadOnlyDictionary<string, object?> Details { get; }

    internal EventiumApiException(
        HttpStatusCode statusCode,
        string code,
        string message,
        bool retryable,
        bool retryableStated,
        string? requestId,
        string? capability,
        TimeSpan? retryAfter,
        IReadOnlyDictionary<string, object?> details)
        : base(Render(statusCode, code, message, requestId))
    {
        StatusCode = statusCode;
        Code = code;
        Retryable = retryable;
        RetryableStated = retryableStated;
        RequestId = requestId;
        Capability = capability;
        RetryAfter = retryAfter;
        Details = details;
    }

    private static string Render(HttpStatusCode status, string code, string message, string? requestId)
    {
        var text = $"[{(int)status} {code}] {message}";
        return requestId is { Length: > 0 } ? $"{text} (request_id={requestId})" : text;
    }

    /// <summary>Statuses this SDK retries when the server made no statement.</summary>
    /// <remarks>
    /// 503 is here, and that is exactly why <see cref="RetryableStated"/>
    /// exists: a 503 from a fail-closed entitlement gate is permanent, and
    /// only the server can say which kind it is.
    /// </remarks>
    internal static bool StatusIsRetryable(int status) => status switch
    {
        408 or 425 or 429 or 500 or 502 or 503 or 504 => true,
        _ => false,
    };

    internal static EventiumApiException From(
        HttpResponseMessage response, JsonElement? body, string? retryAfterHeader)
    {
        var code = string.Empty;
        var message = string.Empty;
        var retryable = false;
        var retryableStated = false;
        string? requestId = response.Headers.TryGetValues("X-Request-ID", out var ids)
            ? ids.FirstOrDefault()
            : null;
        string? capability = null;
        TimeSpan? retryAfter = null;
        IReadOnlyDictionary<string, object?> details = new Dictionary<string, object?>();

        if (body is { ValueKind: JsonValueKind.Object } root &&
            root.TryGetProperty("error", out var error))
        {
            switch (error.ValueKind)
            {
                case JsonValueKind.Object:
                    // Dialect 1: the documented envelope.
                    code = JsonReader.String(error, "code") ?? string.Empty;
                    message = JsonReader.String(error, "message") ?? string.Empty;
                    if (error.TryGetProperty("retryable", out var stated) &&
                        (stated.ValueKind == JsonValueKind.True || stated.ValueKind == JsonValueKind.False))
                    {
                        retryable = stated.GetBoolean();
                        retryableStated = true;
                    }
                    capability = JsonReader.String(error, "capability");
                    requestId ??= JsonReader.String(error, "request_id");
                    if (error.TryGetProperty("retry_after", out var after) &&
                        after.ValueKind == JsonValueKind.Number)
                    {
                        retryAfter = TimeSpan.FromSeconds(after.GetDouble());
                    }
                    details = Redaction.RedactObject(error);
                    break;

                case JsonValueKind.String:
                    // Dialect 2: the flat credential-layer string.
                    message = error.GetString() ?? string.Empty;
                    break;

                default:
                    break;
            }
        }
        else if (body is { ValueKind: JsonValueKind.Object } framework)
        {
            // Dialect 3: the framework's own shape. Its "code" is an integer
            // status, not a string code, so it is not used as one -- that
            // would produce codes like "405" that collide with nothing and
            // mean nothing.
            message = JsonReader.String(framework, "message") ?? string.Empty;
        }

        if (retryAfter is null && double.TryParse(retryAfterHeader, out var seconds))
        {
            // Only delta-seconds. The HTTP-date form is ignored on purpose:
            // acting on an absolute timestamp means trusting the client
            // clock, and a skewed clock turns a polite wait into a hot loop.
            retryAfter = TimeSpan.FromSeconds(seconds);
        }

        var status = (int)response.StatusCode;
        if (message.Length == 0)
        {
            message = $"HTTP {status}";
        }
        if (code.Length == 0)
        {
            code = $"HTTP_{status}";
        }
        if (!retryableStated)
        {
            retryable = StatusIsRetryable(status);
        }

        return new EventiumApiException(
            response.StatusCode, code, message, retryable, retryableStated,
            requestId, capability, retryAfter, details);
    }
}
