# SjolystInnovation.AppKit.GitHub

This package signs people in with GitHub. It is a provider for the external sign-in endpoint in
SjolystInnovation.AppKit.Auth. Only the GitHub users you list can sign in. The first sign-in creates
the account, and the GitHub tokens are stored encrypted on the user.

```sh
dotnet add package SjolystInnovation.AppKit.GitHub
```

The package targets .NET 11 (`net11.0`), so your app must target .NET 11 or later.

## Set up the GitHub App

Create a GitHub App, not an OAuth app. GitHub Apps give tokens that expire and can be refreshed.

1. Add your app's callback URL. It must match the `redirectUri` your client sends.
2. Keep "Expire user authorization tokens" on.
3. Under account permissions, set "Email addresses" to read-only.
4. Copy the client ID and create a client secret.

Your client sends the person to GitHub with a PKCE `code_challenge` and `code_challenge_method=S256`.
GitHub Apps support PKCE for the web flow. The client then posts the `code`, the `codeVerifier`, and the
`redirectUri` to your app. The package sends the verifier on to GitHub. Use the `state` parameter as the
CSRF guard in the client.

## Get started

```csharp
using SjolystInnovation.AppKit.Auth;
using SjolystInnovation.AppKit.GitHub;

builder.Services.AddAppKitGitHubSignIn(
    builder.Configuration.GetSection("GitHub"),
    github => new AppUser { FirstName = github.Name ?? github.Login });

app.MapAppKitAuth<AppUser, AppDbContext>()
    .MapAppKitExternalSignIn<AppUser, AppDbContext>();
```

The endpoint is `POST /api/auth/external/github` with the body `{ code, codeVerifier, redirectUri }`. It
answers `{ token, refreshToken }` like the login endpoint.

```json
"GitHub": {
  "ClientId": "Iv23li...",
  "ClientSecret": "...",
  "AllowedUserIds": [12345678]
}
```

| Setting | Default | Meaning |
| --- | --- | --- |
| `ClientId` | None | The client ID of the GitHub App. Required. |
| `ClientSecret` | None | The client secret of the GitHub App. Required. |
| `AllowedUserIds` | Empty | The GitHub user IDs that may sign in. Each must be positive. When the list is empty, nobody gets in. |
| `ApiUrl` | `https://api.github.com` | The API root. Point it at a fake GitHub in tests. |
| `WebUrl` | `https://github.com` | The web root of the code exchange. Point it at a fake GitHub in tests. |

If the client ID or secret is missing, or an allowed ID is not positive, the app fails to start. The error
names the setting by its full path.

## What happens at sign-in

1. The package trades the code for tokens. GitHub can answer 200 with an error in the body. That is a failure.
2. It reads the GitHub user and checks the ID against `AllowedUserIds`.
3. A user already linked to that GitHub ID signs in. Otherwise the package reads the primary verified email
   from GitHub and creates the account with that address as the user name. The public profile email is
   ignored. The email is marked confirmed. `newUser` makes the user object, and the package sets the user name and email.
4. The access token and the refresh token are stored encrypted, with their expiry times, on every sign-in.

An existing account with the same email is never linked. The person gets `emailTaken` and must sign in the
old way.

| Code | Status | When |
| --- | --- | --- |
| `externalSignInFailed` | 400 | GitHub refused the code, or the profile could not be read. |
| `notAllowed` | 403 | The GitHub user is not in `AllowedUserIds`. |
| `emailUnavailable` | 400 | A new account needs an email and GitHub has no primary verified one. |
| `emailTaken` | 409 | Another account already uses the email. |

The endpoint adds `inactiveAccount` for locked or inactive users.

## Stored tokens

The tokens are stored with `UserManager` under the login provider `GitHub`.

| Token name | Value |
| --- | --- |
| `access_token` | The access token, encrypted. |
| `refresh_token` | The refresh token, encrypted. Left out when GitHub gives none. |
| `access_token_expires_at` | When the access token expires, ISO 8601 in UTC. |
| `refresh_token_expires_at` | When the refresh token expires, ISO 8601 in UTC. |

The encryption uses ASP.NET Core Data Protection with the purpose
`SjolystInnovation.AppKit.GitHub.Tokens`. Your app must persist its Data Protection keys, for example to
a shared folder or the database. If the keys are lost, the stored tokens can no longer be read. The tokens
are never logged.

## Use the token in background code

Inject `IGitHubUserTokens` where your code acts as a signed-in user, for example in a background job.

```csharp
var token = await githubTokens.GetAccessTokenAsync(user.Id, cancellationToken);
if (token is null)
    return; // The user has to sign in with GitHub again.
```

The `userId` is the ID of your app's user, not the GitHub user ID. The call returns a token that is valid for
at least five more minutes. When the stored token is closer to expiry than that, the package refreshes it with
the refresh token and stores the new tokens. GitHub rotates the refresh token on every refresh, so the new one
replaces the old one. Parallel calls for the same user in one process share one refresh.

The call returns null when the user has no token, when the refresh token has expired, when the stored tokens
cannot be decrypted, or when GitHub refuses the refresh. A GitHub outage or timeout also gives null and never
throws. After a refused refresh the stored access token is removed. Only a cancelled `cancellationToken` throws.
