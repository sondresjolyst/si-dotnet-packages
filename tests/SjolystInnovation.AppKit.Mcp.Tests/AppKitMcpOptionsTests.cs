using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Options;
using Xunit;

namespace SjolystInnovation.AppKit.Mcp.Tests;

public class AppKitMcpOptionsTests
{
    internal static AppKitMcpOptions Valid() => new()
    {
        Issuer = "https://api.example.com",
        ResourceUrl = "https://api.example.com/mcp",
        RequiredRole = "Admin",
        SigningCertificate = TestCertificates.Signing,
        EncryptionCertificate = TestCertificates.Encryption,
        AllowedClientHosts = { "claude.ai" },
        AllowedRedirectUris = { "https://claude.ai/api/mcp/auth_callback" },
    };

    [Fact]
    public void A_valid_production_config_has_no_problems()
    {
        Assert.Empty(AppKitMcpOptions.Validate(Valid(), isDevelopment: false));
    }

    [Fact]
    public void Defaults_match_the_contract()
    {
        var o = new AppKitMcpOptions();
        Assert.Equal(TimeSpan.FromHours(1), o.AccessTokenLifetime);
        Assert.Equal(TimeSpan.FromDays(30), o.RefreshTokenLifetime);
        Assert.Equal("/oauth/login", o.LoginPath);
        Assert.Equal("/oauth/consent", o.ConsentPath);
        Assert.Empty(o.AllowedClientHosts);
        Assert.Empty(o.AllowedRedirectUris);
        Assert.Null(o.TextOverrides);
    }

    [Fact]
    public void Empty_issuer_is_a_problem()
    {
        var o = Valid();
        o.Issuer = "";
        Assert.Contains(AppKitMcpOptions.Validate(o, false), p => p.Contains("Issuer"));
    }

    [Fact]
    public void Empty_required_role_is_a_problem()
    {
        var o = Valid();
        o.RequiredRole = " ";
        Assert.Contains(AppKitMcpOptions.Validate(o, false), p => p.Contains("RequiredRole"));
    }

    [Fact]
    public void Http_resource_url_is_a_problem_outside_development_only()
    {
        var o = Valid();
        o.ResourceUrl = "http://localhost:5000/mcp";
        Assert.Contains(AppKitMcpOptions.Validate(o, false), p => p.Contains("ResourceUrl"));
        Assert.DoesNotContain(AppKitMcpOptions.Validate(o, true), p => p.Contains("ResourceUrl"));
    }

    [Fact]
    public void Missing_certificates_are_problems_outside_development_only()
    {
        var o = Valid();
        o.SigningCertificate = null;
        o.EncryptionCertificate = null;
        var prod = AppKitMcpOptions.Validate(o, false);
        Assert.Contains(prod, p => p.Contains("SigningCertificate"));
        Assert.Contains(prod, p => p.Contains("EncryptionCertificate"));
        Assert.Empty(AppKitMcpOptions.Validate(o, true));
    }

    [Fact]
    public void A_negative_stored_client_grace_is_a_problem()
    {
        var o = Valid();
        o.StoredClientGrace = TimeSpan.FromHours(-1);
        Assert.Contains(AppKitMcpOptions.Validate(o, false), p => p.Contains("StoredClientGrace"));
        Assert.Equal(TimeSpan.FromHours(24), new AppKitMcpOptions().StoredClientGrace);
    }

    [Theory]
    [InlineData("http://example.com/cb")]
    [InlineData("not a uri")]
    [InlineData("/relative")]
    public void Redirect_uris_must_be_https_or_loopback(string uri)
    {
        var o = Valid();
        o.AllowedRedirectUris.Add(uri);
        Assert.Contains(AppKitMcpOptions.Validate(o, false), p => p.Contains(uri));
    }

    [Theory]
    [InlineData("http://localhost/callback")]
    [InlineData("http://127.0.0.1/callback")]
    [InlineData("http://[::1]/callback")]
    [InlineData("http://localhost:6274/callback")]
    public void Portless_and_ported_loopback_redirect_uris_are_valid_in_production(string uri)
    {
        var o = Valid();
        o.AllowedRedirectUris.Add(uri);
        Assert.Empty(AppKitMcpOptions.Validate(o, isDevelopment: false));
    }

    [Theory]
    [InlineData("https://claude.ai/api/mcp/auth_callback#")]
    [InlineData("https://claude.ai/api/mcp/auth_callback#x")]
    [InlineData("http://localhost:6274/callback#x")]
    public void Redirect_uris_must_not_have_a_fragment(string uri)
    {
        var o = Valid();
        o.AllowedRedirectUris.Add(uri);
        Assert.Contains(AppKitMcpOptions.Validate(o, false), p => p.Contains("fragment", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("http://localhost:6274/callback")]
    [InlineData("http://127.0.0.1:6274/callback")]
    [InlineData("http://[::1]:6274/callback")]
    public void Loopback_redirect_uris_are_allowed(string uri)
    {
        var o = Valid();
        o.AllowedRedirectUris.Add(uri);
        Assert.Empty(AppKitMcpOptions.Validate(o, false));
    }
    [Theory]
    [InlineData("api.example.com")]
    [InlineData("/relative")]
    [InlineData("https://api.example.com/#x")]
    [InlineData("https://api.example.com/?a=b")]
    public void Issuer_must_be_an_absolute_uri_without_query_or_fragment(string issuer)
    {
        var o = Valid();
        o.Issuer = issuer;
        Assert.Contains(AppKitMcpOptions.Validate(o, false), p => p.Contains("Issuer"));
        Assert.Contains(AppKitMcpOptions.Validate(o, true), p => p.Contains("Issuer"));
    }

    [Fact]
    public void Http_issuer_is_a_problem_outside_development_only()
    {
        var o = Valid();
        o.Issuer = "http://localhost:5277";
        Assert.Contains(AppKitMcpOptions.Validate(o, false), p => p.Contains("Issuer"));
        Assert.DoesNotContain(AppKitMcpOptions.Validate(o, true), p => p.Contains("Issuer"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/mcp")]
    [InlineData("https://api.example.com")]
    [InlineData("https://API.example.com/mcp")]
    [InlineData("https://api.example.com/mcp#x")]
    public void Resource_url_must_be_absolute_and_canonical_in_every_environment(string url)
    {
        var o = Valid();
        o.ResourceUrl = url;
        Assert.Contains(AppKitMcpOptions.Validate(o, false), p => p.Contains("ResourceUrl"));
        Assert.Contains(AppKitMcpOptions.Validate(o, true), p => p.Contains("ResourceUrl"));
    }

    [Fact]
    public void Certificates_that_are_not_pfx_files_with_a_private_key_are_problems_outside_development()
    {
        var o = Valid();
        o.SigningCertificate = "c2lnbg==";
        o.EncryptionCertificate = TestCertificates.PublicOnly;
        var prod = AppKitMcpOptions.Validate(o, false);
        Assert.Contains(prod, p => p.Contains("SigningCertificate"));
        Assert.Contains(prod, p => p.Contains("EncryptionCertificate"));
        Assert.Empty(AppKitMcpOptions.Validate(o, true));
    }

    [Fact]
    public void No_sign_in_method_is_refused()
    {
        var o = Valid();
        o.PasswordSignIn = false;

        Assert.Contains("Turn on PasswordSignIn or name at least one of ExternalProviders.", AppKitMcpOptions.Validate(o, false));
    }

    [Fact]
    public void AllowAnyActiveUser_with_a_required_role_is_refused()
    {
        var o = Valid();
        o.AllowAnyActiveUser = true;

        Assert.Contains("RequiredRole must be empty when AllowAnyActiveUser is true.", AppKitMcpOptions.Validate(o, false));
    }

    [Fact]
    public void A_language_other_than_en_or_no_is_refused()
    {
        var o = Valid();
        o.Language = "nb";

        Assert.Contains("Language must be en or no.", AppKitMcpOptions.Validate(o, false));
    }

    [Fact]
    public async Task AllowAnyActiveUser_without_isActive_fails_start()
    {
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => TestHost.StartAsync(o =>
        {
            o.RequiredRole = "";
            o.AllowAnyActiveUser = true;
        }));

        Assert.Contains("AllowAnyActiveUser needs the isActive check passed to AddAppKitMcp.", error.Failures);
    }

    [Fact]
    public void AllowAnyActiveUser_cannot_be_turned_on_from_configuration()
    {
        var section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Mcp:Issuer"] = TestHost.Issuer,
            ["Mcp:ResourceUrl"] = TestHost.ResourceUrl,
            ["Mcp:RequiredRole"] = "",
            ["Mcp:AllowAnyActiveUser"] = "true",
        }).Build().GetSection("Mcp");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(new HostingEnvironment { EnvironmentName = Environments.Development });
        services.AddDbContext<McpTestDbContext>(o => o.UseNpgsql("Host=unused"));
        services.AddAppKitMcp<McpTestUser, McpTestDbContext>(section, isActive: _ => true);
        using var provider = services.BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<AppKitMcpOptions>>().Value);

        Assert.Contains("RequiredRole is required.", error.Failures);
    }
}
