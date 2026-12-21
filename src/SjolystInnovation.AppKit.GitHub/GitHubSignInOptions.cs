namespace SjolystInnovation.AppKit.GitHub;

/// <summary>The GitHub sign-in options, bound from the app's configuration section.</summary>
public sealed class GitHubSignInOptions
{
    /// <summary>The client ID of the GitHub App.</summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>The client secret of the GitHub App.</summary>
    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>The GitHub user IDs that may sign in. When it is empty, nobody gets in.</summary>
    public long[] AllowedUserIds { get; set; } = [];

    /// <summary>
    /// How long after a sign-in the stored GitHub tokens may be used. When it has passed, the tokens are removed and
    /// the person must sign in again. Null means no limit. When set, it must be positive.
    /// </summary>
    public TimeSpan? TokenMaxAge { get; set; }

    /// <summary>The API root. Defaults to <c>https://api.github.com</c>.</summary>
    public Uri ApiUrl { get; set; } = new("https://api.github.com");

    /// <summary>The web root that serves the token exchange. Defaults to <c>https://github.com</c>.</summary>
    public Uri WebUrl { get; set; } = new("https://github.com");
}
