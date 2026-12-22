# SjolystInnovation.AppKit.Mcp

This package adds an OAuth 2.1 authorization server and an MCP endpoint to an ASP.NET Core Identity app. AI clients such as Claude sign in as an admin user and work with the app's content through MCP tools.

```sh
dotnet add package SjolystInnovation.AppKit.Mcp
```

The package targets .NET 11 (`net11.0`), so your app must target .NET 11 or later.

The package depends on `SjolystInnovation.AppKit.Auth`.

## Setup

The package needs ASP.NET Core Identity for your user type, and its tables in your DbContext.

```csharp
// In OnModelCreating
builder.UseAppKitMcp();
```

Add a migration for the four OpenIddict tables. Then register and map:

```csharp
builder.Services.AddAppKitIdentity<AppUser, AppDbContext>();
builder.Services.AddAppKitMcp<AppUser, AppDbContext>(
    builder.Configuration.GetSection("Mcp"),
    isActive: user => !user.IsDeleted);
builder.Services.AddAppKitMcpServer().WithTools<ContentTools>();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapAppKitMcpOAuth().RequireRateLimiting("mcp-oauth");
app.MapAppKitMcp();
app.MapAppKitMcpConnections();
```

`isActive` is optional and means the same as in `AddAppKitJwtBearer`: it returns false for a user who may no longer use the app.

`AddAppKitMcp` leaves the default authentication schemes as they are, so the app's own JWT bearer stays the default. Every MCP route and policy names its own scheme.

Behind a proxy that ends TLS, call `UseForwardedHeaders` before `UseAuthentication`, with the proxy trusted. Without it the app sees http and the wrong host, so the protected resource metadata answers 404, and outside development OpenIddict refuses the OAuth requests because they do not look like https.

Call `AddAppKitAccounts` and `AddAppKitMcp` with the same `TContext`. The account deletion then removes the MCP connections in its own transaction. With two contexts, the removal is not part of that transaction.

## Options

`AppKitMcpOptions` holds the settings. The client and redirect allowlists start empty, so no client can sign in until your app adds one.

| Option | Meaning |
| --- | --- |
| `Issuer` | The public base URL of the authorization server. |
| `ResourceUrl` | The public URL of the MCP endpoint. It must be https outside development. |
| `RequiredRole` | The role a user needs to sign in through the server. Must be empty when `AllowAnyActiveUser` is true. |
| `AllowAnyActiveUser` | Lets every user who passes `isActive` connect, with no role. Defaults to false. Set it in code only. `AddAppKitMcp` resets a value from configuration to false, and start-up fails without `isActive`. |
| `PasswordSignIn` | Whether the login page has the email and password form. Defaults to true. |
| `ExternalProviders` | Names of the external sign-in providers the login page offers, such as `github`. Empty by default. With `PasswordSignIn` off, name at least one. |
| `Language` | `en` or `no` fixes the language of the sign-in and consent pages. Defaults to null, so the browser decides. |
| `AllowedClientHosts` | Hosts of client metadata documents that may identify a client. |
| `AllowedRedirectUris` | Redirect URIs that may receive a code. Each must be https or loopback, with no fragment. A loopback http entry matches any port, see below. |
| `AccessTokenLifetime` | Defaults to one hour. |
| `RefreshTokenLifetime` | Defaults to 30 days. |
| `StoredClientGrace` | How long a stored client may still refresh while its metadata document cannot be loaded. Defaults to 24 hours. |
| `SigningCertificate`, `EncryptionCertificate` | Base64 PFX certificates. Both are required outside development. |
| `SiteName` | The site name on the sign-in and consent pages. Defaults to the issuer's host. |
| `LoginPath`, `ConsentPath` | Paths of the sign-in and consent pages. `ConsentPath` must be under `/oauth/`. Neither may be at or under `/oauth/external`. |
| `TextOverrides` | Replaces the text on those pages. See below. |

`AppKitMcpOptions.Validate` returns a list of problems, or an empty list when the options are valid.

## Sign-in and consent

`MapAppKitMcpOAuth` maps the authorize endpoint and two server-rendered pages:

- `LoginPath` (default `/oauth/login`): the user signs in with email and password, or with a provider in `ExternalProviders`. Identity's lockout rules apply. Only a user with `RequiredRole` may go on, unless `AllowAnyActiveUser` is set. With `PasswordSignIn` off, the page has no form and the POST is not mapped.
- `ConsentPath` (default `/oauth/consent`): the user sees which client wants to connect and where the answer goes, and approves or cancels. Each approval belongs to one connection per client and scope set. Approving the same scopes again keeps the existing connection. Approving other scopes, such as only `content:read` after `content:read content:write`, adds a separate connection, and each can be removed on its own.

An app without roles sets `AllowAnyActiveUser` in code and passes an `isActive` to `AddAppKitMcp`. That check then decides alone who may connect, here and on every later check.

```csharp
builder.Services.AddAppKitMcp<User, AppDbContext>(
    builder.Configuration.GetSection("Mcp"),
    o => o.AllowAnyActiveUser = true,
    isActive: u => u.IsOwner);
```

The login page then still says "Use your admin account." by default. Replace it with the `LoginIntro` key in `TextOverrides`.

A lockout after wrong passwords blocks only sign-in on the login page, with a password or a provider. It does not end connections the user has already approved, so no one can cut a connection by locking the account from outside. The consent page, the token endpoint and the MCP endpoint refuse a locked out user only when the lockout ends at `DateTimeOffset.MaxValue`, which AppKit's account deletion sets. An app that deactivates users with a lockout must use that value too.

Between the two, the cookie scheme `AppKitMcp.Flow` holds the user id and security stamp for 15 minutes. It is sent only to paths under `/oauth`. Both forms have antiforgery tokens. Call `MapAppKitMcpOAuth` after `UseAuthentication()`.

`MapAppKitMcpOAuth` returns the group that holds the authorize endpoint, both pages and the external sign-in routes. The group allows anonymous users, so a fallback authorization policy does not block them. Add conventions to it, such as rate limiting:

```csharp
app.MapAppKitMcpOAuth().RequireRateLimiting("mcp-oauth");
```

OpenIddict answers `/oauth/token` and the metadata endpoints inside `UseAuthentication()`, before endpoint routing runs them. A convention on the group does not reach them. `RequireRateLimiting` on the group covers the sign-in page, the consent page, the authorize endpoint and the external sign-in routes, and only when `UseRateLimiter()` runs before `UseAuthentication()`. To limit `/oauth/token`, add a rate limiter rule that matches on the request path.

A request must ask for `content:read`, because the MCP endpoint needs it. A request without it is refused with `invalid_scope`, even when it asks for `content:write`.

### External providers

The login page shows one link per provider in `ExternalProviders`, above the password form when both show. Each provider needs an `IAppKitExternalSignIn<TUser>` and an `IAppKitExternalAuthorizeUrl` with the same `Provider`, or `MapAppKitMcpOAuth` throws. AppKit.GitHub registers both:

```csharp
builder.Services.AddAppKitGitHubSignIn(builder.Configuration.GetSection("GitHub"), User.FromGitHub);
builder.Services.AddAppKitMcp<User, AppDbContext>(builder.Configuration.GetSection("Mcp"), o =>
{
    o.PasswordSignIn = false;
    o.ExternalProviders.Add(GitHubSignIn.ProviderName);
}, isActive: IsActive);
```

`MapAppKitMcpOAuth` then maps two routes in its group:

- `GET /oauth/external/{provider}`: sends the user to the provider with a new state and an S256 code challenge.
- `GET /oauth/external/{provider}/callback`: the provider sends the user back here. Register `{issuer origin}{PathBase}/oauth/external/{provider}/callback` as the callback URL with the provider.

A provider not in `ExternalProviders` answers 404. The state, the code verifier and the return URL wait in the cookie `.AppKitMcp.External` for 10 minutes, protected with Data Protection. It is HttpOnly, SameSite Lax, Secure outside development and on https in development, and sent only to paths under `/oauth/external`. The callback removes it, so a state works once. A wrong, missing or expired state gets the bad request page, and the provider never sees the code. The callback then checks the user: no lockout of any kind, `SignInManager.CanSignInAsync` allows the sign-in, the user is active and has `RequiredRole` unless `AllowAnyActiveUser` is set. Only then does it run the provider's completion. A refused user sees the no access page. When the user cancels at the provider, or the provider or the completion fails, the login page shows again with `ExternalFailed`. After a sign-in the flow cookie is set and the consent page follows as with a password.

In the rate limit rules of AppKit.Hosting, the endpoint `GET:/oauth/external/*` covers both routes.

### Two-step sign-in

The password sign-in has no second step. An account with two-step sign-in turned on (`UserManager.GetTwoFactorEnabledAsync`) cannot connect a client with its password. After a correct password it sees a page that says so, and it gets no flow cookie. Such an account can still connect through an external provider. The provider then does the sign-in, with its own second step if it has one.

The pages are Norwegian when the browser prefers `nb`, `nn` or `no`, and English otherwise. Set `Language` to `en` or `no` to use one language whatever the browser prefers.

### Text overrides

A key in `TextOverrides` replaces that text in both languages. Put `no.` or `en.` before the key to replace it in one language only, such as `en.LoginTitle`. `{site}` is the site name, `{minutes}` is Identity's `Lockout.DefaultLockoutTimeSpan` rounded up to whole minutes, at least 1, `{client}` is the client's name, `{host}` is the host the user returns to and `{provider}` is the provider's display name, such as GitHub.

| Key | Norwegian default |
| --- | --- |
| `LoginTitle` | Logg inn på {site} |
| `LoginIntro` | Bruk admin-kontoen din. |
| `LoginEmail` | E-post |
| `LoginPassword` | Passord |
| `LoginButton` | Logg inn |
| `LoginError` | E-posten eller passordet er feil. Prøv igjen. |
| `LoginLocked` | Du har skrevet feil passord for mange ganger. Kontoen er låst i {minutes} minutter. |
| `LoginLockedOneMinute` | Du har skrevet feil passord for mange ganger. Kontoen er låst i 1 minutt. |
| `ExternalButton` | Logg inn med {provider} |
| `ExternalFailed` | Innloggingen med {provider} ble avbrutt eller virket ikke. Prøv igjen. |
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

`ConsentBodyReadOnly` is shown when the client asks only for `content:read`. `LoginLockedOneMinute` replaces `LoginLocked` when the lockout is one minute.

## Configuration

The options bind from the section passed to `AddAppKitMcp`, usually `Mcp`. As environment variables, use a double underscore, such as `Mcp__Issuer`.

| Key | Example |
| --- | --- |
| `Mcp:Issuer` | `https://api.example.com` |
| `Mcp:ResourceUrl` | `https://api.example.com/mcp` |
| `Mcp:RequiredRole` | `Admin` |
| `Mcp:AllowedClientHosts:0` | `claude.ai` |
| `Mcp:AllowedRedirectUris:0` | `https://claude.ai/api/mcp/auth_callback` |
| `Mcp:SigningCertificate` | A base64 PFX, see below. |
| `Mcp:EncryptionCertificate` | A base64 PFX, see below. |
| `Mcp:SiteName` | `Example` |

`ResourceUrl` must be written exactly as users enter it in their AI client, in canonical form (lower-case host, a path). The issuer is published with a trailing slash, such as `https://api.example.com/`.

### Allowed clients

The allowlists ship empty. To let Claude connect, add:

| Key | Value |
| --- | --- |
| `AllowedClientHosts` | `claude.ai` |
| `AllowedRedirectUris` | `https://claude.ai/api/mcp/auth_callback` |

ChatGPT is not enabled by default. Its values, for an app that wants it:

| Key | Value |
| --- | --- |
| `AllowedClientHosts` | `chatgpt.com` |
| `AllowedRedirectUris` | `https://chatgpt.com/connector_platform_oauth_redirect` |

Claude Code is not enabled by default either. Its client metadata document is on `claude.ai`, so the host is the same as Claude's. It signs in through a local callback, so it needs two more redirect URIs:

| Key | Value |
| --- | --- |
| `AllowedClientHosts` | `claude.ai` |
| `AllowedRedirectUris` | `http://localhost/callback` and `http://127.0.0.1/callback` |

A user adds the server with `claude mcp add --transport http <name> <url>`, where the URL is `ResourceUrl`. Then they run `/mcp` in Claude Code and choose the server to sign in. The browser then opens the login and consent pages of this server.

#### Loopback redirects

Claude Code listens for the callback on a random port, such as `http://localhost:53123/callback`. RFC 8252 section 7.3 says the server must accept any port for such a redirect. So a redirect URI matches an allowed or registered one that differs only in the port when both are loopback http URIs: the scheme is `http`, the host is `localhost`, `127.0.0.1` or `[::1]`, and the path and query are the same. Other addresses in 127.0.0.0/8 are not treated as loopback. Each host matches only itself, so `localhost` does not match `127.0.0.1`. An allowlist entry with a port, such as `http://localhost:6274/callback`, also matches any port, as RFC 8252 asks. Every https URI and every other http URI must match exactly, port included. The token request must repeat the redirect URI of the authorize request exactly, port included.

### Certificates

Outside development the server needs two RSA certificates, one to sign tokens and one to encrypt codes and refresh tokens. Each is a PFX with no password, stored base64-encoded. Make each one like this, once with `signing` and once with `encryption`:

```sh
openssl req -x509 -newkey rsa:2048 -nodes -days 3650 -subj "/CN=mcp-signing" -keyout signing.key -out signing.crt
openssl pkcs12 -export -inkey signing.key -in signing.crt -out signing.pfx -passout pass:
base64 -w0 signing.pfx
```

Put the output in `Mcp:SigningCertificate` or `Mcp:EncryptionCertificate` as a secret, and delete the key files. Changing the signing certificate ends every access token, and changing the encryption certificate ends every refresh token. Development uses keys made at start-up.

## MCP endpoint

`AddAppKitMcpServer` registers the MCP server with the stateless Streamable HTTP transport and the authorization filters. Add your tools to the builder it returns. `MapAppKitMcp(path = "/mcp")` maps the endpoint. The path must be the path of `ResourceUrl`.

The server announces itself by `SiteName`, or by the issuer's host when `SiteName` is not set. With `SiteName` set to `Altinnendata` it sends:

| Field | Value |
| --- | --- |
| `serverInfo.name` | `altinnendata`, a slug of the site name |
| `serverInfo.title` | `Altinnendata` |
| `serverInfo.description` | `Content tools for Altinnendata.` |
| `instructions` | `Tools for the content of Altinnendata.` |

Change any of them with `AddAppKitMcpServer(o => ...)`, which runs after these defaults. The defaults replace the server info and instructions from any `Configure<McpServerOptions>` registered before `AddAppKitMcpServer`, so set them in this callback:

```csharp
builder.Services.AddAppKitMcpServer(o => o.ServerInstructions = "Content tools for Example. Drafts are never published.")
    .WithTools<ContentTools>();
```

The name Claude lists a connector under is the one given when it is added: the name in the custom connector dialog in claude.ai, or `<name>` in `claude mcp add` for Claude Code. When the user leaves it to Claude, the name may come from the server's host instead, such as "Example MCP" for a server on `api.prod.example.com`. The user can rename the connector in Claude's connector settings. `serverInfo.title` is the server's own display name for clients that show it, and Claude reads `instructions` as guidance for using the tools.

A request to the endpoint needs an access token from this server:

- The token must be valid, signed by this server, and its audience must be `ResourceUrl`. The app's own JWTs are refused.
- The token and its connection must not be revoked. This is checked in the database on every request, so a revoke takes effect at once.
- The token must have `content:read`, or the answer is 403.
- The user must still exist, not be locked out for good, be active and have `RequiredRole` unless `AllowAnyActiveUser` is set, and the security stamp must not have changed since the connection was approved. The access token holds a SHA-256 hash of the stamp, not the stamp. This check is cached for one minute per user, so a removed role, a deactivated account or a password change stops the token within a minute.

Without a valid token the answer is 401 with `WWW-Authenticate: Bearer resource_metadata="<resource origin>/.well-known/oauth-protected-resource<resource path>"`. That document (RFC 9728) has `resource` equal to `ResourceUrl` and one `authorization_servers` entry equal to the issuer.

The policies in `AppKitMcpPolicies` are for tools:

| Policy | Needs |
| --- | --- |
| `AppKitMcpPolicies.Endpoint` (`AppKitMcp`) | `content:read`. The endpoint uses it. |
| `AppKitMcpPolicies.Read` (`AppKitMcp.Read`) | `content:read` |
| `AppKitMcpPolicies.Write` (`AppKitMcp.Write`) | `content:write` |

```csharp
[McpServerToolType]
public sealed class ContentTools
{
    [McpServerTool, Authorize(Policy = AppKitMcpPolicies.Write)]
    public static Task<string> CreateDraft(string title) => ...;
}
```

A tool the token may not use is left out of the tool list and refused when called.

## Connections API

`MapAppKitMcpConnections(prefix = "/api/mcp/connections", configure)` lets a signed-in user see and remove the clients connected to their own account, and find the MCP address.

- `GET` returns `[{ id, clientName, clientHost, createdAt, lastUsedAt, scopes }]`, newest first. `clientHost` is the host of the client's metadata document URL, such as `claude.ai`. `lastUsedAt` is when the newest token for the connection was issued, or null. `scopes` holds the scopes the user granted, sorted, such as `["content:read", "content:write"]`. A client the user approved with two different scope sets shows as two connections.
- `DELETE {id}` revokes the connection and all its tokens and answers 204. Other connections of the same client keep working. The client's next MCP request with a token of the revoked connection gets 401, and its refresh token is refused. Another user's connection, an unknown id and a revoked connection all give 404. If the connection changes at the same moment and the revoke cannot be saved, even after one retry, the answer is 409 and the client may try again.
- `GET server` returns `{ resourceUrl, name }`: `ResourceUrl`, the address a user adds to an AI client, and `SiteName`, or the issuer's host when it is not set. An admin app can show these instead of deriving the address from its own API URL, which matters when the MCP endpoint is on another host.

All three use the policy `Admin` and the scheme `Bearer` (AppKit's `AddAppKitJwtBearer`) by default. Change them with `o.Policy` and `o.AuthenticationScheme`. MCP access tokens are not accepted here.

## Account deletion and cleanup

`AddAppKitMcp` registers an `IAccountDataEraser<TUser>`. When AppKit's account deletion runs, it deletes the user's tokens and connections in the same transaction, so a deleted account's clients stop working at once.

A hosted service prunes tokens and connections that are expired, revoked or no longer valid and older than 14 days. It runs when the app starts and once a day after that.
