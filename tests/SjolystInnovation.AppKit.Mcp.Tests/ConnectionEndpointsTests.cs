using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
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
            ["clientHost", "clientName", "createdAt", "id", "lastUsedAt", "scopes"],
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
        Assert.Equal(["content:read", "content:write"], Scopes(connection));
    }

    private static string[] Scopes(JsonElement connection) =>
        [.. connection.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()!)];

    private static JsonElement WithScopes(JsonElement[] connections, params string[] scopes) =>
        Assert.Single(connections, c => Scopes(c).SequenceEqual(scopes));

    /// <summary>Calls <paramref name="tool"/> with <paramref name="access"/> and checks that the tool answered.</summary>
    private static async Task AssertCallsAsync(TestHost host, string access, string tool, string answer)
    {
        await using var client = await ResourceHost.McpClientAsync(host, access);
        var result = await client.CallToolAsync(tool);
        Assert.NotEqual(true, result.IsError);
        Assert.Contains(answer, JsonSerializer.Serialize(result.Content), StringComparison.Ordinal);
    }

    /// <summary>Calls <paramref name="tool"/> with <paramref name="access"/> and checks that the server refused the call.</summary>
    private static async Task AssertForbiddenAsync(TestHost host, string access, string tool)
    {
        await using var client = await ResourceHost.McpClientAsync(host, access);
        var refused = await Assert.ThrowsAsync<McpProtocolException>(async () => await client.CallToolAsync(tool));
        Assert.Contains("Access forbidden: This tool requires authorization.", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Consent_with_fewer_scopes_adds_a_separate_connection()
    {
        await using var host = await ResourceHost.StartAsync();
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        var (writeAccess, _) = await ResourceHost.ConnectAsync(host);
        var (readAccess, _) = await ResourceHost.ConnectAsync(host, scope: "content:read");

        var list = await ListAsync(host, await ResourceHost.AppKitTokenAsync(host, admin));

        Assert.Equal(2, list.Length);
        var write = WithScopes(list, "content:read", "content:write");
        var read = WithScopes(list, "content:read");
        Assert.NotEqual(write.GetProperty("id").GetString(), read.GetProperty("id").GetString());
        Assert.All(list, c => Assert.Equal("claude.ai", c.GetProperty("clientHost").GetString()));
        await AssertCallsAsync(host, writeAccess, "write_item", "write ok");
        await AssertCallsAsync(host, readAccess, "read_item", "read ok");
        await AssertForbiddenAsync(host, readAccess, "write_item");
    }

    [Fact]
    public async Task Consent_with_more_scopes_adds_a_separate_connection()
    {
        await using var host = await ResourceHost.StartAsync();
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        var (readAccess, _) = await ResourceHost.ConnectAsync(host, scope: "content:read");
        var (writeAccess, _) = await ResourceHost.ConnectAsync(host);

        var list = await ListAsync(host, await ResourceHost.AppKitTokenAsync(host, admin));

        Assert.Equal(2, list.Length);
        Assert.NotEqual(
            WithScopes(list, "content:read", "content:write").GetProperty("id").GetString(),
            WithScopes(list, "content:read").GetProperty("id").GetString());
        await AssertCallsAsync(host, writeAccess, "write_item", "write ok");
        await AssertForbiddenAsync(host, readAccess, "write_item");
    }

    [Fact]
    public async Task Consent_reuses_the_oldest_of_several_matching_connections()
    {
        await using var host = await ResourceHost.StartAsync();
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");

        // The first connect stores the client. Its scope set differs from the seeded ones.
        await ResourceHost.ConnectAsync(host);
        string oldest;
        using (var scope = host.Services.CreateScope())
        {
            var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            var authorizations = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
            var application = (await applications.FindByClientIdAsync(TestHost.ClientId))!;
            var ids = new List<string>();
            foreach (var minutes in new[] { -5, -10, -1 })
            {
                var descriptor = new OpenIddictAuthorizationDescriptor
                {
                    ApplicationId = await applications.GetIdAsync(application),
                    Subject = admin,
                    Status = Statuses.Valid,
                    Type = AuthorizationTypes.Permanent,
                    CreationDate = host.Time.GetUtcNow().AddMinutes(minutes),
                };
                descriptor.Scopes.Add("content:read");
                ids.Add((await authorizations.GetIdAsync(await authorizations.CreateAsync(descriptor)))!);
            }

            oldest = ids[1];
        }

        await ResourceHost.ConnectAsync(host, scope: "content:read");

        Assert.Equal(4, (await ListAsync(host, await ResourceHost.AppKitTokenAsync(host, admin))).Length);
        Assert.NotEmpty(await TokensAsync(host, oldest));
    }

    [Fact]
    public async Task Consent_with_the_same_scopes_keeps_one_connection()
    {
        await using var host = await ResourceHost.StartAsync();
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        var (first, _) = await ResourceHost.ConnectAsync(host, scope: "content:read");
        var (second, _) = await ResourceHost.ConnectAsync(host, scope: "content:read");
        await ResourceHost.ConnectAsync(host);

        // The same set in another order and with a repeat is still the same set.
        await ResourceHost.ConnectAsync(host, scope: "content:write content:read content:write");

        var list = await ListAsync(host, await ResourceHost.AppKitTokenAsync(host, admin));

        Assert.Equal(2, list.Length);
        WithScopes(list, "content:read");
        WithScopes(list, "content:read", "content:write");
        Assert.Equal(HttpStatusCode.OK, (await ResourceHost.PostMcpAsync(host, first)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ResourceHost.PostMcpAsync(host, second)).StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deleting_one_scope_set_leaves_the_other_connection_working(bool deleteRead)
    {
        await using var host = await ResourceHost.StartAsync();
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        var write = await ResourceHost.ConnectAsync(host);
        var read = await ResourceHost.ConnectAsync(host, scope: "content:read");
        var token = await ResourceHost.AppKitTokenAsync(host, admin);
        var list = await ListAsync(host, token);
        string[] readScopes = ["content:read"];
        string[] writeScopes = ["content:read", "content:write"];
        var (removedScopes, keptScopes) = deleteRead ? (readScopes, writeScopes) : (writeScopes, readScopes);
        var (removed, kept) = deleteRead ? (read, write) : (write, read);
        await AssertCallsAsync(host, write.Access, "write_item", "write ok");
        await AssertCallsAsync(host, read.Access, "read_item", "read ok");
        await AssertForbiddenAsync(host, read.Access, "write_item");

        var response = await SendAsync(host, HttpMethod.Delete,
            "/api/mcp/connections/" + WithScopes(list, removedScopes).GetProperty("id").GetString(), token);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(keptScopes, Scopes(Assert.Single(await ListAsync(host, token))));
        Assert.Equal(HttpStatusCode.Unauthorized, (await ResourceHost.PostMcpAsync(host, removed.Access)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ResourceHost.RefreshAsync(host, removed.Refresh)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ResourceHost.PostMcpAsync(host, kept.Access)).StatusCode);
        await AssertCallsAsync(host, kept.Access, "read_item", "read ok");
        if (deleteRead)
        {
            await AssertCallsAsync(host, kept.Access, "write_item", "write ok");
        }
        else
        {
            await AssertForbiddenAsync(host, kept.Access, "write_item");
        }
        Assert.Equal(HttpStatusCode.OK, (await ResourceHost.RefreshAsync(host, kept.Refresh)).StatusCode);
    }

    [Fact]
    public async Task Scopes_are_listed_sorted()
    {
        await using var host = await ResourceHost.StartAsync();
        var admin = await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        await ResourceHost.ConnectAsync(host);
        using (var scope = host.Services.CreateScope())
        {
            var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
            var authorizations = scope.ServiceProvider.GetRequiredService<IOpenIddictAuthorizationManager>();
            var application = (await applications.FindByClientIdAsync(TestHost.ClientId))!;
            var descriptor = new OpenIddictAuthorizationDescriptor
            {
                ApplicationId = await applications.GetIdAsync(application),
                Subject = admin,
                Status = Statuses.Valid,
                Type = AuthorizationTypes.Permanent,
                CreationDate = host.Time.GetUtcNow().AddMinutes(1),
            };
            descriptor.Scopes.Add("content:write");
            descriptor.Scopes.Add("content:read");
            var created = await authorizations.CreateAsync(descriptor);
            Assert.Equal(["content:write", "content:read"], await authorizations.GetScopesAsync(created));
        }

        var list = await ListAsync(host, await ResourceHost.AppKitTokenAsync(host, admin));

        Assert.Equal(2, list.Length);
        Assert.All(list, c => Assert.Equal(["content:read", "content:write"], Scopes(c)));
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
        Assert.Empty(Scopes(list[0]));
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
