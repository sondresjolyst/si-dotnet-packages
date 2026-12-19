using Xunit;

namespace SjolystInnovation.AppKit.Mcp.Tests;

public class AppKitMcpOptionsTests
{
    private static AppKitMcpOptions Valid() => new()
    {
        Issuer = "https://api.example.com",
        ResourceUrl = "https://api.example.com/mcp",
        RequiredRole = "Admin",
        SigningCertificate = "c2lnbg==",
        EncryptionCertificate = "ZW5j",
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
    [InlineData("http://localhost:6274/callback")]
    [InlineData("http://127.0.0.1:6274/callback")]
    [InlineData("http://[::1]:6274/callback")]
    public void Loopback_redirect_uris_are_allowed(string uri)
    {
        var o = Valid();
        o.AllowedRedirectUris.Add(uri);
        Assert.Empty(AppKitMcpOptions.Validate(o, false));
    }
}
