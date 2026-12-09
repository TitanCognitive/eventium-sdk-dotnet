# Changelog

All notable changes to `Eventium.Sdk`.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/).

## [Unreleased]

Nothing yet.

## [0.1.0] - 2026-11-12

Initial release. **Published to NuGet as `Eventium.Sdk` 0.1.0** on 2026-12-09,
verified by a live registry probe.

### Added

- A client for every operation in the published Eventium developer
  contract, across twelve namespaces, with the contract pinned at
  `2026-08-11` and embedded as an assembly resource.
- **Zero runtime package references.** Transport is `System.Net.Http`,
  JSON is `System.Text.Json`.
- One exception hierarchy over the gateway's three wire dialects.
  `EventiumApiException` carries `Code`, `Retryable` and `RetryableStated`
  — the last of which records whether the *server* stated retryability or
  the SDK inferred it, because a 503 is returned both for a transient
  failure and for a permanently closed entitlement gate.
- NDJSON chat streaming as `IAsyncEnumerable<ChatEvent>`, with
  `Last-Event-ID` resumption, cancellation, out-of-order detection, and a
  truncated-stream exception: a 200 is not a completed turn.
- Bounded, full-jitter retries that refuse to replay a non-idempotent
  request without an idempotency key or an explicit server statement.
- `CancellationToken` on every call, and nullable reference types enabled
  throughout.

### Notes

- The contract-derived SDK-DEFECT-01 guard is present from the first
  commit, and the streaming payload is read from `data` — both of which
  earlier SDKs in this family got wrong.
