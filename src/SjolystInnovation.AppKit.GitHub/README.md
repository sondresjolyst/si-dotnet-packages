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

The package also registers an `IAppKitExternalAuthorizeUrl` for GitHub. It builds the authorize URL
for the sign-in page of AppKit.Mcp.
Apps that use that sign-in page also add `{issuer origin}{PathBase}/oauth/external/github/callback` as a callback URL of the GitHub App.
Otherwise GitHub refuses the redirect.

When people sign in to your app only with GitHub, map the auth endpoints with `o => o.PasswordSignIn = false`.
The password endpoints are then left out, and the app needs no `IAuthEmails<TUser>`.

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
| `TokenMaxAge` | None | How long after a sign-in the stored GitHub tokens may be used, for example `"7.00:00:00"`. When it has passed, the tokens are removed. Must be positive when set. |
| `ApiUrl` | `https://api.github.com` | The API root. For GitHub Enterprise Server use `https://HOST/api/v3`. Point it at a fake GitHub in tests. |
| `WebUrl` | `https://github.com` | The web root of the code exchange. For GitHub Enterprise Server use `https://HOST`. Point it at a fake GitHub in tests. |

If the client ID or secret is missing, an allowed ID is not positive, or `TokenMaxAge` is not positive, the app fails to start. The error
names the setting by its full path.

## What happens at sign-in

1. The package trades the code for tokens. GitHub can answer 200 with an error in the body. That is a failure.
2. It reads the GitHub user and checks the ID against `AllowedUserIds`.
3. A user already linked to that GitHub ID signs in. Otherwise the package reads the primary verified email
   from GitHub and creates the account with that address as the user name. The public profile email is
   ignored. The email is marked confirmed. `newUser` makes the user object, and the package sets the user name and email.
4. The endpoint checks the user. Only when the user may sign in are the access token and the refresh token
   stored encrypted, with their expiry times. This happens on every sign-in.

`newUser` runs only when the account is created, so a field it sets from GitHub goes stale when the person
renames the GitHub account. Pass `updateUser` to refresh such fields. It runs on every sign-in that passes
the checks in step 4, the first one included, and the package saves the user after it. On a later sign-in
the `Email` it gets is the email of the account, because GitHub is not asked for it again.

```csharp
builder.Services.AddAppKitGitHubSignIn(
    builder.Configuration.GetSection("GitHub"),
    github => new AppUser { GitHubLogin = github.Login },
    (user, github) => user.GitHubLogin = github.Login);
```

An existing account with the same email is never linked. The person gets `emailTaken` and must sign in the
old way.

| Code | Status | When |
| --- | --- | --- |
| `externalSignInFailed` | 400 | GitHub refused the code, or the profile could not be read. |
| `notAllowed` | 403 | The GitHub user is not in `AllowedUserIds`. |
| `emailUnavailable` | 400 | A new account needs an email and GitHub has no primary verified one. |
| `emailTaken` | 409 | Another account already uses the email. |

The endpoint adds `lockedOut` with 401 for a locked user, and `inactiveAccount` with 403 for a user that
`IsActive` or Identity refuses. Such a user gets no new stored GitHub tokens.

## Stored tokens

The tokens are stored with `UserManager` under the login provider `GitHub`.

| Token name | Value |
| --- | --- |
| `access_token` | The access token, encrypted. |
| `refresh_token` | The refresh token, encrypted. Left out when GitHub gives none. |
| `access_token_expires_at` | When the access token expires, ISO 8601 in UTC. |
| `refresh_token_expires_at` | When the refresh token expires, ISO 8601 in UTC. |
| `signed_in_at` | When the person last signed in, ISO 8601 in UTC. Not encrypted. |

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
at least five more minutes. When the stored token is closer to expiry than that, or is missing while a refresh
token exists, the package refreshes it with the refresh token and stores the new tokens. GitHub rotates the
refresh token on every refresh, so the new one replaces the old one.

Use one dependency injection scope per job run. The service reads the user's tokens through the scope's
`UserManager`, and a long-lived scope can hold stale rows.

The call returns null when the user has no token, when the refresh token has expired, when the stored tokens
cannot be decrypted, when `TokenMaxAge` has passed, when the linked GitHub user is no longer in
`AllowedUserIds`, or when the refresh fails. For `TokenMaxAge` and a user no longer allowed, it also removes
the tokens. It never throws for a problem on
the GitHub side. Only a cancelled `cancellationToken` throws.

### When a refresh fails

- A timeout, a network error or a 5xx from GitHub removes nothing. The call returns null and the next call tries again.
- When GitHub answers `bad_refresh_token`, the refresh token can never work again. The package removes the stored
  tokens, and the person must sign in again.
- Parallel calls for one user in one process share one refresh. Across processes, the call that loses a refresh
  race gets `bad_refresh_token`, because the winner has already rotated the token. The loser then reads the stored
  tokens again. When the refresh token has changed, it keeps them and returns the winner's access token if it is
  still valid.
- If GitHub refreshes the tokens but the save to your database fails, the rotated refresh token can be lost. The
  call still returns the new access token and logs a warning. The person then has to sign in again after that
  access token expires.

### Limit how long tokens live

Set `TokenMaxAge` to make the tokens live only for a while after the person signs in. Once `signed_in_at` plus
`TokenMaxAge` has passed, `GetAccessTokenAsync` removes every stored GitHub token and returns null without calling
GitHub. A sign-in without a stored `signed_in_at` counts as expired when the setting is on.

Signing out with the `logout` endpoint removes every stored GitHub token of the user, so GitHub access ends
on every device of that user. A user without stored GitHub tokens, such as one who signs in with a password,
is not written to. A session that just expires does not sign out, so set `TokenMaxAge` to end the
GitHub access of those sessions too. `RemoveTokensAsync(user.Id, cancellationToken)` removes the tokens when
your app ends the access another way.
