using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace SjolystInnovation.AppKit.Mcp.Tests;

public class ClientMetadataTests
{
    private const string ClientId = "https://claude.ai/oauth/mcp-oauth-client-metadata";
    private const string Callback = "https://claude.ai/api/mcp/auth_callback";

    private static AppKitMcpOptions Options() => new()
    {
        AllowedClientHosts = { "claude.ai" },
        AllowedRedirectUris = { Callback },
    };

    private static string Doc(
        string clientId = ClientId,
        string? clientName = "Claude",
        params string[] redirects)
    {
        var uris = redirects.Length == 0 ? [Callback] : redirects;
        var name = clientName is null ? "" : $"\"client_name\": \"{clientName}\",";
        var list = string.Join(",", uris.Select(u => $"\"{u}\""));
        return $"{{\"client_id\": \"{clientId}\", {name} \"redirect_uris\": [{list}], \"token_endpoint_auth_method\": \"none\"}}";
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return respond(request, cancellationToken);
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public string? LastName { get; private set; }

        public HttpClient CreateClient(string name)
        {
            LastName = name;
            return new HttpClient(handler, disposeHandler: false);
        }
    }

    private static StubHandler Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new((_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        }));

    private static CimdClientResolver Resolver(
        HttpMessageHandler handler, AppKitMcpOptions? options = null, CimdCache? cache = null) =>
        new(new StubFactory(handler), cache ?? new CimdCache(TimeProvider.System),
            Microsoft.Extensions.Options.Options.Create(options ?? Options()),
            NullLogger<CimdClientResolver>.Instance);

    private static Task<McpClientResult> Resolve(HttpMessageHandler handler, string clientId = ClientId) =>
        Resolver(handler).ResolveAsync(clientId, CancellationToken.None);

    [Fact]
    public async Task Accepts_a_valid_document()
    {
        var handler = Json(Doc());
        var result = await Resolve(handler);

        Assert.Null(result.Error);
        Assert.NotNull(result.Client);
        Assert.Equal(ClientId, result.Client.ClientId);
        Assert.Equal("Claude", result.Client.ClientName);
        Assert.Equal([Callback], result.Client.RedirectUris);
    }

    [Fact]
    public async Task Fetches_with_the_named_client()
    {
        var factory = new StubFactory(Json(Doc()));
        var resolver = new CimdClientResolver(factory, new CimdCache(TimeProvider.System),
            Microsoft.Extensions.Options.Options.Create(Options()), NullLogger<CimdClientResolver>.Instance);

        await resolver.ResolveAsync(ClientId, CancellationToken.None);

        // The named client is the one AddAppKitMcpClientResolution gives the locked-down handler.
        Assert.Equal(CimdClientResolver.HttpClientName, factory.LastName);
    }

    [Fact]
    public async Task Returns_only_redirect_uris_on_the_allowlist()
    {
        var handler = Json(Doc(redirects: ["https://evil.example/cb", Callback, "https://claude.ai/other"]));
        var result = await Resolve(handler);

        Assert.NotNull(result.Client);
        Assert.Equal([Callback], result.Client.RedirectUris);
    }

    [Fact]
    public async Task Keeps_portless_loopback_redirects_on_the_allowlist()
    {
        var options = Options();
        options.AllowedRedirectUris.Add("http://localhost/callback");
        options.AllowedRedirectUris.Add("http://127.0.0.1/callback");
        var handler = Json(Doc(redirects: ["http://localhost/callback", "http://127.0.0.1/callback"]));

        var result = await Resolver(handler, options).ResolveAsync(ClientId, CancellationToken.None);

        Assert.NotNull(result.Client);
        Assert.Equal(["http://localhost/callback", "http://127.0.0.1/callback"], result.Client.RedirectUris);
    }

    [Fact]
    public async Task A_loopback_redirect_with_a_port_matches_a_portless_allowlist_entry()
    {
        var options = Options();
        options.AllowedRedirectUris.Add("http://localhost/callback");
        var handler = Json(Doc(redirects:
        [
            "http://localhost:8080/callback",
            "http://localhost:8080/other",
            "http://127.0.0.1:8080/callback",
            "https://localhost:8080/callback",
        ]));

        var result = await Resolver(handler, options).ResolveAsync(ClientId, CancellationToken.None);

        Assert.NotNull(result.Client);
        Assert.Equal(["http://localhost:8080/callback"], result.Client.RedirectUris);
    }

    [Fact]
    public async Task An_https_redirect_with_another_port_is_not_on_the_allowlist()
    {
        var handler = Json(Doc(redirects: ["https://claude.ai:8443/api/mcp/auth_callback"]));
        var result = await Resolve(handler);

        Assert.Null(result.Client);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task A_redirect_uri_with_a_fragment_is_not_allowed()
    {
        var options = Options();
        options.AllowedRedirectUris.Add(Callback + "#x");
        var handler = Json(Doc(redirects: [Callback + "#x"]));

        var result = await Resolver(handler, options).ResolveAsync(ClientId, CancellationToken.None);

        Assert.Null(result.Client);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task A_missing_client_name_falls_back_to_the_host()
    {
        var result = await Resolve(Json(Doc(clientName: null)));

        Assert.NotNull(result.Client);
        Assert.Equal("claude.ai", result.Client.ClientName);
    }

    [Fact]
    public async Task Host_matching_is_case_insensitive()
    {
        var id = "https://CLAUDE.ai/oauth/mcp-oauth-client-metadata";
        var result = await Resolve(Json(Doc(clientId: id)), id);

        Assert.NotNull(result.Client);
    }

    [Theory]
    [InlineData("https://evil.example/oauth/client")]
    [InlineData("https://claude.ai.evil.example/oauth/client")]
    [InlineData("https://evil.claude.ai/oauth/client")]
    [InlineData("https://evilclaude.ai/oauth/client")]
    [InlineData("http://claude.ai/oauth/client")]
    [InlineData("ftp://claude.ai/oauth/client")]
    [InlineData("https://claude.ai:8443/oauth/client")]
    [InlineData("https://claude.ai:80/oauth/client")]
    [InlineData("https://user:pass@claude.ai/oauth/client")]
    [InlineData("https://user@claude.ai/oauth/client")]
    [InlineData("https://claude.ai/oauth/client#frag")]
    [InlineData("https://claude.ai/oauth/client#")]
    [InlineData("https://claude.ai/")]
    [InlineData("https://claude.ai")]
    [InlineData("https://claude.ai/oauth/../client")]
    [InlineData("https://claude.ai/oauth/./client")]
    [InlineData("/oauth/client")]
    [InlineData("claude.ai/oauth/client")]
    [InlineData("not a url")]
    [InlineData("")]
    public async Task Refuses_a_client_id_that_is_not_an_allowed_https_url(string clientId)
    {
        var handler = Json(Doc(clientId: clientId));
        var result = await Resolve(handler, clientId);

        Assert.Null(result.Client);
        Assert.NotNull(result.Error);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Refuses_any_client_when_the_host_allowlist_is_empty()
    {
        var handler = Json(Doc());
        var result = await Resolver(handler, new AppKitMcpOptions { AllowedRedirectUris = { Callback } })
            .ResolveAsync(ClientId, CancellationToken.None);

        Assert.Null(result.Client);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("https://claude.ai/oauth/other")]
    [InlineData("https://claude.ai/oauth/mcp-oauth-client-metadata/")]
    [InlineData("https://CLAUDE.ai/oauth/mcp-oauth-client-metadata")]
    public async Task Refuses_a_document_whose_client_id_differs_from_the_url(string documentId)
    {
        var result = await Resolve(Json(Doc(clientId: documentId)));

        Assert.Null(result.Client);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task Refuses_a_document_with_no_redirect_on_the_allowlist()
    {
        var result = await Resolve(Json(Doc(redirects: ["https://evil.example/cb"])));

        Assert.Null(result.Client);
        Assert.NotNull(result.Error);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("{")]
    [InlineData("{\"client_id\": \"https://claude.ai/oauth/mcp-oauth-client-metadata\"}")]
    [InlineData("{\"client_id\": \"https://claude.ai/oauth/mcp-oauth-client-metadata\", \"redirect_uris\": \"https://claude.ai/api/mcp/auth_callback\"}")]
    [InlineData("{\"client_id\": 5, \"redirect_uris\": [\"https://claude.ai/api/mcp/auth_callback\"]}")]
    [InlineData("{\"redirect_uris\": [\"https://claude.ai/api/mcp/auth_callback\"]}")]
    public async Task Refuses_a_malformed_document(string body)
    {
        var result = await Resolve(Json(body));

        Assert.Null(result.Client);
        Assert.NotNull(result.Error);
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Refuses_a_response_that_is_not_200(HttpStatusCode status)
    {
        var handler = new StubHandler((_, _) =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(Doc()) };
            response.Headers.Location = new Uri("https://claude.ai/elsewhere");
            return Task.FromResult(response);
        });

        var result = await Resolve(handler);

        Assert.Null(result.Client);
        Assert.NotNull(result.Error);
        Assert.False(result.Unavailable);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task A_server_error_or_busy_answer_is_unavailable_not_refused(HttpStatusCode status)
    {
        var result = await Resolve(Json(Doc(), status));

        Assert.Null(result.Client);
        Assert.True(result.Unavailable);
    }

    [Fact]
    public async Task A_network_error_is_unavailable()
    {
        var result = await Resolve(new StubHandler((_, _) => throw new HttpRequestException("down")));

        Assert.Null(result.Client);
        Assert.True(result.Unavailable);
    }

    [Fact]
    public async Task A_timeout_is_unavailable()
    {
        var handler = new StubHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var resolver = Resolver(handler);
        resolver.Timeout = TimeSpan.FromMilliseconds(50);

        var result = await resolver.ResolveAsync(ClientId, CancellationToken.None);

        Assert.True(result.Unavailable);
    }

    [Fact]
    public async Task A_client_id_on_a_host_that_is_not_allowed_is_refused_even_when_the_fetch_would_fail()
    {
        var handler = new StubHandler((_, _) => throw new HttpRequestException("down"));

        var result = await Resolve(handler, "https://evil.example/client");

        Assert.False(result.Unavailable);
        Assert.Null(result.Client);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Refuses_a_body_over_5_KB()
    {
        var padding = new string(' ', 5 * 1024);
        var result = await Resolve(Json(Doc() + padding));

        Assert.Null(result.Client);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task Refuses_a_body_over_5_KB_without_a_content_length()
    {
        var bytes = Encoding.UTF8.GetBytes(Doc() + new string(' ', 5 * 1024));
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new UnknownLengthStream(bytes)),
        }));

        var result = await Resolve(handler);

        Assert.Null(result.Client);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task Accepts_a_body_of_exactly_5_KB()
    {
        var doc = Doc();
        var result = await Resolve(Json(doc + new string(' ', 5 * 1024 - Encoding.UTF8.GetByteCount(doc))));

        Assert.NotNull(result.Client);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_swallowed()
    {
        var handler = new StubHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Resolver(handler).ResolveAsync(ClientId, cts.Token));
    }

    [Fact]
    public async Task A_second_resolve_hits_the_cache()
    {
        var handler = Json(Doc());
        var resolver = Resolver(handler);

        var first = await resolver.ResolveAsync(ClientId, CancellationToken.None);
        var second = await resolver.ResolveAsync(ClientId, CancellationToken.None);

        Assert.NotNull(first.Client);
        Assert.Equal(first.Client, second.Client);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task A_refused_fetch_is_cached()
    {
        var handler = Json(Doc(), HttpStatusCode.NotFound);
        var resolver = Resolver(handler);

        var first = await resolver.ResolveAsync(ClientId, CancellationToken.None);
        var second = await resolver.ResolveAsync(ClientId, CancellationToken.None);

        Assert.NotNull(first.Error);
        Assert.Equal(first, second);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task An_unavailable_fetch_is_cached()
    {
        var handler = Json(Doc(), HttpStatusCode.ServiceUnavailable);
        var resolver = Resolver(handler);

        var first = await resolver.ResolveAsync(ClientId, CancellationToken.None);
        var second = await resolver.ResolveAsync(ClientId, CancellationToken.None);

        Assert.True(first.Unavailable);
        Assert.Equal(first, second);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public Task A_valid_client_is_cached_for_its_lifetime() =>
        AssertCachedFor(HttpStatusCode.OK, CimdClientResolver.CacheDuration);

    [Fact]
    public Task A_refusal_is_cached_for_its_lifetime() =>
        AssertCachedFor(HttpStatusCode.NotFound, CimdClientResolver.FailureCacheDuration);

    [Fact]
    public Task An_unavailable_result_is_cached_for_its_lifetime() =>
        AssertCachedFor(HttpStatusCode.ServiceUnavailable, CimdClientResolver.UnavailableCacheDuration);

    private static async Task AssertCachedFor(HttpStatusCode status, TimeSpan lifetime)
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var cache = new CimdCache(time);
        var handler = Json(Doc(), status);
        var resolver = Resolver(handler, cache: cache);

        await resolver.ResolveAsync(ClientId, CancellationToken.None);
        time.Advance(lifetime - TimeSpan.FromSeconds(1));
        await resolver.ResolveAsync(ClientId, CancellationToken.None);
        Assert.Equal(1, handler.Calls);

        time.Advance(TimeSpan.FromSeconds(1));
        await resolver.ResolveAsync(ClientId, CancellationToken.None);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task The_cache_stays_bounded_under_many_failing_client_ids()
    {
        using var cache = new CimdCache(TimeProvider.System, sizeLimit: 10);
        var handler = new StubHandler((r, _) => Task.FromResult(
            r.RequestUri == new Uri(ClientId)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Doc()) }
                : new HttpResponseMessage(HttpStatusCode.NotFound)));
        var resolver = Resolver(handler, cache: cache);

        for (var i = 0; i < 50; i++)
        {
            var failed = await resolver.ResolveAsync($"https://claude.ai/probe/{i}", CancellationToken.None);
            Assert.NotNull(failed.Error);
            Assert.True(cache.Cache.Count <= 10, $"Cache grew to {cache.Cache.Count} entries.");
        }

        // Compaction runs in the background, so retry until the valid client is served from the cache.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        bool isCached;
        do
        {
            var result = await resolver.ResolveAsync(ClientId, CancellationToken.None);
            Assert.NotNull(result.Client);
            isCached = cache.Cache.TryGetValue("AppKitMcp.Cimd:" + ClientId, out _);
            if (!isCached)
            {
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
        }
        while (!isCached && DateTime.UtcNow < deadline);

        Assert.True(isCached, "The valid client was never cached.");

        var fetchesSoFar = handler.Calls;
        var cached = await resolver.ResolveAsync(ClientId, CancellationToken.None);
        Assert.NotNull(cached.Client);
        Assert.Equal(fetchesSoFar, handler.Calls);
        Assert.True(cache.Cache.Count <= 10);
    }

    [Fact]
    public async Task The_host_memory_cache_is_not_used()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.Configure<AppKitMcpOptions>(o =>
        {
            o.AllowedClientHosts.Add("claude.ai");
            o.AllowedRedirectUris.Add(Callback);
        });
        services.AddAppKitMcpClientResolution();
        services.AddHttpClient(CimdClientResolver.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => Json(Doc()));
        await using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<IMcpClientResolver>()
            .ResolveAsync(ClientId, CancellationToken.None);

        Assert.NotNull(result.Client);
        var host = (MemoryCache)provider.GetRequiredService<IMemoryCache>();
        Assert.Equal(0, host.Count);
        Assert.Equal(1, provider.GetRequiredService<CimdCache>().Cache.Count);
    }

    [Fact]
    public async Task A_stream_that_fails_mid_body_is_a_refusal()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new FailingStream(Encoding.UTF8.GetBytes("{\"client_id\": "))),
        }));

        var result = await Resolve(handler);

        Assert.Null(result.Client);
        Assert.Equal("The client metadata document could not be loaded.", result.Error);
    }

    [Fact]
    public async Task Sends_a_get_to_the_client_id_url()
    {
        HttpRequestMessage? seen = null;
        var handler = new StubHandler((r, _) =>
        {
            seen = r;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Doc()) });
        });

        await Resolve(handler);

        Assert.NotNull(seen);
        Assert.Equal(HttpMethod.Get, seen.Method);
        Assert.Equal(new Uri(ClientId), seen.RequestUri);
    }

    // The real handler against a listener on loopback. The filter must refuse before any connection.
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("[::ffff:127.0.0.1]")]
    [InlineData("localhost")]
    public async Task The_real_handler_never_connects_to_loopback(string host)
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.IPv6Any, 0);
        listener.Server.DualMode = true;
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var clientId = $"https://{host}:{port}/client";
        var options = new AppKitMcpOptions
        {
            AllowedClientHosts = { new Uri(clientId).Host },
            AllowedRedirectUris = { Callback },
        };
        using var handler = CimdClientResolver.CreateHandler();
        var resolver = Resolver(handler, options);
        resolver.RequireDefaultPort = false;

        var result = await resolver.ResolveAsync(clientId, CancellationToken.None);

        Assert.Null(result.Client);
        Assert.NotNull(result.Error);
        Assert.False(listener.Pending());
    }

    // The real handler against literal private addresses. The 2 s bound is a weak signal on a LAN where
    // the address answers quickly. The unit tests on IsPublicAddress and the connect callback carry the proof.
    [Theory]
    [InlineData("127.8.9.10")]
    [InlineData("10.0.0.1")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")]
    [InlineData("[fc00::1]")]
    [InlineData("[fd12:3456::1]")]
    public async Task The_real_handler_refuses_a_private_address(string host)
    {
        var clientId = $"https://{host}/client";
        var options = new AppKitMcpOptions
        {
            AllowedClientHosts = { new Uri(clientId).Host },
            AllowedRedirectUris = { Callback },
        };
        using var handler = CimdClientResolver.CreateHandler();
        var resolver = Resolver(handler, options);
        resolver.Timeout = TimeSpan.FromSeconds(30);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = await resolver.ResolveAsync(clientId, CancellationToken.None);

        Assert.Null(result.Client);
        Assert.Equal("The client metadata document could not be loaded.", result.Error);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), "Refused without trying to connect.");
    }

    [Fact]
    public void The_real_handler_is_locked_down()
    {
        using var handler = CimdClientResolver.CreateHandler();

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.False(handler.UseCookies);
        Assert.Equal(DecompressionMethods.None, handler.AutomaticDecompression);
        Assert.NotNull(handler.ConnectCallback);
    }

    // A local listener stands in for a private host. Without the locked-down handler the client would connect to it.
    [Fact]
    public async Task The_registered_named_client_never_connects_to_a_private_address()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAppKitMcpClientResolution();
        await using var provider = services.BuildServiceProvider();
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(CimdClientResolver.HttpClientName);

        var error = await Record.ExceptionAsync(
            () => client.GetAsync(new Uri($"http://127.0.0.1:{port}/client"), TestContext.Current.CancellationToken));

        var refused = Assert.IsType<HttpRequestException>(error);
        Assert.Contains("no public address", refused.Message, StringComparison.Ordinal);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task Registration_resolves_the_resolver_and_the_named_client()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<AppKitMcpOptions>(o => o.AllowedClientHosts.Add("claude.ai"));
        services.AddAppKitMcpClientResolution();
        await using var provider = services.BuildServiceProvider();

        Assert.IsType<CimdClientResolver>(provider.GetRequiredService<IMcpClientResolver>());
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(CimdClientResolver.HttpClientName);
        Assert.Equal(TimeSpan.FromSeconds(5), client.Timeout);
    }

    private sealed class FailingStream(byte[] head) : Stream
    {
        private bool _sent;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_sent)
            {
                throw new IOException("The connection was reset.");
            }

            _sent = true;
            var n = Math.Min(count, head.Length);
            Array.Copy(head, 0, buffer, offset, n);
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class UnknownLengthStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
    }
}
