# Changelog

## [2.5.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v2.4.0...SjolystInnovation.AppKit.Auth-v2.5.0) (2026-12-22)


### Features

* **auth:** share external sign-in user checks with AppKit.Mcp ([#216](https://github.com/sondresjolyst/si-dotnet-packages/issues/216)) ([2ed265a](https://github.com/sondresjolyst/si-dotnet-packages/commit/2ed265abf30e8ecf8a4f1e8144a4e9b4624393b2)), closes [#207](https://github.com/sondresjolyst/si-dotnet-packages/issues/207)

## [2.4.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v2.3.0...SjolystInnovation.AppKit.Auth-v2.4.0) (2026-12-22)


### Features

* **auth:** add the external authorize url contract ([6036e32](https://github.com/sondresjolyst/si-dotnet-packages/commit/6036e32aadd89cdc97608db3ed5b533fa62f2465))
* **github:** build the github authorize url ([6036e32](https://github.com/sondresjolyst/si-dotnet-packages/commit/6036e32aadd89cdc97608db3ed5b533fa62f2465))
* **mcp:** sign in through external providers on the login page ([6036e32](https://github.com/sondresjolyst/si-dotnet-packages/commit/6036e32aadd89cdc97608db3ed5b533fa62f2465))

## [2.3.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v2.2.1...SjolystInnovation.AppKit.Auth-v2.3.0) (2026-12-21)


### Features

* **auth:** add external sign-in with a github provider ([#204](https://github.com/sondresjolyst/si-dotnet-packages/issues/204)) ([7818558](https://github.com/sondresjolyst/si-dotnet-packages/commit/7818558a256456e136e8213e7fdab2e1d40469af))

## [2.2.1](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v2.2.0...SjolystInnovation.AppKit.Auth-v2.2.1) (2026-12-13)


### Dependencies

* **nuget:** update PuppeteerSharp from 25.18.1 to 25.19.0 ([69ffcfe](https://github.com/sondresjolyst/si-dotnet-packages/commit/69ffcfe6b975707e5586c0bd3dfef32671230061))
* **nuget:** update SkiaSharp from 4.158.0 to 4.159.0 ([69ffcfe](https://github.com/sondresjolyst/si-dotnet-packages/commit/69ffcfe6b975707e5586c0bd3dfef32671230061))
* **nuget:** update SkiaSharp.NativeAssets.Linux.NoDependencies from 4.158.0 to 4.159.0 ([69ffcfe](https://github.com/sondresjolyst/si-dotnet-packages/commit/69ffcfe6b975707e5586c0bd3dfef32671230061))
* **nuget:** update System.IdentityModel.Tokens.Jwt from 8.23.0 to 8.25.0 ([69ffcfe](https://github.com/sondresjolyst/si-dotnet-packages/commit/69ffcfe6b975707e5586c0bd3dfef32671230061))
* **nuget:** update xunit.v3 from 4.0.3 to 4.0.4 ([69ffcfe](https://github.com/sondresjolyst/si-dotnet-packages/commit/69ffcfe6b975707e5586c0bd3dfef32671230061))

## [2.2.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v2.1.0...SjolystInnovation.AppKit.Auth-v2.2.0) (2026-12-12)


### Features

* **appkit:** add pending consent check and replica safe seed helpers ([#184](https://github.com/sondresjolyst/si-dotnet-packages/issues/184)) ([eea4e05](https://github.com/sondresjolyst/si-dotnet-packages/commit/eea4e05bb22ec1fad267a8b8bf570835d483ee54))


### Bug Fixes

* **auth:** refresh the cached user check when the password changes ([#175](https://github.com/sondresjolyst/si-dotnet-packages/issues/175)) ([0e95d8a](https://github.com/sondresjolyst/si-dotnet-packages/commit/0e95d8a7e215d8f73a36d1c53d41dc1f10b4ced1))


### Dependencies

* **nuget:** update .net packages to 11.0.1 ([#185](https://github.com/sondresjolyst/si-dotnet-packages/issues/185)) ([d06d182](https://github.com/sondresjolyst/si-dotnet-packages/commit/d06d1828bc3da20cca4f8de9b54ab1bd045afb9b))

## [2.1.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v2.0.0...SjolystInnovation.AppKit.Auth-v2.1.0) (2026-11-23)


### Features

* **auth:** accept further documents such as a privacy policy at sign-up ([#170](https://github.com/sondresjolyst/si-dotnet-packages/issues/170)) ([50d2137](https://github.com/sondresjolyst/si-dotnet-packages/commit/50d2137fd65d191320ce574f509764719bdb935e))
* **auth:** let the reset and invite emails carry the code alone with SetPasswordInApp ([#174](https://github.com/sondresjolyst/si-dotnet-packages/issues/174)) ([9abf839](https://github.com/sondresjolyst/si-dotnet-packages/commit/9abf839e18a2190d07f733c55aeb934e7b867fd8))
* **auth:** let the sign-up require a user name with a minimum and maximum length ([#171](https://github.com/sondresjolyst/si-dotnet-packages/issues/171)) ([ce59fc6](https://github.com/sondresjolyst/si-dotnet-packages/commit/ce59fc690ddc8852f3cd7250e98f43ac3dbb52a9))
* **auth:** let the sign-up verify an email with the code alone through VerifyInApp ([#173](https://github.com/sondresjolyst/si-dotnet-packages/issues/173)) ([7356ead](https://github.com/sondresjolyst/si-dotnet-packages/commit/7356ead55907c0c94d562d9ae05e24740f86b1d6))

## [2.0.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v1.1.2...SjolystInnovation.AppKit.Auth-v2.0.0) (2026-11-22)


### ⚠ BREAKING CHANGES

* **dotnet:** the packages now target net11.0.

### Features

* **auth:** add an opt-in public sign-up ([#150](https://github.com/sondresjolyst/si-dotnet-packages/issues/150)) ([1472990](https://github.com/sondresjolyst/si-dotnet-packages/commit/1472990b649313dc0e46af0cdb3afdd4021e5890))


### Bug Fixes

* **auth:** answer a conflict when a reset code check cannot be saved ([#149](https://github.com/sondresjolyst/si-dotnet-packages/issues/149)) ([c182ab0](https://github.com/sondresjolyst/si-dotnet-packages/commit/c182ab0feb8bd9d0646b8fe3fe3874daca8ce5a2))
* **auth:** end every session when a password reset cannot be completed ([#163](https://github.com/sondresjolyst/si-dotnet-packages/issues/163)) ([614c267](https://github.com/sondresjolyst/si-dotnet-packages/commit/614c267ca18503424ce4cf2b05adbe9a3f9bbe71))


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

## [1.1.2](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v1.1.1...SjolystInnovation.AppKit.Auth-v1.1.2) (2026-11-08)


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

## [1.1.1](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v1.1.0...SjolystInnovation.AppKit.Auth-v1.1.1) (2026-10-25)


### Dependencies

* **nuget:** bump `Microsoft.Extensions.Configuration` from 10.0.12 to 10.0.13 ([#124](https://github.com/sondresjolyst/si-dotnet-packages/issues/124)) ([bf242b7](https://github.com/sondresjolyst/si-dotnet-packages/commit/bf242b78b3ace861d6d6a4cd139c657135206c08))
* **nuget:** Bump Microsoft.AspNetCore.Authentication.JwtBearer and 8 others ([#123](https://github.com/sondresjolyst/si-dotnet-packages/issues/123)) ([6551264](https://github.com/sondresjolyst/si-dotnet-packages/commit/655126460b80d03f3c79634d41a5ddda7784bc3d))
* **nuget:** Bump Microsoft.AspNetCore.Authentication.JwtBearer and 8 others ([#131](https://github.com/sondresjolyst/si-dotnet-packages/issues/131)) ([12d946b](https://github.com/sondresjolyst/si-dotnet-packages/commit/12d946b49cfb8c80001722dce4f8508f50d0a472))

## [1.1.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v1.0.1...SjolystInnovation.AppKit.Auth-v1.1.0) (2026-10-20)


### Features

* **email:** add a branded email layout with the company details and render the auth emails through it ([#109](https://github.com/sondresjolyst/si-dotnet-packages/issues/109)) ([c210c2b](https://github.com/sondresjolyst/si-dotnet-packages/commit/c210c2bde09790aea661d99269aacf3875bda70d)), closes [#104](https://github.com/sondresjolyst/si-dotnet-packages/issues/104)

## [1.0.1](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v1.0.0...SjolystInnovation.AppKit.Auth-v1.0.1) (2026-10-17)


### Bug Fixes

* **auth:** write MVA after the organization number in English emails too ([#73](https://github.com/sondresjolyst/si-dotnet-packages/issues/73)) ([a2ea028](https://github.com/sondresjolyst/si-dotnet-packages/commit/a2ea0283cb71db354b81d7e6f225f76079966502))

## [1.0.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v0.9.0...SjolystInnovation.AppKit.Auth-v1.0.0) (2026-10-17)


### ⚠ BREAKING CHANGES

* **auth:** add a stable code to every error of the auth, account and user admin endpoints ([#63](https://github.com/sondresjolyst/si-dotnet-packages/issues/63))
* **auth:** format the org number line of the auth emails in the email's language ([#62](https://github.com/sondresjolyst/si-dotnet-packages/issues/62))
* **auth:** make the refresh token service and the reset code helpers internal ([#61](https://github.com/sondresjolyst/si-dotnet-packages/issues/61))

### Features

* **auth:** add a stable code to every error of the auth, account and user admin endpoints ([#63](https://github.com/sondresjolyst/si-dotnet-packages/issues/63)) ([d7b2e8d](https://github.com/sondresjolyst/si-dotnet-packages/commit/d7b2e8d43a9ed1a526665b945accf1cd7eb49698))
* **auth:** add GET roles to MapAppKitUserAdmin ([#64](https://github.com/sondresjolyst/si-dotnet-packages/issues/64)) ([1ec7e51](https://github.com/sondresjolyst/si-dotnet-packages/commit/1ec7e51c46819e5ed5ae335dc8ab55c528e92bdc))
* **auth:** format the org number line of the auth emails in the email's language ([#62](https://github.com/sondresjolyst/si-dotnet-packages/issues/62)) ([6ce6cfb](https://github.com/sondresjolyst/si-dotnet-packages/commit/6ce6cfb9a7935236c2db2c747c1b90a365dbcdc4))


### Code Refactoring

* **auth:** make the refresh token service and the reset code helpers internal ([#61](https://github.com/sondresjolyst/si-dotnet-packages/issues/61)) ([a28d0c7](https://github.com/sondresjolyst/si-dotnet-packages/commit/a28d0c775d023a58a4386a602885a8b22c10497c))

## [0.9.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v0.8.0...SjolystInnovation.AppKit.Auth-v0.9.0) (2026-10-16)


### ⚠ BREAKING CHANGES

* **auth:** one admin role setting and aligned names for 1.0 ([#45](https://github.com/sondresjolyst/si-dotnet-packages/issues/45))

### Features

* **auth:** add claims helpers and SeedAppKitRolesAsync ([#36](https://github.com/sondresjolyst/si-dotnet-packages/issues/36)) ([f943397](https://github.com/sondresjolyst/si-dotnet-packages/commit/f9433970d82f3576444bcd6967cc046a8e0048d1))


### Code Refactoring

* **auth:** one admin role setting and aligned names for 1.0 ([#45](https://github.com/sondresjolyst/si-dotnet-packages/issues/45)) ([47115d8](https://github.com/sondresjolyst/si-dotnet-packages/commit/47115d850d9237fd68d0616eabdd2221be2d6933))

## [0.8.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v0.7.0...SjolystInnovation.AppKit.Auth-v0.8.0) (2026-10-14)


### Features

* **auth:** run IUserRolesChangedHandler after role changes and apply them at once ([#29](https://github.com/sondresjolyst/si-dotnet-packages/issues/29)) ([3594e6f](https://github.com/sondresjolyst/si-dotnet-packages/commit/3594e6f3a4753703125151bab3b8512158dbb211))

## [0.7.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v0.6.0...SjolystInnovation.AppKit.Auth-v0.7.0) (2026-10-14)


### Features

* **auth:** add shared reset, invite and verification emails with AddAppKitAuthEmails ([#27](https://github.com/sondresjolyst/si-dotnet-packages/issues/27)) ([ec740b2](https://github.com/sondresjolyst/si-dotnet-packages/commit/ec740b2592cd2924470baf252bb862ee87f14fc4))

## [0.6.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v0.5.0...SjolystInnovation.AppKit.Auth-v0.6.0) (2026-10-14)


### Features

* **auth:** add IAccountDeleter and MapAppKitAccount for profile, password, export and account deletion ([#25](https://github.com/sondresjolyst/si-dotnet-packages/issues/25)) ([9e5118e](https://github.com/sondresjolyst/si-dotnet-packages/commit/9e5118e24c58f435879154e11e946d573f2bf4c6))

## [0.5.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v0.4.0...SjolystInnovation.AppKit.Auth-v0.5.0) (2026-10-14)


### Features

* **auth:** add MapAppKitUserAdmin for users, roles and invites, and first-admin seeding ([#23](https://github.com/sondresjolyst/si-dotnet-packages/issues/23)) ([8d14943](https://github.com/sondresjolyst/si-dotnet-packages/commit/8d149436a828521cfcbc14f18aae32872f36bed6))

## [0.4.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v0.3.0...SjolystInnovation.AppKit.Auth-v0.4.0) (2026-10-14)


### Features

* **auth:** add MapAppKitAuthEndpoints for login, refresh, logout and password reset ([#21](https://github.com/sondresjolyst/si-dotnet-packages/issues/21)) ([d6a0149](https://github.com/sondresjolyst/si-dotnet-packages/commit/d6a0149b9692d4e8f149215ab2e76be91354c6f5))

## [0.3.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v0.2.0...SjolystInnovation.AppKit.Auth-v0.3.0) (2026-10-13)


### Features

* **auth:** add Identity defaults, JWT bearer validation with a user check, and refresh token cleanup ([#17](https://github.com/sondresjolyst/si-dotnet-packages/issues/17)) ([240b0a6](https://github.com/sondresjolyst/si-dotnet-packages/commit/240b0a6ba936daf130df11230581fdbfec76ec14))

## [0.2.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Auth-v0.1.0...SjolystInnovation.AppKit.Auth-v0.2.0) (2026-10-12)


### Features

* **auth:** add RevokeAsync and RevokeAllForUserAsync to end sessions ([#11](https://github.com/sondresjolyst/si-dotnet-packages/issues/11)) ([41e8dac](https://github.com/sondresjolyst/si-dotnet-packages/commit/41e8dac43aafc22e246e0021675c5f92f18d612c))

## 0.1.0 (2026-10-12)


### Features

* **auth:** add SjolystInnovation.AppKit.Auth for tokens and email codes ([#9](https://github.com/sondresjolyst/si-dotnet-packages/issues/9)) ([0d8f380](https://github.com/sondresjolyst/si-dotnet-packages/commit/0d8f3806f687f9a4a7224f8e3381a641d97f9553))
