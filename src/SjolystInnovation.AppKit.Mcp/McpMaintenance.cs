using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;
using SjolystInnovation.AppKit.Auth;

namespace SjolystInnovation.AppKit.Mcp;

/// <summary>
/// Deletes the user's OpenIddict tokens and authorizations when AppKit deletes the account. It runs inside the
/// deletion transaction, on the same DbContext, so a failed deletion keeps them.
/// </summary>
internal sealed class McpAccountDataEraser<TUser>(
    IOpenIddictAuthorizationManager authorizations,
    IOpenIddictTokenManager tokens,
    McpUserCheckCache cache) : IAccountDataEraser<TUser>
    where TUser : IdentityUser
{
    public async Task EraseAsync(TUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);

        // Each list is read in full before anything is deleted, because the stores share one DbContext.
        var ownTokens = new List<object>();
        await foreach (var token in tokens.FindBySubjectAsync(user.Id, cancellationToken).ConfigureAwait(false))
        {
            ownTokens.Add(token);
        }

        foreach (var token in ownTokens)
        {
            await tokens.DeleteAsync(token, cancellationToken).ConfigureAwait(false);
        }

        var ownAuthorizations = new List<object>();
        await foreach (var authorization in authorizations.FindBySubjectAsync(user.Id, cancellationToken).ConfigureAwait(false))
        {
            ownAuthorizations.Add(authorization);
        }

        foreach (var authorization in ownAuthorizations)
        {
            await authorizations.DeleteAsync(authorization, cancellationToken).ConfigureAwait(false);
        }

        cache.Remove(user.Id);
    }
}

/// <summary>
/// Prunes OpenIddict tokens and authorizations that are expired, revoked or otherwise no longer valid and older than
/// <see cref="Threshold"/>, when the app starts and once a day after that.
/// </summary>
internal sealed partial class McpPruningService(
    IServiceScopeFactory scopes, TimeProvider time, ILogger<McpPruningService> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    internal static readonly TimeSpan Threshold = TimeSpan.FromDays(14);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            do
            {
                await PruneAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The app is stopping.
        }
    }

    internal async Task PruneAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var threshold = time.GetUtcNow() - Threshold;
            var tokens = await scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>()
                .PruneAsync(threshold, cancellationToken).ConfigureAwait(false);
            var authorizations = await scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>()
                .PruneAsync(threshold, cancellationToken).ConfigureAwait(false);
            if (tokens + authorizations > 0)
            {
                LogPruned(logger, tokens, authorizations);
            }
        }
        // Log a failed run and try again on the next tick.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailed(logger, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Pruned {Tokens} MCP token(s) and {Authorizations} authorization(s).")]
    private static partial void LogPruned(ILogger logger, long tokens, long authorizations);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pruning MCP tokens and authorizations failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}

internal static class McpMaintenanceServices
{
    public static void AddMcpMaintenance<TUser>(this IServiceCollection services)
        where TUser : IdentityUser
    {
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAccountDataEraser<TUser>, McpAccountDataEraser<TUser>>());
        services.AddHostedService<McpPruningService>();
    }
}
