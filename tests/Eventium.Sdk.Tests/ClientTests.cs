// Transport and configuration behaviour, against a real loopback server.
//
// Copyright 2026 Titan Virtual Corp.
// SPDX-License-Identifier: Apache-2.0
//
// A real HttpListener on a real port, reached through the same HttpClient
// path used in production. A stubbed HttpMessageHandler would test the stub,
// and the header construction, retry rule and redirect refusal are all
// decided by what arrives on a socket.

using System.Net;
using System.Text;
using System.Text.Json;
using Eventium;
using Xunit;

namespace Eventium.Sdk.Tests;

/// <summary>A scripted HTTP server that records every request.</summary>
internal sealed class Gateway : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly List<Action<HttpListenerResponse>> _responses;
    private readonly Task _loop;
    private readonly List<Recorded> _requests = [];
    // object, not System.Threading.Lock: that type is .NET 9+, and this
    // package targets net8.0.
    private readonly object _gate = new();

    internal sealed record Recorded(string Method, string Target, NameValueCollectionView Headers, string Body);

    internal sealed class NameValueCollectionView(System.Collections.Specialized.NameValueCollection inner)
    {
        public string? Get(string name) => inner[name];
    }

    internal Gateway(params Action<HttpListenerResponse>[] responses)
    {
        _responses = [.. responses];
        var port = FreePort();
        BaseUrl = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        _loop = Task.Run(Serve);
    }

    internal string BaseUrl { get; }

    internal int Count
    {
        get { lock (_gate) { return _requests.Count; } }
    }

    internal Recorded Last
    {
        get { lock (_gate) { return _requests[^1]; } }
    }

    private static int FreePort()
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task Serve()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            string body;
            using (var reader = new StreamReader(context.Request.InputStream))
            {
                body = await reader.ReadToEndAsync().ConfigureAwait(false);
            }

            int index;
            lock (_gate)
            {
                index = _requests.Count;
                _requests.Add(new Recorded(
                    context.Request.HttpMethod,
                    context.Request.Url?.PathAndQuery ?? string.Empty,
                    new NameValueCollectionView(context.Request.Headers),
                    body));
            }

            try
            {
                if (index < _responses.Count)
                {
                    _responses[index](context.Response);
                }
                else
                {
                    context.Response.StatusCode = 500;
                }
                context.Response.Close();
            }
            catch (HttpListenerException)
            {
                // The client hung up; nothing useful to do.
            }
        }
    }

    internal static Action<HttpListenerResponse> Json(int status, string body)
        => response =>
        {
            response.StatusCode = status;
            response.ContentType = "application/json";
            var bytes = Encoding.UTF8.GetBytes(body);
            response.ContentLength64 = bytes.Length;
            response.OutputStream.Write(bytes, 0, bytes.Length);
        };

    internal static Action<HttpListenerResponse> Ndjson(params string[] lines)
        => response =>
        {
            response.StatusCode = 200;
            response.ContentType = "application/x-ndjson";
            var bytes = Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n");
            response.ContentLength64 = bytes.Length;
            response.OutputStream.Write(bytes, 0, bytes.Length);
        };

    internal static Action<HttpListenerResponse> Redirect(string location)
        => response =>
        {
            response.StatusCode = 302;
            response.Headers["Location"] = location;
        };

    public void Dispose()
    {
        _listener.Stop();
        _listener.Close();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // Shutdown races are expected and are not what this is testing.
        }
    }
}

public sealed class ClientTests
{
    private static EventiumClient ClientFor(Gateway gateway, int retries) =>
        new(new EventiumOptions
        {
            BaseUrl = gateway.BaseUrl,
            ApiKey = "evk_live_TOPSECRET",
            MaxRetries = retries,
            InitialBackoff = TimeSpan.FromMilliseconds(1),
            MaxBackoff = TimeSpan.FromMilliseconds(5),
        });

    [Fact]
    public async Task TheCredentialTravelsInAHeaderAndNotTheUrl()
    {
        using var gateway = new Gateway(Gateway.Json(200, """{"status":"ok"}"""));
        using var client = ClientFor(gateway, 0);

        var health = await client.Health.CheckAsync();

        Assert.True(Page.HealthIsOk(health));
        Assert.Equal("evk_live_TOPSECRET", gateway.Last.Headers.Get("X-Api-Key"));
        Assert.Equal("/api/health", gateway.Last.Target);
        Assert.Equal("GET", gateway.Last.Method);
        Assert.DoesNotContain("TOPSECRET", gateway.Last.Target, StringComparison.Ordinal);
        Assert.StartsWith("eventium-dotnet/", gateway.Last.Headers.Get("User-Agent")!,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheApiKeysCollectionIsReadFromTheWire()
    {
        // End to end over a socket, not against a hand-written fixture:
        // this is the exact response shape SDK-DEFECT-01 returned nothing
        // for.
        using var gateway = new Gateway(
            Gateway.Json(200, """{"keys":[{"id":"k1","name":"one"},{"id":"k2"}]}"""));
        using var client = ClientFor(gateway, 0);

        var keys = await client.ApiKeys.ListAsync();

        Assert.Equal(2, keys.Count);
        Assert.Equal("k1", JsonReader.String(keys[0], "id"));
    }

    [Fact]
    public async Task TheFlatCredentialDialectBecomesATypedError()
    {
        using var gateway = new Gateway(Gateway.Json(401, """{"error":"Invalid API key"}"""));
        using var client = ClientFor(gateway, 0);

        var exception = await Assert.ThrowsAsync<EventiumApiException>(
            () => client.ApiKeys.ListAsync());

        Assert.Equal(HttpStatusCode.Unauthorized, exception.StatusCode);
        Assert.Contains("Invalid API key", exception.Message, StringComparison.Ordinal);
        Assert.False(exception.Retryable);
    }

    [Fact]
    public async Task AnUnstated503IsRetryableButNotStated()
    {
        using var gateway = new Gateway(Gateway.Json(503, "{}"));
        using var client = ClientFor(gateway, 0);

        var exception = await Assert.ThrowsAsync<EventiumApiException>(
            () => client.Me.ScopesAsync());

        Assert.True(exception.Retryable);
        Assert.False(exception.RetryableStated,
            "A 503 from a fail-closed gate is permanent; only the server knows which it is.");
    }

    [Fact]
    public async Task AGetIsRetriedAndAPostWithoutAKeyIsNot()
    {
        using (var gateway = new Gateway(
            Gateway.Json(503, "{}"), Gateway.Json(503, "{}"), Gateway.Json(200, """{"items":[]}""")))
        using (var client = ClientFor(gateway, 3))
        {
            await client.Me.ScopesAsync();
            Assert.Equal(3, gateway.Count);
        }

        using (var gateway = new Gateway(Gateway.Json(503, "{}"), Gateway.Json(503, "{}")))
        using (var client = ClientFor(gateway, 3))
        {
            await Assert.ThrowsAsync<EventiumApiException>(
                () => client.Webhooks.SendTestAsync("ping"));
            Assert.True(gateway.Count == 1,
                "A non-idempotent write must not be replayed on an inferred retryable.");
        }
    }

    [Fact]
    public async Task AStatedRetryableUnlocksAWrite()
    {
        using var gateway = new Gateway(
            Gateway.Json(503, """{"error":{"code":"X","retryable":true}}"""),
            Gateway.Json(200, "{}"));
        using var client = ClientFor(gateway, 3);

        await client.Webhooks.SendTestAsync("ping");
        Assert.Equal(2, gateway.Count);
    }

    [Fact]
    public async Task AThreadCreateMintsAClientThreadIdNotAHeader()
    {
        using var gateway = new Gateway(Gateway.Json(200, """{"id":"t1"}"""));
        using var client = ClientFor(gateway, 0);

        await client.Chat.CreateThreadAsync();

        // No Idempotency-Key: the idempotency is the gateway's, through
        // client_thread_id -> source_id, and every other SDK sends none. An
        // operation that retries in one language and not another is a
        // portability trap.
        Assert.Null(gateway.Last.Headers.Get("Idempotency-Key"));
        Assert.Contains("client_thread_id", gateway.Last.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANonUuidProjectIdIsRefusedAndTheErrorNamesTheField()
    {
        using var gateway = new Gateway(Gateway.Json(200, """{"id":"t1"}"""));
        using var client = ClientFor(gateway, 0);

        // A non-UUID projectId is refused before the request, and the message
        // names the field -- so a projectId refusal is tellable apart from a
        // workspaceId one. Two refusals differing only by field are what hide a
        // producer/consumer naming mismatch.
        var project = await Assert.ThrowsAsync<EventiumArgumentException>(
            () => client.Chat.CreateThreadAsync(projectId: "not-a-uuid"));
        Assert.Contains("projectId", project.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("workspaceId", project.Message, StringComparison.Ordinal);

        // The mirror, so the field-naming is proven in both directions.
        var workspace = await Assert.ThrowsAsync<EventiumArgumentException>(
            () => client.Chat.CreateThreadAsync(workspaceId: "not-a-uuid"));
        Assert.Contains("workspaceId", workspace.Message, StringComparison.Ordinal);

        // Positive: a valid UUID passes validation and reaches the gateway.
        // Without it, a validator that rejected everything would also pass.
        await client.Chat.CreateThreadAsync(projectId: "123e4567-e89b-12d3-a456-426614174000");
        Assert.Contains("project_id", gateway.Last.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACrossOriginRedirectIsRefused()
    {
        using var gateway = new Gateway(Gateway.Redirect("https://evil.example.com/collect"));
        using var client = ClientFor(gateway, 0);

        var exception = await Assert.ThrowsAsync<EventiumRedirectException>(
            () => client.Me.ScopesAsync());

        Assert.Contains("evil.example.com", exception.Location, StringComparison.Ordinal);
        Assert.Equal(1, gateway.Count);
    }

    /* ---------------------------------------------------- configuration */

    [Fact]
    public void ACredentialOverPlaintextIsRefused()
    {
        var exception = Assert.Throws<EventiumConfigurationException>(() =>
            new EventiumClient(new EventiumOptions
            {
                BaseUrl = "http://api.eventium.ai",
                ApiKey = "evk_x",
            }));
        Assert.Contains("plaintext", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://localhost:8000")]
    [InlineData("http://127.0.0.1:9")]
    [InlineData("http://127.3.2.1:9")]
    public void LoopbackIsExempt(string baseUrl)
    {
        using var client = new EventiumClient(new EventiumOptions
        {
            BaseUrl = baseUrl,
            ApiKey = "evk_x",
        });
        Assert.True(client.IsAuthenticated);
    }

    [Theory]
    [InlineData("http://127.evil.com")]
    [InlineData("http://localhost.evil.com")]
    [InlineData("http://127.0.0.1.evil.com")]
    [InlineData("http://10.0.0.1")]
    public void OnlyLoopbackIsExempt(string baseUrl)
    {
        Assert.Throws<EventiumConfigurationException>(() =>
            new EventiumClient(new EventiumOptions { BaseUrl = baseUrl, ApiKey = "evk_x" }));
    }

    [Fact]
    public void TwoCredentialsAreRefused()
    {
        var exception = Assert.Throws<EventiumConfigurationException>(() =>
            new EventiumClient(new EventiumOptions { ApiKey = "a", BearerToken = "b" }));
        Assert.Contains("not both", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("authorization")]
    [InlineData("X-Api-Key")]
    [InlineData("x-api-key")]
    public void ACredentialHeaderCannotBeSmuggledIn(string name)
    {
        var options = new EventiumOptions();
        options.DefaultHeaders[name] = "value";
        Assert.Throws<EventiumConfigurationException>(() => new EventiumClient(options));
    }

    [Theory]
    [InlineData("X-Tenant")]
    [InlineData("Cookie")]
    [InlineData("X-CSRF-Token")]
    public void EveryOtherHeaderIsTheCallersBusiness(string name)
    {
        // Refusing Cookie would be over-reach: a session cookie against a
        // development gateway is legitimate, and it is redacted either way.
        var options = new EventiumOptions();
        options.DefaultHeaders[name] = "value";
        using var client = new EventiumClient(options);
        Assert.False(client.IsAuthenticated);
    }

    [Fact]
    public void ACredentialInTheUrlIsRefused()
    {
        Assert.Throws<EventiumConfigurationException>(() =>
            new EventiumClient(new EventiumOptions
            {
                BaseUrl = "https://user:pass@api.eventium.ai",
            }));
    }

    /* --------------------------------------------------------- logging */

    [Fact]
    public async Task TheLoggerSeesTheRequestButNeverACredential()
    {
        var lines = new List<string>();
        using var gateway = new Gateway(Gateway.Json(200, """{"status":"ok"}"""));

        var options = new EventiumOptions
        {
            BaseUrl = gateway.BaseUrl,
            ApiKey = "evk_live_TOPSECRET123",
            Logger = line => { lock (lines) { lines.Add(line); } },
        };
        options.DefaultHeaders["X-Tenant"] = "not-a-secret-but-still-private";

        using var client = new EventiumClient(options);
        await client.Health.CheckAsync();

        string logged;
        lock (lines)
        {
            logged = string.Join("\n", lines);
        }

        Assert.NotEmpty(logged);
        Assert.DoesNotContain("TOPSECRET123", logged, StringComparison.Ordinal);
        // No header VALUE appears either, secret or not -- a stronger
        // property than redacting known-secret names.
        Assert.DoesNotContain("not-a-secret-but-still-private", logged, StringComparison.Ordinal);
        Assert.Contains("method=GET", logged, StringComparison.Ordinal);
        Assert.Contains("/api/health", logged, StringComparison.Ordinal);
        Assert.Contains("credential=X-Api-Key:", logged, StringComparison.Ordinal);
        Assert.Contains("redacted", logged, StringComparison.Ordinal);
    }

    [Fact]
    public void ToStringNeverPrintsACredential()
    {
        using var client = new EventiumClient(new EventiumOptions
        {
            ApiKey = "evk_live_TOPSECRET123",
        });
        var rendered = client.ToString();
        Assert.DoesNotContain("TOPSECRET123", rendered, StringComparison.Ordinal);
        Assert.Contains("redacted", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void MaskKeepsAPrefixAndTheLength()
    {
        Assert.Equal("evk_...[redacted, len=15]", Redaction.Mask("evk_live_abcdef"));
        Assert.Equal("[redacted, len=2]", Redaction.Mask("ab"));
        Assert.Equal("[empty]", Redaction.Mask(""));
        // A surrogate pair must not be sliced in half.
        Assert.Contains("redacted", Redaction.Mask("\U0001f511\U0001f511\U0001f511\U0001f511\U0001f511"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void NestedAndArrayedSecretsAreRedacted()
    {
        using var document = JsonDocument.Parse(
            """{"keys":[{"id":"k1","key":"evk_secret"}],"nested":{"token":"t","safe":"visible"}}""");
        var redacted = System.Text.Json.JsonSerializer.Serialize(
            Redaction.RedactObject(document.RootElement));
        Assert.DoesNotContain("evk_secret", redacted, StringComparison.Ordinal);
        Assert.Contains("visible", redacted, StringComparison.Ordinal);
    }

    /* ----------------------------------------------------------- paths */

    [Fact]
    public void ASlashInAnIdCannotAddAPathSegment()
    {
        var filled = ApiPaths.Fill("/api/api-keys/{key_id}", "key_id", "../admin");
        Assert.Equal("/api/api-keys/..%2Fadmin", filled);
        Assert.DoesNotContain("/admin", filled, StringComparison.Ordinal);
    }

    [Fact]
    public void BackoffIsBoundedAndActuallyJittered()
    {
        var options = new EventiumOptions
        {
            InitialBackoff = TimeSpan.FromMilliseconds(500),
            MaxBackoff = TimeSpan.FromSeconds(8),
            MaxRetryAfter = TimeSpan.FromSeconds(30),
        };
        var draws = new List<TimeSpan>();
        for (var attempt = 0; attempt < 6; attempt++)
        {
            for (var i = 0; i < 40; i++)
            {
                draws.Add(Retry.Backoff(options, attempt, null));
            }
        }
        // Assert the sample exists BEFORE asserting a property of every
        // member of it: a bounds check over an empty list verifies nothing
        // and reads as green.
        Assert.Equal(240, draws.Count);
        Assert.All(draws, draw => Assert.InRange(draw, TimeSpan.Zero, options.MaxBackoff));
        Assert.True(draws.Select(d => d.TotalMilliseconds).Distinct().Count() > 10,
            "Full jitter must spread.");
    }

    [Fact]
    public void RetryAfterIsHonouredButCapped()
    {
        var options = new EventiumOptions { MaxRetryAfter = TimeSpan.FromSeconds(30) };
        Assert.Equal(TimeSpan.FromSeconds(30),
            Retry.Backoff(options, 0, TimeSpan.FromHours(1)));
        Assert.Equal(TimeSpan.FromSeconds(2),
            Retry.Backoff(options, 0, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void TheTwelveNamespacesAreReachable()
    {
        using var client = new EventiumClient(new EventiumOptions { ApiKey = "evk_x" });
        object[] built =
        [
            client.Health, client.Platform, client.Me, client.ApiKeys,
            client.Webhooks, client.Chat, client.Mcp, client.Skills,
            client.Marketplace, client.Documents, client.Media, client.Workspaces,
        ];
        Assert.Equal(12, built.Length);
        Assert.All(built, Assert.NotNull);
        Assert.Equal("2026-08-11", client.ContractVersion);
    }

    [Theory]
    [InlineData("""{"status":"ok"}""", true)]
    [InlineData("""{"ok":true}""", true)]
    [InlineData("""{"status":"degraded"}""", false)]
    [InlineData("""{"ok":false}""", false)]
    [InlineData("{}", false)]
    public void HealthIsOkAcceptsBothDocumentedShapes(string body, bool expected)
    {
        using var document = JsonDocument.Parse(body);
        Assert.Equal(expected, Page.HealthIsOk(document.RootElement));
    }
}
