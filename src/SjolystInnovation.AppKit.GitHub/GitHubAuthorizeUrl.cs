using Microsoft.Extensions.Options;
using SjolystInnovation.AppKit.Auth;

namespace SjolystInnovation.AppKit.GitHub;

internal sealed class GitHubAuthorizeUrl(IOptions<GitHubSignInOptions> options) : IAppKitExternalAuthorizeUrl
{
    public string Provider => GitHubSignIn.ProviderName;

    public string DisplayName => "GitHub";

    public Uri Build(ExternalAuthorizeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var o = options.Value;
        var query = $"client_id={Uri.EscapeDataString(o.ClientId)}"
            + $"&redirect_uri={Uri.EscapeDataString(request.RedirectUri)}"
            + $"&state={Uri.EscapeDataString(request.State)}"
            + $"&code_challenge={Uri.EscapeDataString(request.CodeChallenge)}"
            + "&code_challenge_method=S256";
        return new Uri(o.WebUrl, $"login/oauth/authorize?{query}");
    }
}
