using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Xunit;

namespace SjolystInnovation.AppKit.Mcp.Tests;

public sealed class McpServerIdentityTests
{
    private static McpServerOptions Options(string? siteName, Action<McpServerOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<AppKitMcpOptions>().Configure(o =>
        {
            o.Issuer = "https://altinnendata-api.prod.tumogroup.com";
            o.SiteName = siteName;
        });
        if (configure is null)
        {
            services.AddAppKitMcpServer();
        }
        else
        {
            services.AddAppKitMcpServer(configure);
        }

        return services.BuildServiceProvider().GetRequiredService<IOptions<McpServerOptions>>().Value;
    }

    [Fact]
    public void The_server_is_named_after_the_site()
    {
        var options = Options("Altinnendata");

        Assert.Equal("altinnendata", options.ServerInfo!.Name);
        Assert.Equal("Altinnendata", options.ServerInfo.Title);
        Assert.Equal("Content tools for Altinnendata.", options.ServerInfo.Description);
        Assert.False(string.IsNullOrEmpty(options.ServerInfo.Version));
        Assert.Equal("Tools for the content of Altinnendata.", options.ServerInstructions);
    }

    [Fact]
    public void Without_a_site_name_the_issuer_host_names_the_server()
    {
        var options = Options(null);

        Assert.Equal("altinnendata-api-prod-tumogroup-com", options.ServerInfo!.Name);
        Assert.Equal("altinnendata-api.prod.tumogroup.com", options.ServerInfo.Title);
    }

    [Fact]
    public void The_callback_can_override_the_name_title_and_instructions()
    {
        var options = Options("Altinnendata", o =>
        {
            o.ServerInfo!.Title = "Altinnendata CMS";
            o.ServerInfo.Name = "altinnendata-cms";
            o.ServerInstructions = "Other instructions.";
        });

        Assert.Equal("altinnendata-cms", options.ServerInfo!.Name);
        Assert.Equal("Altinnendata CMS", options.ServerInfo.Title);
        Assert.Equal("Other instructions.", options.ServerInstructions);
    }

    [Fact]
    public void The_defaults_replace_an_earlier_configure()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<AppKitMcpOptions>().Configure(o => o.SiteName = "Altinnendata");
        services.Configure<McpServerOptions>(o => o.ServerInstructions = "Earlier.");
        services.AddAppKitMcpServer();

        var options = services.BuildServiceProvider().GetRequiredService<IOptions<McpServerOptions>>().Value;

        Assert.Equal("Tools for the content of Altinnendata.", options.ServerInstructions);
    }

    [Theory]
    [InlineData("Altinnendata", "altinnendata")]
    [InlineData("Pytt og Panne", "pytt-og-panne")]
    [InlineData("Blåbær Søknad", "blabaer-soknad")]
    [InlineData("  --NS Tuning!! ", "ns-tuning")]
    [InlineData("!!!", "appkit-mcp")]
    public void Slug(string site, string expected)
    {
        Assert.Equal(expected, McpServerIdentity.Slug(site));
    }

    [Fact]
    public async Task The_initialize_result_carries_the_title_and_instructions()
    {
        await using var host = await ResourceHost.StartAsync(o => o.SiteName = "Altinnendata");
        await host.CreateUserAsync(TestHost.AdminEmail, "Admin");
        var (access, _) = await ResourceHost.ConnectAsync(host);

        // A raw initialize, as a client on the 2025-11-25 revision sends it.
        var response = await ResourceHost.PostMcpAsync(host, access);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var json = body.TrimStart().StartsWith('{')
            ? body
            : body.Split('\n').Single(l => l.StartsWith("data:", StringComparison.Ordinal))["data:".Length..];
        var result = JsonElement.Parse(json).GetProperty("result");
        Assert.Equal("Altinnendata", result.GetProperty("serverInfo").GetProperty("title").GetString());
        Assert.Equal("altinnendata", result.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Equal("Tools for the content of Altinnendata.", result.GetProperty("instructions").GetString());

        // The SDK client negotiates the newest revision it can, and sees the same.
        await using var client = await ResourceHost.McpClientAsync(host, access);
        Assert.NotNull(client.ServerInfo);
        Assert.Equal("Altinnendata", client.ServerInfo.Title);
        Assert.Equal("Tools for the content of Altinnendata.", client.ServerInstructions);
    }
}
