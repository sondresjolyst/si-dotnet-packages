# Changelog

## [3.0.2](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Storage.Images-v3.0.1...SjolystInnovation.AppKit.Storage.Images-v3.0.2) (2027-01-01)


### Bug Fixes

* **storage-images:** drop a lost rendition only while its row still points at the lost file ([#279](https://github.com/sondresjolyst/si-dotnet-packages/issues/279)) ([ac4aeff](https://github.com/sondresjolyst/si-dotnet-packages/commit/ac4aeff9be66b55112a64c834462c01bb80cb923)), closes [#278](https://github.com/sondresjolyst/si-dotnet-packages/issues/278)

## [3.0.1](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Storage.Images-v3.0.0...SjolystInnovation.AppKit.Storage.Images-v3.0.1) (2027-01-01)


### Bug Fixes

* **storage-images:** rewrite a lost rendition only while its row still points at the lost file ([#272](https://github.com/sondresjolyst/si-dotnet-packages/issues/272)) ([ee9c6bd](https://github.com/sondresjolyst/si-dotnet-packages/commit/ee9c6bd042864e53d21a3dcf8973f3e17ebe7eb1)), closes [#265](https://github.com/sondresjolyst/si-dotnet-packages/issues/265)

## [3.0.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Storage.Images-v2.1.0...SjolystInnovation.AppKit.Storage.Images-v3.0.0) (2027-01-01)


### ⚠ BREAKING CHANGES

* **storage-images:** make renditions unique per image and width, apps add a migration ([#264](https://github.com/sondresjolyst/si-dotnet-packages/issues/264))

### Bug Fixes

* **storage-images:** make renditions unique per image and width, apps add a migration ([#264](https://github.com/sondresjolyst/si-dotnet-packages/issues/264)) ([22c246c](https://github.com/sondresjolyst/si-dotnet-packages/commit/22c246c821476e8ec61c372ebd44c276961f4052)), closes [#263](https://github.com/sondresjolyst/si-dotnet-packages/issues/263)

## [2.1.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Storage.Images-v2.0.4...SjolystInnovation.AppKit.Storage.Images-v2.1.0) (2026-12-29)


### Features

* **storage-images:** give every stored image webp renditions ([#239](https://github.com/sondresjolyst/si-dotnet-packages/issues/239)) ([5d2fde3](https://github.com/sondresjolyst/si-dotnet-packages/commit/5d2fde371dc0e11e68a4c9559b0cfdc968a57443))
* **storage-images:** serve the webp rendition at {id}.webp ([#234](https://github.com/sondresjolyst/si-dotnet-packages/issues/234)) ([d216955](https://github.com/sondresjolyst/si-dotnet-packages/commit/d21695576b4c70e8b093c11c943295c2741567c5))


### Bug Fixes

* **storage-images:** bound decode memory with an estimated byte budget ([#240](https://github.com/sondresjolyst/si-dotnet-packages/issues/240)) ([2f4ee16](https://github.com/sondresjolyst/si-dotnet-packages/commit/2f4ee1696936f307cca27db193595e3ac5004a66))
* **storage-images:** write a rendition again when its file is gone ([#236](https://github.com/sondresjolyst/si-dotnet-packages/issues/236)) ([4d59414](https://github.com/sondresjolyst/si-dotnet-packages/commit/4d59414f171f38c8be8b68c9773e7535679e11bf))

## [2.0.4](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Storage.Images-v2.0.3...SjolystInnovation.AppKit.Storage.Images-v2.0.4) (2026-12-23)


### Bug Fixes

* **storage-images:** lock candidate images during orphan cleanup ([#229](https://github.com/sondresjolyst/si-dotnet-packages/issues/229)) ([deef054](https://github.com/sondresjolyst/si-dotnet-packages/commit/deef05442b13bbac4cfde57aa2ec0df41dcb6e73)), closes [#222](https://github.com/sondresjolyst/si-dotnet-packages/issues/222)

## [2.0.3](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Storage.Images-v2.0.2...SjolystInnovation.AppKit.Storage.Images-v2.0.3) (2026-12-13)


### Dependencies

* **nuget:** update PuppeteerSharp from 25.18.1 to 25.19.0 ([69ffcfe](https://github.com/sondresjolyst/si-dotnet-packages/commit/69ffcfe6b975707e5586c0bd3dfef32671230061))
* **nuget:** update SkiaSharp from 4.158.0 to 4.159.0 ([69ffcfe](https://github.com/sondresjolyst/si-dotnet-packages/commit/69ffcfe6b975707e5586c0bd3dfef32671230061))
* **nuget:** update SkiaSharp.NativeAssets.Linux.NoDependencies from 4.158.0 to 4.159.0 ([69ffcfe](https://github.com/sondresjolyst/si-dotnet-packages/commit/69ffcfe6b975707e5586c0bd3dfef32671230061))
* **nuget:** update System.IdentityModel.Tokens.Jwt from 8.23.0 to 8.25.0 ([69ffcfe](https://github.com/sondresjolyst/si-dotnet-packages/commit/69ffcfe6b975707e5586c0bd3dfef32671230061))
* **nuget:** update xunit.v3 from 4.0.3 to 4.0.4 ([69ffcfe](https://github.com/sondresjolyst/si-dotnet-packages/commit/69ffcfe6b975707e5586c0bd3dfef32671230061))

## [2.0.2](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Storage.Images-v2.0.1...SjolystInnovation.AppKit.Storage.Images-v2.0.2) (2026-12-12)


### Dependencies

* **nuget:** update .net packages to 11.0.1 ([#185](https://github.com/sondresjolyst/si-dotnet-packages/issues/185)) ([d06d182](https://github.com/sondresjolyst/si-dotnet-packages/commit/d06d1828bc3da20cca4f8de9b54ab1bd045afb9b))

## [2.0.1](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Storage.Images-v2.0.0...SjolystInnovation.AppKit.Storage.Images-v2.0.1) (2026-12-06)


### Dependencies

* **nuget:** update PuppeteerSharp from 25.17.1 to 25.18.1 ([3d1ede5](https://github.com/sondresjolyst/si-dotnet-packages/commit/3d1ede51134da1a2e33f7885521928135de54d16))
* **nuget:** update SkiaSharp from 4.156.1 to 4.157.0 ([3d1ede5](https://github.com/sondresjolyst/si-dotnet-packages/commit/3d1ede51134da1a2e33f7885521928135de54d16))
* **nuget:** update SkiaSharp from 4.157.0 to 4.158.0 ([7065d70](https://github.com/sondresjolyst/si-dotnet-packages/commit/7065d70e26e2eb0d07c11fbcce731925b1aa58a5))
* **nuget:** update SkiaSharp.NativeAssets.Linux.NoDependencies from 4.156.1 to 4.157.0 ([3d1ede5](https://github.com/sondresjolyst/si-dotnet-packages/commit/3d1ede51134da1a2e33f7885521928135de54d16))
* **nuget:** update SkiaSharp.NativeAssets.Linux.NoDependencies from 4.157.0 to 4.158.0 ([7065d70](https://github.com/sondresjolyst/si-dotnet-packages/commit/7065d70e26e2eb0d07c11fbcce731925b1aa58a5))

## [2.0.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Storage.Images-v1.0.3...SjolystInnovation.AppKit.Storage.Images-v2.0.0) (2026-11-22)


### ⚠ BREAKING CHANGES

* **dotnet:** the packages now target net11.0.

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

## [1.0.3](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Storage.Images-v1.0.2...SjolystInnovation.AppKit.Storage.Images-v1.0.3) (2026-11-15)


### Dependencies

* **nuget:** update SkiaSharp from 4.154.0 to 4.155.0 ([4088f7f](https://github.com/sondresjolyst/si-dotnet-packages/commit/4088f7f601712dd152f4a472676fbf16336d7283))
* **nuget:** update SkiaSharp.NativeAssets.Linux.NoDependencies from 4.154.0 to 4.155.0 ([4088f7f](https://github.com/sondresjolyst/si-dotnet-packages/commit/4088f7f601712dd152f4a472676fbf16336d7283))

## [1.0.2](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Storage.Images-v1.0.1...SjolystInnovation.AppKit.Storage.Images-v1.0.2) (2026-11-08)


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

## [1.0.1](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Storage.Images-v1.0.0...SjolystInnovation.AppKit.Storage.Images-v1.0.1) (2026-10-25)


### Dependencies

* **nuget:** bump `Microsoft.Extensions.Configuration` from 10.0.12 to 10.0.13 ([#124](https://github.com/sondresjolyst/si-dotnet-packages/issues/124)) ([bf242b7](https://github.com/sondresjolyst/si-dotnet-packages/commit/bf242b78b3ace861d6d6a4cd139c657135206c08))
* **nuget:** Bump Microsoft.AspNetCore.Authentication.JwtBearer and 8 others ([#123](https://github.com/sondresjolyst/si-dotnet-packages/issues/123)) ([6551264](https://github.com/sondresjolyst/si-dotnet-packages/commit/655126460b80d03f3c79634d41a5ddda7784bc3d))
* **nuget:** Bump Microsoft.AspNetCore.Authentication.JwtBearer and 8 others ([#131](https://github.com/sondresjolyst/si-dotnet-packages/issues/131)) ([12d946b](https://github.com/sondresjolyst/si-dotnet-packages/commit/12d946b49cfb8c80001722dce4f8508f50d0a472))

## [1.0.0](https://github.com/sondresjolyst/si-dotnet-packages/compare/SjolystInnovation.AppKit.Storage.Images-v0.1.0...SjolystInnovation.AppKit.Storage.Images-v1.0.0) (2026-10-17)


### Features

* **storage:** add IAppKitStorageUsage to measure file stores and their disk ([#66](https://github.com/sondresjolyst/si-dotnet-packages/issues/66)) ([c2d290d](https://github.com/sondresjolyst/si-dotnet-packages/commit/c2d290d03ec17ef08b579bfd79d5aa2f13c5789f))

## 0.1.0 (2026-10-16)


### ⚠ BREAKING CHANGES

* **storage:** make the file store async ([#42](https://github.com/sondresjolyst/si-dotnet-packages/issues/42))

### Features

* **storage:** add AppKit.Storage and AppKit.Storage.Images ([#39](https://github.com/sondresjolyst/si-dotnet-packages/issues/39)) ([ef1ac38](https://github.com/sondresjolyst/si-dotnet-packages/commit/ef1ac382a9e4aa45beb323dc17e511650927ec42))


### Code Refactoring

* **storage:** make the file store async ([#42](https://github.com/sondresjolyst/si-dotnet-packages/issues/42)) ([6c84797](https://github.com/sondresjolyst/si-dotnet-packages/commit/6c847977de544ff15276c22ab05cc88d5bb97e44))
