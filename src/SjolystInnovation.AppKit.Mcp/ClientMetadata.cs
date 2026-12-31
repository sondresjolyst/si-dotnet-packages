using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SjolystInnovation.AppKit.Mcp;

/// <summary>A client read from its metadata document. RedirectUris holds only allowlisted URIs.</summary>
internal sealed record McpClientDocument(string ClientId, string ClientName, IReadOnlyList<string> RedirectUris);

/// <summary>
/// Either a client or the reason it was not resolved. <see cref="Unavailable"/> is true when the document could
/// not be loaded for a passing reason (network, timeout, 5xx), as opposed to a refusal by policy. The resolver
/// only reports unavailable for a client_id that passed the local checks (https, allowlisted host, default port).
/// </summary>
internal sealed record McpClientResult(McpClientDocument? Client, string? Error, bool Unavailable = false)
{
    public static McpClientResult Ok(McpClientDocument client) => new(client, null);

    public static McpClientResult Fail(string error) => new(null, error);

    public static McpClientResult TemporarilyUnavailable(string error) => new(null, error, Unavailable: true);
}

/// <summary>Turns a client_id into a trusted client.</summary>
internal interface IMcpClientResolver
{
    Task<McpClientResult> ResolveAsync(string clientId, CancellationToken ct);
}

/// <summary>
/// Resolves a client from its Client ID Metadata Document. The client_id must be an https URL on an
/// allowlisted host, and the document must name the same client_id and at least one allowlisted redirect URI.
/// A loopback http redirect URI in the document is allowlisted when it matches an entry except for the port.
/// </summary>
internal sealed partial class CimdClientResolver(
    IHttpClientFactory httpClientFactory,
    CimdCache cimdCache,
    IOptions<AppKitMcpOptions> options,
    ILogger<CimdClientResolver> logger) : IMcpClientResolver
{
    public const string HttpClientName = "AppKitMcp.Cimd";
    public const int MaxBodyBytes = 5 * 1024;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan FailureCacheDuration = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan UnavailableCacheDuration = TimeSpan.FromSeconds(10);
    private const int MaxClientNameLength = 100;
    private const string CacheKeyPrefix = "AppKitMcp.Cimd:";

    /// <summary>Covers the whole fetch, including the body.</summary>
    public TimeSpan Timeout { get; set; } = DefaultTimeout;

    /// <summary>Refuses a client_id with an explicit non-default port. Tests turn it off to reach a local listener.</summary>
    internal bool RequireDefaultPort { get; set; } = true;

    public async Task<McpClientResult> ResolveAsync(string clientId, CancellationToken ct)
    {
        var settings = options.Value;
        if (!TryParseClientId(clientId, settings, RequireDefaultPort, out var url))
        {
            return McpClientResult.Fail("The client_id is not an allowed client metadata URL.");
        }

        if (cimdCache.Cache.TryGetValue(CacheKeyPrefix + clientId, out McpClientResult? cached) && cached is not null)
        {
            return cached;
        }

        McpClientResult result;
        try
        {
            result = await FetchAsync(clientId, url, settings, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            result = McpClientResult.TemporarilyUnavailable("The client metadata document took too long to load.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            LogFetchFailed(logger, ex, url.Host);
            result = McpClientResult.TemporarilyUnavailable("The client metadata document could not be loaded.");
        }

        if (result.Client is null)
        {
            LogRefused(logger, url.Host, result.Error);
        }

        cimdCache.Cache.Set(CacheKeyPrefix + clientId, result, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = result.Client is not null ? CacheDuration
                : result.Unavailable ? UnavailableCacheDuration
                : FailureCacheDuration,
            Size = 1,
        });
        return result;
    }

    /// <summary>The primary handler for the named client: public addresses only, no redirects, no proxy.</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        MaxResponseHeadersLength = 16,
        ConnectTimeout = DefaultTimeout,
        ConnectCallback = AppKitSafeHttp.CreateConnectCallback(),
    };

    private async Task<McpClientResult> FetchAsync(
        string clientId, Uri url, AppKitMcpOptions settings, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);

        var http = httpClientFactory.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/json");

        using var response = await http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);

        if (response.StatusCode != HttpStatusCode.OK)
        {
            var message = $"The client metadata URL answered {(int)response.StatusCode}.";
            return (int)response.StatusCode >= 500
                || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                ? McpClientResult.TemporarilyUnavailable(message)
                : McpClientResult.Fail(message);
        }

        if (response.Content.Headers.ContentLength > MaxBodyBytes)
        {
            return McpClientResult.Fail("The client metadata document is too large.");
        }

        var body = await ReadCappedAsync(response.Content, timeout.Token).ConfigureAwait(false);
        if (body is null)
        {
            return McpClientResult.Fail("The client metadata document is too large.");
        }

        return Parse(body, clientId, url, settings);
    }

    private static async Task<byte[]?> ReadCappedAsync(HttpContent content, CancellationToken ct)
    {
        var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var buffer = new byte[MaxBodyBytes + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            return total > MaxBodyBytes ? null : buffer[..total];
        }
    }

    private static McpClientResult Parse(byte[] body, string clientId, Uri url, AppKitMcpOptions settings)
    {
        JsonDocument json;
        try
        {
            json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (JsonException)
        {
            return McpClientResult.Fail("The client metadata document is not valid JSON.");
        }

        using (json)
        {
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return McpClientResult.Fail("The client metadata document is not a JSON object.");
            }

            if (!root.TryGetProperty("client_id", out var idElement)
                || idElement.ValueKind != JsonValueKind.String
                || !string.Equals(idElement.GetString(), clientId, StringComparison.Ordinal))
            {
                return McpClientResult.Fail("The client metadata document names a different client_id.");
            }

            if (!root.TryGetProperty("redirect_uris", out var urisElement)
                || urisElement.ValueKind != JsonValueKind.Array)
            {
                return McpClientResult.Fail("The client metadata document has no redirect_uris.");
            }

            var redirectUris = urisElement.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .Where(uri => !uri.Contains('#', StringComparison.Ordinal)
                    && McpRedirectUris.MatchesAny(uri, settings.AllowedRedirectUris))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            if (redirectUris.Length == 0)
            {
                return McpClientResult.Fail("The client metadata document has no allowed redirect URI.");
            }

            var name = root.TryGetProperty("client_name", out var nameElement)
                && nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString()!.Trim()
                : "";
            if (name.Length == 0)
            {
                name = url.Host;
            }
            else if (name.Length > MaxClientNameLength)
            {
                name = name[..MaxClientNameLength];
            }

            return McpClientResult.Ok(new McpClientDocument(clientId, name, redirectUris));
        }
    }

    private static bool TryParseClientId(string clientId, AppKitMcpOptions settings, bool requireDefaultPort, out Uri url)
    {
        url = null!;
        if (string.IsNullOrEmpty(clientId)
            || clientId.Contains('#', StringComparison.Ordinal)
            || !Uri.TryCreate(clientId, UriKind.Absolute, out var parsed)
            || parsed.Scheme != Uri.UriSchemeHttps
            || parsed.UserInfo.Length > 0
            || (requireDefaultPort && !parsed.IsDefaultPort)
            || clientId.Contains('@', StringComparison.Ordinal)
            || parsed.AbsolutePath is "" or "/"
            || HasDotSegment(clientId)
            || !settings.AllowedClientHosts.Contains(parsed.Host, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        url = parsed;
        return true;
    }

    private static bool HasDotSegment(string clientId)
    {
        var path = clientId.Split('?', 2)[0];
        return path.Split('/').Any(s =>
            s is "." or ".."
            || s.Equals("%2e", StringComparison.OrdinalIgnoreCase)
            || s.Equals("%2e%2e", StringComparison.OrdinalIgnoreCase)
            || s.Equals(".%2e", StringComparison.OrdinalIgnoreCase)
            || s.Equals("%2e.", StringComparison.OrdinalIgnoreCase));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Client metadata from {Host} could not be loaded")]
    private static partial void LogFetchFailed(ILogger logger, Exception exception, string host);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Client metadata from {Host} was refused: {Reason}")]
    private static partial void LogRefused(ILogger logger, string host, string? reason);
}

/// <summary>
/// The resolver's own bounded cache. Client ids are caller-chosen, so it is kept apart from the host's
/// shared <see cref="IMemoryCache"/> and capped by entry count. Every entry has a size of 1.
/// </summary>
internal sealed class CimdCache(TimeProvider time, int sizeLimit = CimdCache.DefaultSizeLimit) : IDisposable
{
    public const int DefaultSizeLimit = 1000;

    public MemoryCache Cache { get; } = new(new MemoryCacheOptions
    {
        SizeLimit = sizeLimit,
        CompactionPercentage = 0.25,
        Clock = new TimeProviderClock(time),
    });

    public void Dispose() => Cache.Dispose();

    // MemoryCacheOptions takes only an ISystemClock, not a TimeProvider.
    private sealed class TimeProviderClock(TimeProvider time) : ISystemClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }
}

internal static class ClientMetadataServiceCollectionExtensions
{
    /// <summary>Registers <see cref="IMcpClientResolver"/> and its locked-down named HttpClient.</summary>
    internal static IServiceCollection AddAppKitMcpClientResolution(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(sp => new CimdCache(sp.GetRequiredService<TimeProvider>()));
        services.AddOptions<AppKitMcpOptions>();
        services.AddHttpClient(CimdClientResolver.HttpClientName, c => c.Timeout = CimdClientResolver.DefaultTimeout)
            .ConfigurePrimaryHttpMessageHandler(CimdClientResolver.CreateHandler);
        services.TryAddSingleton<IMcpClientResolver, CimdClientResolver>();
        return services;
    }
}
