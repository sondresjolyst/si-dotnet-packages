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
| `LoginPath`, `ConsentPath` | Paths of the sign-in and consent pages. |
| `TextOverrides` | Replaces the text on those pages. |

`AppKitMcpOptions.Validate` returns a list of problems, or an empty list when the options are valid.
