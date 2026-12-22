using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SjolystInnovation.AppKit.Auth;

namespace SjolystInnovation.AppKit.GitHub;

/// <summary>Registers the GitHub sign-in.</summary>
public static class GitHubServiceCollectionExtensions
{
    /// <summary>
    /// Registers GitHub as an <see cref="IAppKitExternalSignIn{TUser}"/> for the route <c>github</c>, with
    /// <see cref="GitHubSignInOptions"/> bound from <paramref name="section"/> and its own <see cref="HttpClient"/>.
    /// The app fails to start without a client ID and a client secret, or with an allowed user ID that is not positive.
    /// <paramref name="newUser"/> makes the account of a person who signs in for the first time. The package then
    /// sets its user name and email and confirms the email. <paramref name="updateUser"/>, when set, runs on every
    /// successful sign-in, the first one included, and the package saves the user after it. Use it to keep fields
    /// such as the GitHub login current after a rename on GitHub. It also registers an
    /// <see cref="IAppKitExternalAuthorizeUrl"/> for GitHub, <see cref="IGitHubUserTokens"/> and an
    /// <see cref="ISignedOutHandler"/> that removes the user's GitHub tokens at sign-out.
    /// </summary>
    public static IServiceCollection AddAppKitGitHubSignIn<TUser>(this IServiceCollection services, IConfigurationSection section,
        Func<GitHubUser, TUser> newUser, Action<TUser, GitHubUser>? updateUser = null)
        where TUser : IdentityUser
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(section);
        ArgumentNullException.ThrowIfNull(newUser);
        var path = section.Path;
        services.AddOptions<GitHubSignInOptions>()
            .Bind(section)
            // A root with a path, such as /api/v3 on GitHub Enterprise Server, keeps it only with a trailing slash.
            .PostConfigure(o =>
            {
                o.ApiUrl = WithTrailingSlash(o.ApiUrl);
                o.WebUrl = WithTrailingSlash(o.WebUrl);
            })
            .Validate(o => !string.IsNullOrWhiteSpace(o.ClientId), $"{path}:ClientId is required.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ClientSecret), $"{path}:ClientSecret is required.")
            .Validate(o => o.AllowedUserIds.All(id => id > 0), $"{path}:AllowedUserIds must hold positive GitHub user IDs.")
            .Validate(o => o.TokenMaxAge is null or { Ticks: > 0 }, $"{path}:TokenMaxAge must be positive.")
            .Validate(o => o.ApiUrl.IsAbsoluteUri, $"{path}:ApiUrl must be an absolute URL.")
            .Validate(o => o.WebUrl.IsAbsoluteUri, $"{path}:WebUrl must be an absolute URL.")
            .ValidateOnStart();
        services.AddDataProtection();
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient<GitHubOAuthClient>();
        services.AddScoped<IAppKitExternalSignIn<TUser>>(sp => new GitHubSignInProvider<TUser>(
            sp.GetRequiredService<GitHubOAuthClient>(),
            sp.GetRequiredService<UserManager<TUser>>(),
            sp.GetRequiredService<IDataProtectionProvider>(),
            sp.GetRequiredService<IOptions<GitHubSignInOptions>>(),
            newUser,
            updateUser,
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IAppKitExternalAuthorizeUrl>(sp => new GitHubAuthorizeUrl(sp.GetRequiredService<IOptions<GitHubSignInOptions>>()));
        services.AddScoped<IGitHubUserTokens>(sp => new GitHubUserTokens<TUser>(
            sp.GetRequiredService<GitHubOAuthClient>(),
            sp.GetRequiredService<UserManager<TUser>>(),
            sp.GetRequiredService<IDataProtectionProvider>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IOptions<GitHubSignInOptions>>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILogger<GitHubUserTokens<TUser>>>()));
        services.AddScoped<ISignedOutHandler>(sp => new GitHubSignedOutHandler(sp.GetRequiredService<IGitHubUserTokens>()));
        return services;
    }

    private static Uri WithTrailingSlash(Uri url) =>
        url.IsAbsoluteUri && !url.AbsolutePath.EndsWith('/') ? new Uri(url.AbsoluteUri + "/") : url;
}
