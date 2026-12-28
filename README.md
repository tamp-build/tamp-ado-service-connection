# Tamp.AdoServiceConnection

End-to-end orchestrator for **Workload Identity Federation** Azure
Resource Manager service connections in Azure DevOps. Composes
[`Tamp.AzureCli.V2`](https://github.com/tamp-build/tamp-azure-cli)
and [`Tamp.AdoRest.V7`](https://github.com/tamp-build/tamp-ado-rest)
— the wrapper Strata hand-rolled twice (test + prod) before this
existed.

```csharp
using Tamp.AdoServiceConnection.V1;
```

| Package | Status |
|---|---|
| `Tamp.AdoServiceConnection.V1` | preview |

Requires `Tamp.Core ≥ 1.0.5`, `Tamp.AzureCli.V2 ≥ 0.1.0`,
`Tamp.AdoRest.V7 ≥ 0.1.0`.

## What it does

Walks the 6 steps that hand-rolled scripts always trip over:

1. `az ad app create` — Entra application registration.
2. `az ad sp create` — service principal for the app.
3. `az role assignment create` — scope grant (Contributor at RG scope by default; configurable).
4. ADO REST POST `/_apis/serviceendpoint/endpoints` — creates the service connection. **Captures the WIF issuer and subject** ADO generates.
5. (no separate step) — the issuer and subject from step 4 feed step 6.
6. `az ad app federated-credential create` — trusts the ADO-issued OIDC token.

Result is a single record carrying every ID and the WIF issuer and subject —
enough to wire up follow-up automation (additional role scopes,
audit logs, lifecycle teardown).

## Build-script example

```csharp
using Tamp;
using Tamp.AdoServiceConnection.V1;

[NuGetPackage("az", UseSystemPath = true)]
readonly Tool AzTool = null!;

[Secret("ADO PAT (Service Connections: Read & Manage)", EnvironmentVariable = "ADO_PAT")]
readonly Secret AdoPat = null!;

[Parameter("Target environment")]
readonly string Env = "test";

Target CreateServiceConnection => _ => _.Executes(async () =>
{
    var sc = await AdoServiceConnection.CreateWifAzureRmAsync(AzTool, new WifAzureRmRequest(
        AdoOrgUrl: "https://dev.azure.com/i3solutions/",
        AdoPat: AdoPat,
        Project: "Strata",
        Name: $"sp-strata-cicd-{Env}",
        SubscriptionId: SubId,
        SubscriptionName: $"Strata {Env}",
        TenantId: TenantId,
        ResourceGroup: $"rg-strata-{Env}",
        RoleDefinitionName: "Contributor"));

    Console.WriteLine($"App ID:         {sc.AppId}");
    Console.WriteLine($"SP Object ID:   {sc.ServicePrincipalObjectId}");
    Console.WriteLine($"ADO SC ID:      {sc.ServiceConnectionId}");
    Console.WriteLine($"WIF Issuer:     {sc.WifIssuer}");
    Console.WriteLine($"WIF Subject:    {sc.WifSubject}");
    // Persist these — adding more role scopes later doesn't need to
    // re-create the SC, just `az role assignment create` against the SP.
});
```

## Prerequisites

The caller is expected to have authenticated `az` first (interactive
login, SPN, managed identity, or another WIF flow). The wrapper does
not invoke `az login` — auth context is the caller's responsibility.

The ADO PAT needs **Service Connections (Read & Manage)** scope.
Typed as `Secret`, joins the redaction table.

## Failure semantics

The flow throws and **does not roll back partial state**. If step 3
(role assignment) fails after step 1 (app create) and step 2 (SP
create) have succeeded, the app and SP remain in Entra. The
exception message identifies which step failed; cleanup is manual:

```bash
az ad sp delete --id <appId>
az ad app delete --id <appId>
```

If Azure DevOps returns the connection without an issuer or a subject,
the flow stops before step 6. A credential with a guessed value could
never match a token. The message lists the app, service principal, role
assignment and service connection that exist by then.

There is no rollback on failure.

## Repairing connections made with 0.1.0 to 0.2.0

These versions wrote a **random issuer** to the federated credential, so
a pipeline that uses the connection fails with `AADSTS700211` or
`AADSTS70021` ("No matching federated identity record found"). Upgrading
does not change credentials that exist. For each connection, take the
issuer and the subject identifier from its edit dialog in Azure DevOps
and write them to the credential (named `<connection name>-fc` unless
you set `FederatedCredentialName`):

```bash
az ad app federated-credential update --id <appId> \
  --federated-credential-id <connection name>-fc --parameters credential.json
```

```json
{
  "issuer": "<issuer from the edit dialog>",
  "subject": "<subject identifier from the edit dialog>",
  "audiences": ["api://AzureADTokenExchange"]
}
```

Skip a connection whose credential you have already corrected.

## What's not included

- **Rollback on partial failure** (above)
- **Idempotency** — re-running with the same `Name` against an
  existing app is not supported; nothing detects an existing app or
  service principal.
- **Subscription-scope role grants** — currently only resource-group
  scope. Easy add if there's demand.
- **Custom audiences** beyond `api://AzureADTokenExchange`.

## Releasing

See [MAINTAINERS.md](MAINTAINERS.md).
