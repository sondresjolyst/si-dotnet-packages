# Changelog

## [2.1.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Email-v2.0.0...SjolystInnovation.AppKit.Email-v2.1.0) (2026-12-31)


### Features

* **email:** add per-message tags and headers, refusal status and a sent email lookup ([#261](https://github.com/sondresjolyst/si-dotnet-packages/issues/261)) ([23a3d9a](https://github.com/sondresjolyst/si-dotnet-packages/commit/23a3d9ab3ead756c1bbd9a8b5f162a8f7090ce8b)), closes [#194](https://github.com/sondresjolyst/si-dotnet-packages/issues/194)

## [2.0.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Email-v1.3.1...SjolystInnovation.AppKit.Email-v2.0.0) (2026-11-22)


### ⚠ BREAKING CHANGES

* **dotnet:** the packages now target net11.0.

### Dependencies

* **dotnet:** move to .NET 11 ([#161](https://github.com/sondresjolyst/si-dotnet-packages/issues/161)) ([78c5549](https://github.com/sondresjolyst/si-dotnet-packages/commit/78c554911d31119fe1d2d4450c8dead74496ec24))

## [1.3.1](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Email-v1.3.0...SjolystInnovation.AppKit.Email-v1.3.1) (2026-10-25)


### Dependencies

* **nuget:** bump `Microsoft.Extensions.Configuration` from 10.0.12 to 10.0.13 ([#124](https://github.com/sondresjolyst/si-dotnet-packages/issues/124)) ([bf242b7](https://github.com/sondresjolyst/si-dotnet-packages/commit/bf242b78b3ace861d6d6a4cd139c657135206c08))
* **nuget:** Bump Microsoft.AspNetCore.Authentication.JwtBearer and 8 others ([#123](https://github.com/sondresjolyst/si-dotnet-packages/issues/123)) ([6551264](https://github.com/sondresjolyst/si-dotnet-packages/commit/655126460b80d03f3c79634d41a5ddda7784bc3d))

## [1.3.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Email-v1.2.0...SjolystInnovation.AppKit.Email-v1.3.0) (2026-10-22)


### Features

* **email:** add a single address check and a receipt gate ([#112](https://github.com/sondresjolyst/si-dotnet-packages/issues/112)) ([9efa3f2](https://github.com/sondresjolyst/si-dotnet-packages/commit/9efa3f209fbcfa44218239ba1bfe0e5ad3b31ef6))

## [1.2.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Email-v1.1.0...SjolystInnovation.AppKit.Email-v1.2.0) (2026-10-20)


### Features

* **email:** add a branded email layout with the company details and render the auth emails through it ([#109](https://github.com/sondresjolyst/si-dotnet-packages/issues/109)) ([c210c2b](https://github.com/sondresjolyst/si-dotnet-packages/commit/c210c2bde09790aea661d99269aacf3875bda70d)), closes [#104](https://github.com/sondresjolyst/si-dotnet-packages/issues/104)

## [1.1.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Email-v1.0.1...SjolystInnovation.AppKit.Email-v1.1.0) (2026-10-18)


### Features

* **email:** add Tag and Sandbox options to Brevo ([#93](https://github.com/sondresjolyst/si-dotnet-packages/issues/93)) ([8cbc157](https://github.com/sondresjolyst/si-dotnet-packages/commit/8cbc1578b3a6e815928b2c621cbe70032b320ab5))

## [1.0.1](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Email-v1.0.0...SjolystInnovation.AppKit.Email-v1.0.1) (2026-10-18)


### Bug Fixes

* **email:** refuse more days than the provider reports on as a validation problem in MapAppKitEmailStats ([#82](https://github.com/sondresjolyst/si-dotnet-packages/issues/82)) ([05b1e9f](https://github.com/sondresjolyst/si-dotnet-packages/commit/05b1e9fc4144d6f94084f24944aac82bfa7290bb)), closes [#81](https://github.com/sondresjolyst/si-dotnet-packages/issues/81)

## [1.0.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Email-v0.2.0...SjolystInnovation.AppKit.Email-v1.0.0) (2026-10-17)


### Features

* **email:** add MapAppKitEmailStats for the admin email stats ([#65](https://github.com/sondresjolyst/si-dotnet-packages/issues/65)) ([e9c1bad](https://github.com/sondresjolyst/si-dotnet-packages/commit/e9c1bad70657b598b793fbd82fe48e29eab0b089))

## [0.2.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Email-v0.1.0...SjolystInnovation.AppKit.Email-v0.2.0) (2026-10-16)


### ⚠ BREAKING CHANGES

* **site-settings:** align SiteSettings, Hosting and Email for 1.0 ([#44](https://github.com/sondresjolyst/si-dotnet-packages/issues/44))

### Code Refactoring

* **site-settings:** align SiteSettings, Hosting and Email for 1.0 ([#44](https://github.com/sondresjolyst/si-dotnet-packages/issues/44)) ([b201d6c](https://github.com/sondresjolyst/si-dotnet-packages/commit/b201d6c054c38ad24f80f9a5ec0f965b5a030735))

## 0.1.0 (2026-10-13)


### Features

* **email:** add SjolystInnovation.AppKit.Email for transactional email through Brevo ([#19](https://github.com/sondresjolyst/si-dotnet-packages/issues/19)) ([cec1e6c](https://github.com/sondresjolyst/si-dotnet-packages/commit/cec1e6c10f6df75b19859dd998658ce693cd7f51))
