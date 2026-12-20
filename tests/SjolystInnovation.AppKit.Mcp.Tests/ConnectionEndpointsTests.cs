using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Abstractions;
using Xunit;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace SjolystInnovation.AppKit.Mcp.Tests;

public sealed class ConnectionEndpointsTests
{
    private const string OtherEmail = "other@example.com";

    private static Task<HttpResponseMessage> SendAsync(TestHost host, HttpMethod method, string path, string? token) =>
        host.Client.SendAsync(new HttpRequestMessage(method, path).WithBearer(token));

    private static async Task<JsonElement[]> ListAsync(TestHost host, string token)
    {
        var response = await SendAsync(host, HttpMethod.Get, "/api/mcp/connections", token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return [.. (await ResourceHost.JsonAsync(response)).EnumerateArray()];
    }

    private static async Task<List<object>> TokensAsync(TestHost host, string authorizationId)
    {
        using var scope = host.Services.CreateScope();
        var tokens = scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
        return await tokens.FindByAuthorizationIdAsync(authorizationId).ToListAsync();
    }

    [Fact]
    public async Task Get_lists_only_the_callers_own_connections_with_their_details()
    {
        await using var host = await ResourceHost.StartAsync();
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        var other = await host.CreateUserAsync(OtherEmail, "Admin");
        await ResourceHost.ConnectAsync(host);
        await ResourceHost.ConnectAsync(host, OtherEmail);

        var mine = await ListAsync(host, await ResourceHost.AppKitTokenAsync(host, admin));
        var theirs = await ListAsync(host, await ResourceHost.AppKitTokenAsync(host, other));

        var connection = Assert.Single(mine);
        Assert.NotEqual(connection.GetProperty("id").GetString(), Assert.Single(theirs).GetProperty("id").GetString());
        Assert.Equal("Claude", connection.GetProperty("clientName").GetString());
        Assert.Equal("claude.ai", connection.GetProperty("clientHost").GetString());
        Assert.Equal(
            ["clientHost", "clientName", "createdAt", "id", "lastUsedAt"],
            connection.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

        using var scope = host.Services.CreateScope();
        var authorizations = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
        var tokens = scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
        var authorization = (await authorizations.FindByIdAsync(connection.GetProperty("id").GetString()!))!;
        Assert.Equal(admin, await authorizations.GetSubjectAsync(authorization));
        Assert.Equal(await authorizations.GetCreationDateAsync(authorization), connection.GetProperty("createdAt").GetDateTimeOffset());
        var newest = (await TokensAsync(host, connection.GetProperty("id").GetString()!))
            .Select(t => tokens.GetCreationDateAsync(t).AsTask().Result)
            .Max();
        Assert.Equal(newest, connection.GetProperty("lastUsedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task Last_used_is_null_for_an_authorization_without_tokens()
    {
        await using var host = await ResourceHost.StartAsync();
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        await ResourceHost.ConnectAsync(host);
        using (var scope = host.Services.CreateScope())
        {
            var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            var authorizations = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
            var application = (await applications.FindByClientIdAsync(TestHost.ClientId))!;
            await authorizations.CreateAsync(new OpenIddictAuthorizationDescriptor
            {
                ApplicationId = await applications.GetIdAsync(application),
                Subject = admin,
                Status = Statuses.Valid,
                Type = AuthorizationTypes.Permanent,
                CreationDate = host.Time.GetUtcNow().AddMinutes(1),
            });
        }

        var list = await ListAsync(host, await ResourceHost.AppKitTokenAsync(host, admin));

        Assert.Equal(2, list.Length);
        Assert.Equal(JsonValueKind.Null, list[0].GetProperty("lastUsedAt").ValueKind);
        Assert.NotEqual(JsonValueKind.Null, list[1].GetProperty("lastUsedAt").ValueKind);
    }

    [Fact]
    public async Task Delete_revokes_the_authorization_and_its_tokens()
    {
        await using var host = await ResourceHost.StartAsync();
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        var (access, refresh) = await ResourceHost.ConnectAsync(host);
        var token = await ResourceHost.AppKitTokenAsync(host, admin);
        var id = Assert.Single(await ListAsync(host, token)).GetProperty("id").GetString()!;

        var response = await SendAsync(host, HttpMethod.Delete, "/api/mcp/connections/" + id, token);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await ListAsync(host, token));
        using (var scope = host.Services.CreateScope())
        {
            var authorizations = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
            var tokens = scope.ServiceProvider.GetRequiredService<IOpenIddictTokenManager>();
            Assert.Equal(Statuses.Revoked, await authorizations.GetStatusAsync((await authorizations.FindByIdAsync(id))!));
            foreach (var entry in await TokensAsync(host, id))
            {
                Assert.NotEqual(Statuses.Valid, await tokens.GetStatusAsync(entry));
            }
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await ResourceHost.PostMcpAsync(host, access)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ResourceHost.RefreshAsync(host, refresh)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(host, HttpMethod.Delete, "/api/mcp/connections/" + id, token)).StatusCode);
    }

    [Fact]
    public async Task Delete_of_someone_elses_connection_is_404_and_leaves_it_working()
    {
        await using var host = await ResourceHost.StartAsync();
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        var other = await host.CreateUserAsync(OtherEmail, "Admin");
        var (theirAccess, _) = await ResourceHost.ConnectAsync(host, OtherEmail);
        var theirId = Assert.Single(await ListAsync(host, await ResourceHost.AppKitTokenAsync(host, other))).GetProperty("id").GetString()!;

        var response = await SendAsync(host, HttpMethod.Delete, "/api/mcp/connections/" + theirId,
            await ResourceHost.AppKitTokenAsync(host, admin));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ResourceHost.PostMcpAsync(host, theirAccess)).StatusCode);
    }

    [Fact]
    public async Task Delete_of_an_unknown_id_is_404()
    {
        await using var host = await ResourceHost.StartAsync();
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");

        var response = await SendAsync(host, HttpMethod.Delete, "/api/mcp/connections/" + Guid.NewGuid(),
            await ResourceHost.AppKitTokenAsync(host, admin));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task The_api_needs_a_signed_in_admin()
    {
        await using var host = await ResourceHost.StartAsync();
        var plain = await host.CreateUserAsync("plain@example.com");

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(host, HttpMethod.Get, "/api/mcp/connections", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(host, HttpMethod.Get, "/api/mcp/connections", await ResourceHost.AppKitTokenAsync(host, plain))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(host, HttpMethod.Delete, "/api/mcp/connections/x", await ResourceHost.AppKitTokenAsync(host, plain))).StatusCode);
    }

    [Fact]
    public async Task Get_server_returns_the_resource_url_and_the_site_name()
    {
        await using var host = await ResourceHost.StartAsync(o => o.SiteName = "Altinnendata");
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");

        var response = await SendAsync(host, HttpMethod.Get, "/api/mcp/connections/server", await ResourceHost.AppKitTokenAsync(host, admin));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await ResourceHost.JsonAsync(response);
        Assert.Equal(["name", "resourceUrl"], json.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(TestHost.ResourceUrl, json.GetProperty("resourceUrl").GetString());
        Assert.Equal("Altinnendata", json.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Get_server_names_the_issuer_host_without_a_site_name()
    {
        await using var host = await ResourceHost.StartAsync();
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");

        var response = await SendAsync(host, HttpMethod.Get, "/api/mcp/connections/server", await ResourceHost.AppKitTokenAsync(host, admin));

        Assert.Equal("localhost", (await ResourceHost.JsonAsync(response)).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Get_server_needs_a_signed_in_admin()
    {
        await using var host = await ResourceHost.StartAsync();
        var plain = await host.CreateUserAsync("plain@example.com");
        await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        var (mcpAccess, _) = await ResourceHost.ConnectAsync(host);

        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(host, HttpMethod.Get, "/api/mcp/connections/server", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(host, HttpMethod.Get, "/api/mcp/connections/server", await ResourceHost.AppKitTokenAsync(host, plain))).StatusCode);

        // An MCP access token is not a sign-in to the app.
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(host, HttpMethod.Get, "/api/mcp/connections/server", mcpAccess)).StatusCode);
    }

    [Fact]
    public async Task The_policy_and_prefix_can_be_changed()
    {
        await using var host = await ResourceHost.StartAsync(
            services: s => s.AddAuthorizationBuilder().AddPolicy("Editors", p => p.RequireRole("Editor")),
            endpoints: app => app.MapAppKitMcpConnections("/api/connections", o => o.Policy = "Editors"));
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        var editor = await host.CreateUserAsync("editor@example.com", "Editor");

        Assert.Equal(HttpStatusCode.Forbidden,
            (await SendAsync(host, HttpMethod.Get, "/api/connections", await ResourceHost.AppKitTokenAsync(host, admin))).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await SendAsync(host, HttpMethod.Get, "/api/connections", await ResourceHost.AppKitTokenAsync(host, editor))).StatusCode);
    }
}
