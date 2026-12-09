// When a request may be sent again, and how long to wait.
//
// Copyright 2026 Titan Virtual Corp.
// SPDX-License-Identifier: Apache-2.0
//
// The rule that matters is the second one. A non-idempotent request that
// failed TRANSIENTLY may already have been applied -- the gateway could have
// processed it and lost the response -- so replaying it risks a silent
// duplicate. A duplicate is worse than a visible error, so this SDK does not
// retry one unless the caller supplied an idempotency key or the server
// itself said retryable: true.

using System.Security.Cryptography;

namespace Eventium;

internal static class Retry
{
    internal static bool IsIdempotent(HttpMethod method) =>
        method == HttpMethod.Get ||
        method == HttpMethod.Head ||
        method == HttpMethod.Options ||
        method == HttpMethod.Put ||
        method == HttpMethod.Delete;

    internal static bool ShouldRetry(
        EventiumException failure, HttpMethod method, string? idempotencyKey,
        int attempt, int maxRetries)
    {
        if (attempt >= maxRetries)
        {
            return false;
        }

        var retryable = failure switch
        {
            EventiumApiException api => api.Retryable,
            EventiumTransportException => true,
            _ => false,
        };
        if (!retryable)
        {
            return false;
        }

        if (IsIdempotent(method) || !string.IsNullOrEmpty(idempotencyKey))
        {
            return true;
        }

        // Non-idempotent, no key: only an explicit server statement unlocks
        // a replay. An inferred retryable is this SDK's guess, and a guess
        // is not a good enough reason to risk applying a write twice.
        return failure is EventiumApiException { RetryableStated: true, Retryable: true };
    }

    /// <summary>How long to wait before attempt <paramref name="attempt"/>.</summary>
    /// <remarks>
    /// Full jitter: uniform over <c>[0, capped exponential]</c> rather than
    /// <c>capped/2 + jitter</c>. Full jitter spreads a thundering herd
    /// properly; the half-and-jitter variant leaves every client waking in
    /// the same half of the window.
    /// </remarks>
    internal static TimeSpan Backoff(EventiumOptions options, int attempt, TimeSpan? stated)
    {
        if (stated is { } wait)
        {
            // Honoured, but capped: a mistaken or hostile Retry-After must
            // not be able to park a caller for an hour.
            if (wait < TimeSpan.Zero)
            {
                return TimeSpan.Zero;
            }
            return wait > options.MaxRetryAfter ? options.MaxRetryAfter : wait;
        }

        var ceiling = options.InitialBackoff;
        for (var i = 0; i < attempt && ceiling < options.MaxBackoff; i++)
        {
            ceiling += ceiling;
        }
        if (ceiling > options.MaxBackoff)
        {
            ceiling = options.MaxBackoff;
        }

        var milliseconds = (long)ceiling.TotalMilliseconds;
        if (milliseconds <= 0)
        {
            return TimeSpan.Zero;
        }
        return TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(0, (int)milliseconds + 1));
    }
}
