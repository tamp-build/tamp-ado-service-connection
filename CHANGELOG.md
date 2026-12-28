# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [0.3.0] - 2026-12-28 - The federated credential trusts the issuer Azure DevOps uses

### Fixed

- **Every connection was created with a federated credential that could not work** ([#18](https://github.com/tamp-build/tamp-ado-service-connection/issues/18)). `CreateWifAzureRmAsync` wrote `https://vstoken.dev.azure.com/<random GUID>` as the credential's issuer and returned success. The issuer must equal the one in the token Azure DevOps presents, so the first pipeline that used the connection failed with `AADSTS700211` or `AADSTS70021` ("No matching federated identity record found"). This affects every connection made with 0.1.0 to 0.2.0.

  The issuer is now the `workloadIdentityFederationIssuer` that Azure DevOps returns for the connection it just created, unchanged. That covers both the Microsoft Entra issuer of new connections and the older Azure DevOps issuer.

- **A connection returned without an issuer stops the flow before the credential is created.** The same now holds for a blank subject. The error lists what exists by then: the app, the service principal, the role assignment and the service connection. Nothing is deleted for you.

### Added

- `WifAzureRmResult.WifIssuer`, the issuer written to the credential.

### After upgrading

- **Repair the connections you made with 0.1.0 to 0.2.0.** Upgrading does not change them. Put the issuer and subject from the connection's edit dialog in Azure DevOps into the credential with `az ad app federated-credential update`; the README has the command. The app, the service principal, the role assignment and the connection itself can stay.

## [0.2.0] - 2026-11-20 - .NET 11 in, .NET 8 and .NET 9 out

### Changed

- **Multi-targets `net10.0;net11.0`** instead of `net8.0;net9.0;net10.0` ([ADR 0015](https://github.com/tamp-build/tamp/blob/main/docs/adr/0015-target-framework-strategy.md)). .NET 11 shipped 2026-11-10 and .NET 8 and .NET 9 reached end of support the same day; the rule is to add a TFM the day a release ships and drop one the day Microsoft ends its support. `global.json` pins SDK 11.0.100.

  **If you target `net8.0` or `net9.0`, stay on the previous version** — this one carries no assets your project can resolve.

- **`Tamp.*` pinned to 1.21.0**, which carries a SARIF fix worth knowing about if this project's output is read as evidence: before 1.21.0, a SARIF result whose scanner omitted `level` was read as `none` — the least severe value — instead of the declared `warning`, on every runtime before net11 ([tamp#166](https://github.com/tamp-build/tamp/issues/166)).

- **Publishing moved to nuget.org trusted publishing (OIDC).** The `tamp_nuget_api_key` org secret expired 2026-11-01 along with every other pre-2026-08-17 nuget.org key. The publish job now mints a short-lived key from its own OIDC token, so there is no long-lived credential to rotate or leak.

## [0.1.2] — 2026-09-27

### Added

- Package now ships XML documentation files (`.xml`) alongside the assembly, so consumers get IntelliSense and API docs. (Mirrors [tamp-build/tamp#3](https://github.com/tamp-build/tamp/pull/50).)


## [0.1.1] - 2026-05-11

### Notes
- Object-init overloads on every ADO Service Connection wrapper (TAM-161 satellite fanout).
  - N/A for this satellite: `Tamp.AdoServiceConnection.V1` is an end-to-end orchestrator
    (`CreateWifAzureRmAsync(Tool az, WifAzureRmRequest request, ...)`) — it exposes no
    `CommandPlan`-returning verb wrappers with an `Action<TSettings>` configure delegate,
    and its public entry point already takes a record-shaped DTO that supports object-init
    construction natively. No overloads to add.

## [0.1.0]

- Initial release.
