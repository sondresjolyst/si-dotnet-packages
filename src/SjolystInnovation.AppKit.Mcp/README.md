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

The pages are Norwegian when the browser prefers `nb`, `nn` or `no`, and English otherwise.

### Text overrides

A key in `TextOverrides` replaces that text in both languages. Put `no.` or `en.` before the key to replace it in one language only, such as `en.LoginTitle`. `{client}`, `{site}` and `{host}` are filled in where the table shows them.

| Key | Norwegian default |
| --- | --- |
| `LoginTitle` | Logg inn for å koble til |
| `LoginEmail` | E-post |
| `LoginPassword` | Passord |
| `LoginButton` | Logg inn |
| `LoginError` | Feil e-post eller passord. |
| `LoginLocked` | Kontoen er låst en stund etter for mange forsøk. Prøv igjen senere. |
| `NotAllowedTitle` | Ingen tilgang |
| `NotAllowed` | Denne kontoen har ikke tilgang til å koble til. |
| `ConsentTitle` | {client} vil koble seg til {site} |
| `ConsentBody` | Den får lese innholdet og lage og endre utkast. Den kan ikke publisere eller slette noe. |
| `ConsentBodyReadOnly` | Den får lese innholdet. Den kan ikke endre, publisere eller slette noe. |
| `ConsentRedirect` | Du sendes tilbake til {host}. |
| `ConsentAllow` | Gi tilgang |
| `ConsentCancel` | Avbryt |
| `BadRequestTitle` | Lenken virker ikke |
| `BadRequest` | Start tilkoblingen på nytt fra appen du vil koble til. |

`ConsentBodyReadOnly` is shown when the client asks only for `content:read`.
