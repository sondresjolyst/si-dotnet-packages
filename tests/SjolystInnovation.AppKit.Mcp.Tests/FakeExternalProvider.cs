using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using SjolystInnovation.AppKit.Auth;

namespace SjolystInnovation.AppKit.Mcp.Tests;

/// <summary>
/// An external sign-in provider for the tests. It records each authorize URL it builds and each code exchange, signs
/// in <see cref="User"/> or answers <see cref="Refusal"/>, and counts the completions that run.
/// </summary>
internal sealed class FakeExternalProvider(string provider = "test", string displayName = "Test")
    : IAppKitExternalSignIn<McpTestUser>, IAppKitExternalAuthorizeUrl
{
    private int _completions;

    public string Provider => provider;

    public string DisplayName => displayName;

    public ConcurrentQueue<ExternalAuthorizeRequest> Started { get; } = new();

    public ConcurrentQueue<ExternalSignInRequest> Exchanges { get; } = new();

    public int Completions => _completions;

    /// <summary>The user a successful exchange signs in.</summary>
    public McpTestUser? User { get; set; }

    /// <summary>When set, every exchange is refused with this code and status.</summary>
    public (string Code, int Status)? Refusal { get; set; }

    public bool CompletionThrows { get; set; }

    /// <summary>When set, every completion runs it first, so a test can make the completion throw or wait.</summary>
    public Func<CancellationToken, Task>? CompletionRuns { get; set; }

    /// <summary>When set, every exchange throws, as a provider whose token request fails might.</summary>
    public bool SignInThrows { get; set; }

    /// <summary>When set, every exchange throws a timeout, as an HttpClient does, without the request being aborted.</summary>
    public bool SignInTimesOut { get; set; }

    public Uri AuthorizeEndpoint => new($"https://provider.example/{provider}/authorize");

    public Uri Build(ExternalAuthorizeRequest request)
    {
        Started.Enqueue(request);
        return new Uri(AuthorizeEndpoint + "?state=" + Uri.EscapeDataString(request.State));
    }

    public Task<ExternalSignInResult<McpTestUser>> SignInAsync(ExternalSignInRequest request, CancellationToken cancellationToken)
    {
        Exchanges.Enqueue(request);
        if (SignInTimesOut)
        {
            throw new TaskCanceledException("The provider timed out.");
        }

        if (SignInThrows)
        {
            throw new HttpRequestException("The provider is down.");
        }

        if (Refusal is { } refusal)
        {
            return Task.FromResult(ExternalSignInResult<McpTestUser>.Failure(refusal.Code, refusal.Status));
        }

        var user = User ?? throw new InvalidOperationException("The test set no user.");
        return Task.FromResult(ExternalSignInResult<McpTestUser>.Success(user, async (_, token) =>
        {
            Interlocked.Increment(ref _completions);
            if (CompletionThrows)
            {
                throw new InvalidOperationException("The completion failed.");
            }

            if (CompletionRuns is { } runs)
            {
                await runs(token);
            }
        }));
    }

    public void Register(IServiceCollection services)
    {
        services.AddSingleton<IAppKitExternalSignIn<McpTestUser>>(this);
        services.AddSingleton<IAppKitExternalAuthorizeUrl>(this);
    }
}
