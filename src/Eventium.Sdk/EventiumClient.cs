// The HTTP client: one request, its retries, and the response.
//
// Copyright 2026 Titan Virtual Corp.
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Eventium;

/// <summary>How a credential is presented.</summary>
public enum CredentialKind
{
    /// <summary>No credential is configured.</summary>
    None,

    /// <summary>A developer key, sent as <c>X-Api-Key</c>.</summary>
    ApiKey,

    /// <summary>A token, sent as <c>Authorization: Bearer</c>.</summary>
    BearerToken,
}

/// <summary>Client configuration. Validated by <see cref="EventiumClient"/>.</summary>
public sealed class EventiumOptions
{
    /// <summary>The public gateway.</summary>
    public const string DefaultBaseUrl = "https://api.eventium.ai";

    /// <summary>
    /// Gateway base URL. A plaintext <c>http://</c> URL is refused while a
    /// credential is set, unless the host is loopback.
    /// </summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;

    /// <summary>A developer API key. Mutually exclusive with <see cref="BearerToken"/>.</summary>
    public string? ApiKey { get; set; }

    /// <summary>A bearer token. Mutually exclusive with <see cref="ApiKey"/>.</summary>
    public string? BearerToken { get; set; }

    /// <summary>How long to wait for a connection.</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a non-streaming request may take in total.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a streamed turn may take. Separate because a streamed turn
    /// is legitimately long while a connect that takes as long is broken.
    /// </summary>
    public TimeSpan StreamTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How many times a failed request may be sent again.</summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>The first backoff window, doubled each attempt.</summary>
    public TimeSpan InitialBackoff { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The ceiling the doubling is capped at.</summary>
    public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>Cap on a server-supplied <c>Retry-After</c>.</summary>
    public TimeSpan MaxRetryAfter { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Off by default. A redirect can move a request to another host, and
    /// the credential goes with it.
    /// </summary>
    public bool FollowRedirects { get; set; }

    /// <summary>Overrides the <c>User-Agent</c>.</summary>
    public string? UserAgent { get; set; }

    /// <summary>
    /// Headers sent with every request. <c>Authorization</c> and
    /// <c>X-Api-Key</c> are refused: a credential supplied this way would
    /// bypass the plaintext and mutual-exclusion checks.
    /// </summary>
    public IDictionary<string, string> DefaultHeaders { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Receives one redacted line per request.</summary>
    public Action<string>? Logger { get; set; }

    /// <summary>
    /// Reads <c>EVENTIUM_API_KEY</c>, <c>EVENTIUM_BEARER_TOKEN</c> and
    /// <c>EVENTIUM_BASE_URL</c>. Properties set afterwards win.
    /// </summary>
    public EventiumOptions FromEnvironment()
    {
        var key = Environment.GetEnvironmentVariable("EVENTIUM_API_KEY");
        if (!string.IsNullOrEmpty(key) && string.IsNullOrEmpty(ApiKey))
        {
            ApiKey = key;
        }
        var token = Environment.GetEnvironmentVariable("EVENTIUM_BEARER_TOKEN");
        if (!string.IsNullOrEmpty(token) && string.IsNullOrEmpty(BearerToken))
        {
            BearerToken = token;
        }
        var baseUrl = Environment.GetEnvironmentVariable("EVENTIUM_BASE_URL");
        if (!string.IsNullOrEmpty(baseUrl))
        {
            BaseUrl = baseUrl;
        }
        return this;
    }
}

/// <summary>A request under construction.</summary>
public sealed class ApiRequest
{
    /// <summary>Describes a request against an absolute gateway path.</summary>
    public ApiRequest(HttpMethod method, string path)
    {
        Method = method;
        Path = path;
    }

    /// <summary>The HTTP method.</summary>
    public HttpMethod Method { get; }

    /// <summary>The absolute gateway path.</summary>
    public string Path { get; }

    /// <summary>Query parameters, percent-encoded when sent.</summary>
    public IDictionary<string, string> Query { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The JSON request body, if any.</summary>
    public object? Body { get; set; }

    /// <summary>
    /// Sent as <c>Idempotency-Key</c>, and it unlocks retrying a write.
    /// Without one, a non-idempotent request is not replayed on a transient
    /// failure unless the server itself said it was safe.
    /// </summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>Sent as <c>X-Request-ID</c>.</summary>
    public string? RequestId { get; set; }

    /// <summary>What the caller accepts. Defaults to JSON.</summary>
    public string Accept { get; set; } = "application/json";

    /// <summary>Adds a query parameter when the value is non-empty.</summary>
    public ApiRequest WithQuery(string name, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            Query[name] = value;
        }
        return this;
    }

    /// <summary>Sets the JSON request body.</summary>
    public ApiRequest WithBody(object? body)
    {
        Body = body;
        return this;
    }

    /// <summary>Opts a write into being retried.</summary>
    public ApiRequest WithIdempotencyKey(string key)
    {
        IdempotencyKey = key;
        return this;
    }
}

/// <summary>An Eventium API client. Safe for concurrent use.</summary>
public sealed partial class EventiumClient : IDisposable
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly EventiumOptions _options;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly string _baseUrl;

    /// <summary>This assembly's version.</summary>
    public const string Version = "0.1.0";

    /// <summary>Builds a client.</summary>
    /// <param name="options">Configuration. Validated here.</param>
    /// <param name="httpClient">
    /// An existing client, for callers with their own transport, proxy or
    /// instrumentation. Its redirect handling is not used: this SDK decides
    /// redirects itself so that refusing one is a typed exception naming the
    /// destination rather than a generic transport failure.
    /// </param>
    /// <exception cref="EventiumConfigurationException">
    /// If a credential would travel over plaintext to a non-loopback host,
    /// if two credentials are set, if the base URL carries userinfo, or if a
    /// credential header was supplied through
    /// <see cref="EventiumOptions.DefaultHeaders"/>.
    /// </exception>
    public EventiumClient(EventiumOptions? options = null, HttpClient? httpClient = null)
    {
        _options = options ?? new EventiumOptions();
        _baseUrl = Validate(_options);

        if (httpClient is null)
        {
            HttpClientHandler? handler = new HttpClientHandler
            {
                // Redirects are decided by this SDK, so that refusing one is
                // a typed exception naming the destination rather than a
                // generic transport failure.
                AllowAutoRedirect = false,

                // On by default here, and not by default in .NET. This
                // client sends a bearer credential to a TLS endpoint; a
                // revoked server certificate is exactly the case where
                // sending it anyway is the wrong answer. CA5399 found this,
                // and it is the kind of default that nobody notices is off.
                CheckCertificateRevocationList = true,
            };
            try
            {
                // disposeHandler: true -- otherwise the handler outlives
                // the HttpClient and its connection pool is never released.
                // The single-argument constructor does NOT take ownership.
                _http = new HttpClient(handler, disposeHandler: true)
                {
                    Timeout = _options.RequestTimeout,
                };
                // Ownership has moved to the HttpClient.
                handler = null;
            }
            finally
            {
                // Only reached if the constructor above threw, in which
                // case nothing owns the handler and it would leak.
                handler?.Dispose();
            }
            _ownsHttpClient = true;
        }
        else
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
    }

    private static string Validate(EventiumOptions options)
    {
        var baseUrl = (options.BaseUrl ?? string.Empty).TrimEnd('/');
        if (!baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new EventiumConfigurationException(
                $"The base URL must be http:// or https://, got '{baseUrl}'.");
        }
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
        {
            throw new EventiumConfigurationException($"The base URL is not a URL: '{baseUrl}'.");
        }
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            // userinfo in the authority is a credential in a URL, which ends
            // up in logs, proxies and Referer headers.
            throw new EventiumConfigurationException(
                "The base URL must not carry credentials in the URL.");
        }

        var hasKey = !string.IsNullOrEmpty(options.ApiKey);
        var hasToken = !string.IsNullOrEmpty(options.BearerToken);
        if (hasKey && hasToken)
        {
            throw new EventiumConfigurationException(
                "Set an API key or a bearer token, not both: the gateway applies one, " +
                "and silently ignoring the other is worse than refusing.");
        }
        if (options.ApiKey is { } key && key.Length > 0 && key.Trim().Length == 0)
        {
            throw new EventiumConfigurationException("The API key is blank.");
        }
        if (options.BearerToken is { } token && token.Length > 0 && token.Trim().Length == 0)
        {
            throw new EventiumConfigurationException("The bearer token is blank.");
        }

        if ((hasKey || hasToken) &&
            uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            !IsLoopback(uri.Host))
        {
            throw new EventiumConfigurationException(
                $"Refusing to send a credential over plaintext to {baseUrl}. " +
                "Use https://, or a loopback host for local testing.");
        }

        foreach (var name in options.DefaultHeaders.Keys)
        {
            if (Redaction.IsManagedCredentialHeader(name))
            {
                throw new EventiumConfigurationException(
                    $"'{name}' cannot be set through DefaultHeaders: a credential supplied " +
                    "this way bypasses the plaintext and mutual-exclusion checks. Use " +
                    "ApiKey or BearerToken.");
            }
        }

        return baseUrl;
    }

    /// <summary>
    /// Whether the host is one a plaintext credential may reach.
    /// </summary>
    /// <remarks>
    /// Exact matches only: <c>127.evil.com</c> and
    /// <c>localhost.evil.com</c> are not loopback, and a prefix test would
    /// say they were.
    /// </remarks>
    internal static bool IsLoopback(string host)
    {
        host = host.Trim('[', ']');
        if (host is "localhost" or "::1" or "0.0.0.0")
        {
            return true;
        }
        if (!host.StartsWith("127.", StringComparison.Ordinal))
        {
            return false;
        }
        var parts = host.Split('.');
        return parts.Length == 4 &&
               parts.All(part => part.Length > 0 && part.All(char.IsAsciiDigit));
    }

    /// <summary>The resolved gateway base URL.</summary>
    public string BaseUrl => _baseUrl;

    /// <summary>
    /// Whether a credential is <em>configured</em> -- not whether it is
    /// accepted. Only a request establishes that; see
    /// <c>Me.VerifyCredentialAsync</c>.
    /// </summary>
    public bool IsAuthenticated => CredentialKindOf() != CredentialKind.None;

    /// <summary>The contract version this build implements.</summary>
    public string ContractVersion => Contract.Version;

    internal CredentialKind CredentialKindOf()
    {
        if (!string.IsNullOrEmpty(_options.ApiKey))
        {
            return CredentialKind.ApiKey;
        }
        if (!string.IsNullOrEmpty(_options.BearerToken))
        {
            return CredentialKind.BearerToken;
        }
        return CredentialKind.None;
    }

    private (string Name, string Value)? CredentialHeader() => CredentialKindOf() switch
    {
        CredentialKind.ApiKey => ("X-Api-Key", _options.ApiKey!),
        CredentialKind.BearerToken => ("Authorization", "Bearer " + _options.BearerToken!),
        _ => null,
    };

    /// <summary>
    /// Keeps the credential out of ordinary formatting.
    /// </summary>
    /// <remarks>
    /// Without this, anything that interpolates a client into a string gets
    /// the default <c>ToString</c>, and a future record-like refactor would
    /// start printing fields. Overriding it now costs nothing and closes the
    /// door.
    /// </remarks>
    public override string ToString()
    {
        var credential = CredentialHeader() is { } header
            ? $"{header.Name}:{Redaction.Mask(header.Value)}"
            : "none";
        return $"EventiumClient {{ BaseUrl = {_baseUrl}, Credential = {credential}, " +
               $"Contract = {Contract.Version} }}";
    }

    internal void Log(string message) => _options.Logger?.Invoke(message);

    internal string UrlFor(ApiRequest request)
    {
        var url = _baseUrl + request.Path;
        if (request.Query.Count == 0)
        {
            return url;
        }
        var encoded = request.Query.Select(pair =>
            $"{ApiPaths.PercentEncode(pair.Key)}={ApiPaths.PercentEncode(pair.Value)}");
        return url + "?" + string.Join("&", encoded);
    }

    internal HttpRequestMessage BuildMessage(ApiRequest request)
    {
        var message = new HttpRequestMessage(request.Method, UrlFor(request));
        message.Headers.Accept.Clear();
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(request.Accept));
        message.Headers.UserAgent.ParseAdd(_options.UserAgent ?? $"eventium-dotnet/{Version}");

        foreach (var (name, value) in _options.DefaultHeaders)
        {
            message.Headers.TryAddWithoutValidation(name, value);
        }
        if (CredentialHeader() is { } credential)
        {
            message.Headers.TryAddWithoutValidation(credential.Name, credential.Value);
        }
        if (!string.IsNullOrEmpty(request.IdempotencyKey))
        {
            message.Headers.TryAddWithoutValidation("Idempotency-Key", request.IdempotencyKey);
        }
        if (!string.IsNullOrEmpty(request.RequestId))
        {
            message.Headers.TryAddWithoutValidation("X-Request-ID", request.RequestId);
        }
        if (request.Body is not null)
        {
            var json = JsonSerializer.Serialize(request.Body, SerializerOptions);
            message.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        return message;
    }

    /// <summary>Sends a request and parses the JSON response.</summary>
    public async Task<JsonElement> SendAsync(
        ApiRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        for (var attempt = 0; ; attempt++)
        {
            var credential = CredentialHeader() is { } header
                // The header NAME plus a mask. Never the value, and never
                // any other header's value.
                ? $"{header.Name}:{Redaction.Mask(header.Value)}"
                : "none";
            Log(string.Format(CultureInfo.InvariantCulture,
                "eventium request method={0} url={1} credential={2} attempt={3}",
                request.Method, UrlFor(request), credential, attempt));

            EventiumException failure;
            try
            {
                using var message = BuildMessage(request);
                using var response = await _http
                    .SendAsync(message, HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);
                return await ReadAsync(response, cancellationToken).ConfigureAwait(false);
            }
            catch (EventiumApiException exception)
            {
                failure = exception;
            }
            catch (HttpRequestException exception)
            {
                failure = new EventiumTransportException(
                    $"{request.Method} {request.Path} failed before a response arrived.",
                    exception);
            }
            catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                failure = new EventiumTransportException(
                    $"{request.Method} {request.Path} timed out.", exception);
            }

            if (!Retry.ShouldRetry(failure, request.Method, request.IdempotencyKey,
                                   attempt, _options.MaxRetries))
            {
                throw failure;
            }

            var stated = (failure as EventiumApiException)?.RetryAfter;
            var wait = Retry.Backoff(_options, attempt, stated);
            Log(string.Format(CultureInfo.InvariantCulture,
                "eventium retry attempt={0} in={1}ms reason={2}",
                attempt + 1, (int)wait.TotalMilliseconds, failure.Message));
            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<JsonElement> ReadAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;

        if (status is >= 300 and < 400)
        {
            var location = response.Headers.Location?.ToString() ?? string.Empty;
            if (!_options.FollowRedirects)
            {
                Log($"eventium refused a redirect to {location}");
                throw new EventiumRedirectException(location);
            }
            // Even when enabled, only same-origin: a redirect that changes
            // host would carry the credential somewhere the caller never
            // named.
            if (!location.StartsWith(_baseUrl, StringComparison.Ordinal))
            {
                Log($"eventium refused a cross-origin redirect to {location}");
                throw new EventiumRedirectException(location);
            }
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        JsonElement? parsed = null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                parsed = JsonDocument.Parse(text).RootElement.Clone();
            }
            catch (JsonException)
            {
                // A gateway error page is commonly not JSON. The status
                // still has to be reported.
                parsed = null;
            }
        }

        if (status is >= 200 and < 300)
        {
            return parsed ?? default;
        }

        var retryAfterHeader = response.Headers.TryGetValues("Retry-After", out var values)
            ? values.FirstOrDefault()
            : null;
        throw EventiumApiException.From(response, parsed, retryAfterHeader);
    }

    internal EventiumOptions Options => _options;

    internal HttpClient Http => _http;

    /// <summary>Releases the underlying client when this instance owns it.</summary>
    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _http.Dispose();
        }
    }
}
