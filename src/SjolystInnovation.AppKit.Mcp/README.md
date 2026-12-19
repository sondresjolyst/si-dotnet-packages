# SjolystInnovation.AppKit.Mcp

This package adds an OAuth 2.1 authorization server and an MCP endpoint to an ASP.NET Core Identity app. AI clients such as Claude sign in as an admin user and work with the app's content through MCP tools.

```sh
dotnet add package SjolystInnovation.AppKit.Mcp
```

The package targets .NET 11 (`net11.0`), so your app must target .NET 11 or later.

The package depends on `SjolystInnovation.AppKit.Auth`.

## Options

`AppKitMcpOptions` holds the settings. The client and redirect allowlists start empty, so no client can sign in until your app adds one.

| Option | Meaning |
| --- | --- |
| `Issuer` | The public base URL of the authorization server. |
| `ResourceUrl` | The public URL of the MCP endpoint. It must be https outside development. |
| `RequiredRole` | The role a user needs to sign in through the server. |
| `AllowedClientHosts` | Hosts of client metadata documents that may identify a client. |
| `AllowedRedirectUris` | Redirect URIs that may receive a code. Each must be https or loopback. |
| `AccessTokenLifetime` | Defaults to one hour. |
| `RefreshTokenLifetime` | Defaults to 30 days. |
| `SigningCertificate`, `EncryptionCertificate` | Base64 PFX certificates. Both are required outside development. |
| `SiteName` | The site name on the sign-in and consent pages. Defaults to the issuer's host. |
| `LoginPath`, `ConsentPath` | Paths of the sign-in and consent pages. `ConsentPath` must be under `/oauth/`. |
| `TextOverrides` | Replaces the text on those pages. See below. |

`AppKitMcpOptions.Validate` returns a list of problems, or an empty list when the options are valid.

## Sign-in and consent

`MapAppKitMcpOAuth` maps the authorize endpoint and two server-rendered pages:

- `LoginPath` (default `/oauth/login`): the user signs in with email and password. Identity's lockout rules apply. Only a user with `RequiredRole` may go on.
- `ConsentPath` (default `/oauth/consent`): the user sees which client wants to connect and where the answer goes, and approves or cancels.

Between the two, the cookie scheme `AppKitMcp.Flow` holds the user id and security stamp for 15 minutes. It is sent only to paths under `/oauth`. Both forms have antiforgery tokens. Call `MapAppKitMcpOAuth` after `UseAuthentication()`.

`MapAppKitMcpOAuth` returns the group that holds the authorize endpoint and both pages. The group allows anonymous users, so a fallback authorization policy does not block them. Add conventions to it, such as rate limiting:

```csharp
app.MapAppKitMcpOAuth().RequireRateLimiting("mcp-oauth");
```

A request must ask for `content:read` or `content:write`. A request for neither is refused with `invalid_scope`.

### Two-step sign-in

The pages have no second step. An account with two-step sign-in turned on (`UserManager.GetTwoFactorEnabledAsync`) cannot connect a client. After a correct password it sees a page that says so, and it gets no flow cookie. Use an admin account without two-step sign-in to connect.

The pages are Norwegian when the browser prefers `nb`, `nn` or `no`, and English otherwise.

### Text overrides

A key in `TextOverrides` replaces that text in both languages. Put `no.` or `en.` before the key to replace it in one language only, such as `en.LoginTitle`. `{site}` is the site name, `{minutes}` is Identity's `Lockout.DefaultLockoutTimeSpan` in whole minutes, `{client}` is the client's name and `{host}` is the host the user returns to.

| Key | Norwegian default |
| --- | --- |
| `LoginTitle` | Logg inn på {site} |
| `LoginIntro` | Bruk admin-kontoen din. |
| `LoginEmail` | E-post |
| `LoginPassword` | Passord |
| `LoginButton` | Logg inn |
| `LoginError` | E-posten eller passordet er feil. Prøv igjen. |
| `LoginLocked` | Du har skrevet feil passord for mange ganger. Kontoen er låst i {minutes} minutter. |
| `NotAllowedTitle` | Ingen tilgang |
| `NotAllowed` | Kontoen din kan ikke koble apper til {site}. Logg inn med en annen konto. |
| `TwoFactorNotSupported` | Kontoen din bruker totrinnsinnlogging. Den kan ikke koble apper til {site}. |
| `ConsentTitle` | {client} vil koble seg til {site} |
| `ConsentBody` | {client} kan lese innholdet, lage utkast og endre dem. Den kan ikke publisere eller slette noe. Det gjør du selv i admin. |
| `ConsentBodyReadOnly` | {client} kan lese innholdet. Den kan ikke endre, publisere eller slette noe. |
| `ConsentRedirect` | Etterpå kommer du tilbake til {host}. |
| `ConsentAllow` | Gi tilgang |
| `ConsentCancel` | Avbryt |
| `BadRequestTitle` | Lenken virker ikke |
| `BadRequest` | Gå tilbake til appen, og koble til på nytt. |

`ConsentBodyReadOnly` is shown when the client asks only for `content:read`.
