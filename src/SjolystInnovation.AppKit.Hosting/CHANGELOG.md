# Changelog

## [2.0.3](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Hosting-v2.0.2...SjolystInnovation.AppKit.Hosting-v2.0.3) (2027-01-01)


### Bug Fixes

* **hosting:** poll for the migration lock so a waiting instance holds no snapshot ([#282](https://github.com/sondresjolyst/si-dotnet-packages/issues/282)) ([d4f8b4c](https://github.com/sondresjolyst/si-dotnet-packages/commit/d4f8b4c768d95a36d7bcc7f5540ee5c20ea00646))

## [2.0.2](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Hosting-v2.0.1...SjolystInnovation.AppKit.Hosting-v2.0.2) (2027-01-01)


### Bug Fixes

* **hosting:** migrate under a PostgreSQL advisory lock ([#268](https://github.com/sondresjolyst/si-dotnet-packages/issues/268)) ([4484ca7](https://github.com/sondresjolyst/si-dotnet-packages/commit/4484ca70a0db04e4d7560548670a34e01532ebe2))

## [2.0.1](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Hosting-v2.0.0...SjolystInnovation.AppKit.Hosting-v2.0.1) (2026-12-12)


### Dependencies

* **nuget:** update .net packages to 11.0.1 ([#185](https://github.com/sondresjolyst/si-dotnet-packages/issues/185)) ([d06d182](https://github.com/sondresjolyst/si-dotnet-packages/commit/d06d1828bc3da20cca4f8de9b54ab1bd045afb9b))

## [2.0.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Hosting-v1.1.2...SjolystInnovation.AppKit.Hosting-v2.0.0) (2026-11-22)


### ⚠ BREAKING CHANGES

* **dotnet:** the packages now target net11.0.

### Features

* **auth:** add an opt-in public sign-up ([#150](https://github.com/sondresjolyst/si-dotnet-packages/issues/150)) ([1472990](https://github.com/sondresjolyst/si-dotnet-packages/commit/1472990b649313dc0e46af0cdb3afdd4021e5890))


### Dependencies

* **dotnet:** move to .NET 11 ([#161](https://github.com/sondresjolyst/si-dotnet-packages/issues/161)) ([78c5549](https://github.com/sondresjolyst/si-dotnet-packages/commit/78c554911d31119fe1d2d4450c8dead74496ec24))
* **nuget:** update Microsoft.AspNetCore.Authentication.JwtBearer from 10.0.14 to 10.0.15 ([425dd3b](https://github.com/sondresjolyst/si-dotnet-packages/commit/425dd3bc7d441ea1f855fc8bcaaf5ff5050d76b2))
* **nuget:** update Microsoft.AspNetCore.Identity.EntityFrameworkCore from 10.0.14 to 10.0.15 ([425dd3b](https://github.com/sondresjolyst/si-dotnet-packages/commit/425dd3bc7d441ea1f855fc8bcaaf5ff5050d76b2))
* **nuget:** update Microsoft.AspNetCore.TestHost from 10.0.14 to 10.0.15 ([425dd3b](https://github.com/sondresjolyst/si-dotnet-packages/commit/425dd3bc7d441ea1f855fc8bcaaf5ff5050d76b2))
* **nuget:** update Microsoft.EntityFrameworkCore from 10.0.14 to 10.0.15 ([425dd3b](https://github.com/sondresjolyst/si-dotnet-packages/commit/425dd3bc7d441ea1f855fc8bcaaf5ff5050d76b2))
* **nuget:** update Microsoft.EntityFrameworkCore.InMemory from 10.0.14 to 10.0.15 ([425dd3b](https://github.com/sondresjolyst/si-dotnet-packages/commit/425dd3bc7d441ea1f855fc8bcaaf5ff5050d76b2))
* **nuget:** update Microsoft.EntityFrameworkCore.Relational from 10.0.14 to 10.0.15 ([425dd3b](https://github.com/sondresjolyst/si-dotnet-packages/commit/425dd3bc7d441ea1f855fc8bcaaf5ff5050d76b2))
* **nuget:** update Microsoft.EntityFrameworkCore.Sqlite from 10.0.14 to 10.0.15 ([425dd3b](https://github.com/sondresjolyst/si-dotnet-packages/commit/425dd3bc7d441ea1f855fc8bcaaf5ff5050d76b2))
* **nuget:** update Microsoft.Extensions.Configuration from 10.0.14 to 10.0.15 ([425dd3b](https://github.com/sondresjolyst/si-dotnet-packages/commit/425dd3bc7d441ea1f855fc8bcaaf5ff5050d76b2))
* **nuget:** update Microsoft.Extensions.DependencyInjection from 10.0.14 to 10.0.15 ([425dd3b](https://github.com/sondresjolyst/si-dotnet-packages/commit/425dd3bc7d441ea1f855fc8bcaaf5ff5050d76b2))
* **nuget:** update Microsoft.Extensions.Diagnostics.HealthChecks.EntityFrameworkCore from 10.0.14 to 10.0.15 ([425dd3b](https://github.com/sondresjolyst/si-dotnet-packages/commit/425dd3bc7d441ea1f855fc8bcaaf5ff5050d76b2))
* **nuget:** update Microsoft.Extensions.Hosting from 10.0.14 to 10.0.15 ([425dd3b](https://github.com/sondresjolyst/si-dotnet-packages/commit/425dd3bc7d441ea1f855fc8bcaaf5ff5050d76b2))
* **nuget:** update Microsoft.NET.Test.Sdk from 18.11.0 to 18.12.0 ([425dd3b](https://github.com/sondresjolyst/si-dotnet-packages/commit/425dd3bc7d441ea1f855fc8bcaaf5ff5050d76b2))
* **nuget:** update PuppeteerSharp from 25.15.0 to 25.17.1 ([425dd3b](https://github.com/sondresjolyst/si-dotnet-packages/commit/425dd3bc7d441ea1f855fc8bcaaf5ff5050d76b2))
* **nuget:** update SkiaSharp from 4.155.0 to 4.156.1 ([425dd3b](https://github.com/sondresjolyst/si-dotnet-packages/commit/425dd3bc7d441ea1f855fc8bcaaf5ff5050d76b2))
* **nuget:** update SkiaSharp.NativeAssets.Linux.NoDependencies from 4.155.0 to 4.156.1 ([425dd3b](https://github.com/sondresjolyst/si-dotnet-packages/commit/425dd3bc7d441ea1f855fc8bcaaf5ff5050d76b2))
* **nuget:** update xunit.v3 from 4.0.2 to 4.0.3 ([425dd3b](https://github.com/sondresjolyst/si-dotnet-packages/commit/425dd3bc7d441ea1f855fc8bcaaf5ff5050d76b2))

## [1.1.2](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Hosting-v1.1.1...SjolystInnovation.AppKit.Hosting-v1.1.2) (2026-11-08)


### Dependencies

* **nuget:** update Microsoft.AspNetCore.Authentication.JwtBearer from 10.0.13 to 10.0.14 ([8a335ce](https://github.com/sondresjolyst/si-dotnet-packages/commit/8a335cee5916ea6feb096301c497bc355231481c))
* **nuget:** update Microsoft.AspNetCore.Identity.EntityFrameworkCore from 10.0.13 to 10.0.14 ([8a335ce](https://github.com/sondresjolyst/si-dotnet-packages/commit/8a335cee5916ea6feb096301c497bc355231481c))
* **nuget:** update Microsoft.AspNetCore.TestHost from 10.0.13 to 10.0.14 ([8a335ce](https://github.com/sondresjolyst/si-dotnet-packages/commit/8a335cee5916ea6feb096301c497bc355231481c))
* **nuget:** update Microsoft.EntityFrameworkCore from 10.0.13 to 10.0.14 ([8a335ce](https://github.com/sondresjolyst/si-dotnet-packages/commit/8a335cee5916ea6feb096301c497bc355231481c))
* **nuget:** update Microsoft.EntityFrameworkCore.InMemory from 10.0.13 to 10.0.14 ([8a335ce](https://github.com/sondresjolyst/si-dotnet-packages/commit/8a335cee5916ea6feb096301c497bc355231481c))
* **nuget:** update Microsoft.EntityFrameworkCore.Relational from 10.0.13 to 10.0.14 ([8a335ce](https://github.com/sondresjolyst/si-dotnet-packages/commit/8a335cee5916ea6feb096301c497bc355231481c))
* **nuget:** update Microsoft.EntityFrameworkCore.Sqlite from 10.0.13 to 10.0.14 ([8a335ce](https://github.com/sondresjolyst/si-dotnet-packages/commit/8a335cee5916ea6feb096301c497bc355231481c))
* **nuget:** update Microsoft.Extensions.Configuration from 10.0.13 to 10.0.14 ([8a335ce](https://github.com/sondresjolyst/si-dotnet-packages/commit/8a335cee5916ea6feb096301c497bc355231481c))
* **nuget:** update Microsoft.Extensions.DependencyInjection from 10.0.13 to 10.0.14 ([8a335ce](https://github.com/sondresjolyst/si-dotnet-packages/commit/8a335cee5916ea6feb096301c497bc355231481c))
* **nuget:** update Microsoft.Extensions.Diagnostics.HealthChecks.EntityFrameworkCore from 10.0.13 to 10.0.14 ([8a335ce](https://github.com/sondresjolyst/si-dotnet-packages/commit/8a335cee5916ea6feb096301c497bc355231481c))
* **nuget:** update Microsoft.Extensions.Hosting from 10.0.12 to 10.0.14 ([8a335ce](https://github.com/sondresjolyst/si-dotnet-packages/commit/8a335cee5916ea6feb096301c497bc355231481c))
* **nuget:** update PuppeteerSharp from 25.13.1 to 25.15.0 ([8a335ce](https://github.com/sondresjolyst/si-dotnet-packages/commit/8a335cee5916ea6feb096301c497bc355231481c))
* **nuget:** update SkiaSharp from 4.153.1 to 4.154.0 ([8a335ce](https://github.com/sondresjolyst/si-dotnet-packages/commit/8a335cee5916ea6feb096301c497bc355231481c))
* **nuget:** update SkiaSharp.NativeAssets.Linux.NoDependencies from 4.153.1 to 4.154.0 ([8a335ce](https://github.com/sondresjolyst/si-dotnet-packages/commit/8a335cee5916ea6feb096301c497bc355231481c))

## [1.1.1](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Hosting-v1.1.0...SjolystInnovation.AppKit.Hosting-v1.1.1) (2026-10-25)


### Dependencies

* **nuget:** bump `Microsoft.Extensions.Configuration` from 10.0.12 to 10.0.13 ([#124](https://github.com/sondresjolyst/si-dotnet-packages/issues/124)) ([bf242b7](https://github.com/sondresjolyst/si-dotnet-packages/commit/bf242b78b3ace861d6d6a4cd139c657135206c08))
* **nuget:** Bump Microsoft.AspNetCore.Authentication.JwtBearer and 8 others ([#123](https://github.com/sondresjolyst/si-dotnet-packages/issues/123)) ([6551264](https://github.com/sondresjolyst/si-dotnet-packages/commit/655126460b80d03f3c79634d41a5ddda7784bc3d))
* **nuget:** Bump Microsoft.EntityFrameworkCore.Relational and Microsoft.Extensions.Diagnostics.HealthChecks.EntityFrameworkCore ([#126](https://github.com/sondresjolyst/si-dotnet-packages/issues/126)) ([90d6b39](https://github.com/sondresjolyst/si-dotnet-packages/commit/90d6b39d250c24480be8057690ff28f9b0e1c1d7))

## [1.1.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Hosting-v1.0.3...SjolystInnovation.AppKit.Hosting-v1.1.0) (2026-10-22)


### Features

* **hosting:** add IpTruncator for storing client addresses ([#111](https://github.com/sondresjolyst/si-dotnet-packages/issues/111)) ([3ab6b63](https://github.com/sondresjolyst/si-dotnet-packages/commit/3ab6b6395423c995c4ed70cbad15e1755d374c8b))

## [1.0.3](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Hosting-v1.0.2...SjolystInnovation.AppKit.Hosting-v1.0.3) (2026-10-18)


### Bug Fixes

* **hosting:** give the empty 415 and 405 answers from routing a problem details body ([#87](https://github.com/sondresjolyst/si-dotnet-packages/issues/87)) ([311347f](https://github.com/sondresjolyst/si-dotnet-packages/commit/311347f775909720887ea368743718e563b33ace)), closes [#85](https://github.com/sondresjolyst/si-dotnet-packages/issues/85)

## [1.0.2](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Hosting-v1.0.1...SjolystInnovation.AppKit.Hosting-v1.0.2) (2026-10-18)


### Bug Fixes

* **hosting:** give a minimal API binding failure a problem details body in every environment ([#84](https://github.com/sondresjolyst/si-dotnet-packages/issues/84)) ([979d8ce](https://github.com/sondresjolyst/si-dotnet-packages/commit/979d8ceb390144eaae95490ad80a9e2917777156)), closes [#83](https://github.com/sondresjolyst/si-dotnet-packages/issues/83)

## [1.0.1](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Hosting-v1.0.0...SjolystInnovation.AppKit.Hosting-v1.0.1) (2026-10-18)


### Bug Fixes

* **hosting:** answer unreadable JSON request bodies with 400 instead of 500 ([#79](https://github.com/sondresjolyst/si-dotnet-packages/issues/79)) ([2505d79](https://github.com/sondresjolyst/si-dotnet-packages/commit/2505d798805b9efbb1cc6b0e8c87e5b403663f1c)), closes [#76](https://github.com/sondresjolyst/si-dotnet-packages/issues/76)

## [1.0.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Hosting-v0.3.0...SjolystInnovation.AppKit.Hosting-v1.0.0) (2026-10-17)


### Documentation

* rewrite the Hosting, Vipps and AdminStats READMEs for nuget.org ([#70](https://github.com/sondresjolyst/si-dotnet-packages/issues/70)) ([55dd038](https://github.com/sondresjolyst/si-dotnet-packages/commit/55dd03875742f0ceee65be6ad70f13a84f5ae608))

## [0.3.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Hosting-v0.2.0...SjolystInnovation.AppKit.Hosting-v0.3.0) (2026-10-17)


### Features

* **hosting:** add UseAppKitRequestLogging with log sanitizing ([#54](https://github.com/sondresjolyst/si-dotnet-packages/issues/54)) ([1d7f9bb](https://github.com/sondresjolyst/si-dotnet-packages/commit/1d7f9bb60e11189f4d316d4da6927636cc11349e))

## [0.2.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Hosting-v0.1.0...SjolystInnovation.AppKit.Hosting-v0.2.0) (2026-10-16)


### ⚠ BREAKING CHANGES

* **site-settings:** align SiteSettings, Hosting and Email for 1.0 ([#44](https://github.com/sondresjolyst/si-dotnet-packages/issues/44))

### Features

* **hosting:** add MigrateAppKitDatabaseAsync ([#37](https://github.com/sondresjolyst/si-dotnet-packages/issues/37)) ([10e3a6a](https://github.com/sondresjolyst/si-dotnet-packages/commit/10e3a6ab93b7696530f888d722c8968e8555b648))


### Code Refactoring

* **site-settings:** align SiteSettings, Hosting and Email for 1.0 ([#44](https://github.com/sondresjolyst/si-dotnet-packages/issues/44)) ([b201d6c](https://github.com/sondresjolyst/si-dotnet-packages/commit/b201d6c054c38ad24f80f9a5ec0f965b5a030735))

## 0.1.0 (2026-10-13)


### Features

* **hosting:** add SjolystInnovation.AppKit.Hosting for trusted proxies, rate limiting, security headers and health checks ([#15](https://github.com/sondresjolyst/si-dotnet-packages/issues/15)) ([2244146](https://github.com/sondresjolyst/si-dotnet-packages/commit/22441467ba1d0d43cb96756da9a02246bbf1fbad))
