using System.Web;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SjolystInnovation.AppKit.Auth;
using Xunit;

namespace SjolystInnovation.AppKit.GitHub.Tests;

public sealed class GitHubAuthorizeUrlTests
{
    [Fact]
    public void Authorize_url_names_the_client_redirect_state_and_s256_challenge()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GitHub:ClientId"] = "Iv23abc",
            ["GitHub:ClientSecret"] = "secret",
            ["GitHub:WebUrl"] = "https://ghe.example",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAppKitGitHubSignIn(config.GetSection("GitHub"), _ => new IdentityUser());
        using var provider = services.BuildServiceProvider();

        var builder = provider.GetRequiredService<IAppKitExternalAuthorizeUrl>();
        var url = builder.Build(new("https://api.example.com/oauth/external/github/callback", "s t", "ch"));

        Assert.IsType<GitHubAuthorizeUrl>(builder);
        Assert.Equal("github", builder.Provider);
        Assert.Equal("GitHub", builder.DisplayName);
        Assert.Equal("ghe.example", url.Host);
        Assert.Equal("/login/oauth/authorize", url.AbsolutePath);
        var query = HttpUtility.ParseQueryString(url.Query);
        Assert.Equal("Iv23abc", query["client_id"]);
        Assert.Equal("https://api.example.com/oauth/external/github/callback", query["redirect_uri"]);
        Assert.Equal("s t", query["state"]);
        Assert.Equal("ch", query["code_challenge"]);
        Assert.Equal("S256", query["code_challenge_method"]);
    }
}
