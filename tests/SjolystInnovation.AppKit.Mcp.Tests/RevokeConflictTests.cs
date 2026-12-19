using System.Net;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenIddict.Abstractions;
using OpenIddict.Core;
using OpenIddict.EntityFrameworkCore.Models;
using Xunit;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace SjolystInnovation.AppKit.Mcp.Tests;

/// <summary>Makes the next <see cref="Remaining"/> calls to TryRevokeAsync fail, as a concurrent change would.</summary>
internal sealed class RevokeFailures
{
    public int Remaining;
}

/// <summary>Passes every call to the real authorization manager, except failed revokes while some remain.</summary>
public class FailingRevokeProxy : DispatchProxy
{
    internal IOpenIddictAuthorizationManager Inner { get; set; } = null!;

    internal RevokeFailures Failures { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == nameof(IOpenIddictAuthorizationManager.TryRevokeAsync)
            && Interlocked.Decrement(ref Failures.Remaining) >= 0)
        {
            return new ValueTask<bool>(false);
        }

        try
        {
            return targetMethod.Invoke(Inner, args);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            throw e.InnerException;
        }
    }
}

public sealed class RevokeConflictTests
{
    private static Task<TestHost> StartAsync(RevokeFailures failures) =>
        ResourceHost.StartAsync(services: s =>
        {
            s.AddSingleton(failures);
            s.RemoveAll<IOpenIddictAuthorizationManager>();
            s.AddScoped(sp =>
            {
                var proxy = DispatchProxy.Create<IOpenIddictAuthorizationManager, FailingRevokeProxy>();
                var failing = (FailingRevokeProxy)(object)proxy;
                failing.Inner = sp.GetRequiredService<OpenIddictAuthorizationManager<OpenIddictEntityFrameworkCoreAuthorization>>();
                failing.Failures = sp.GetRequiredService<RevokeFailures>();
                return proxy;
            });
        });

    private static async Task<(TestHost Host, string Token, string Id, string Access)> ConnectAsync(RevokeFailures failures)
    {
        var host = await StartAsync(failures);
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        var (access, _) = await ResourceHost.ConnectAsync(host);
        var token = await ResourceHost.AppKitTokenAsync(host, admin);
        var list = await ResourceHost.JsonAsync(await host.Client.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "/api/mcp/connections").WithBearer(token)));
        return (host, token, list[0].GetProperty("id").GetString()!, access);
    }

    private static async Task<string?> StatusAsync(TestHost host, string id)
    {
        using var scope = host.Services.CreateScope();
        var authorizations = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
        return await authorizations.GetStatusAsync((await authorizations.FindByIdAsync(id))!);
    }

    [Fact]
    public async Task A_revoke_that_fails_once_is_retried_and_succeeds()
    {
        var failures = new RevokeFailures();
        var (host, token, id, access) = await ConnectAsync(failures);
        await using var disposeHost = host;
        failures.Remaining = 1;

        var response = await host.Client.SendAsync(
            new HttpRequestMessage(HttpMethod.Delete, "/api/mcp/connections/" + id).WithBearer(token));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(Statuses.Revoked, await StatusAsync(host, id));
        Assert.Equal(HttpStatusCode.Unauthorized, (await ResourceHost.PostMcpAsync(host, access)).StatusCode);
    }

    [Fact]
    public async Task A_revoke_that_fails_twice_is_409_and_changes_nothing()
    {
        var failures = new RevokeFailures();
        var (host, token, id, access) = await ConnectAsync(failures);
        await using var disposeHost = host;
        failures.Remaining = 2;

        var response = await host.Client.SendAsync(
            new HttpRequestMessage(HttpMethod.Delete, "/api/mcp/connections/" + id).WithBearer(token));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(Statuses.Valid, await StatusAsync(host, id));
        Assert.Equal(HttpStatusCode.OK, (await ResourceHost.PostMcpAsync(host, access)).StatusCode);
    }
}
