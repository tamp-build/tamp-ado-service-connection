using System.Text.Json;
using Tamp.AdoRest.V7;
// Alias the AzureCli facade class — `Tamp.AzureCli` is also a
// namespace (containing the V2 sub-namespace), so a bare `AzureCli`
// reference would resolve to the namespace, not the class.
using Az = Tamp.AzureCli.V2.AzureCli;

namespace Tamp.AdoServiceConnection.V1;

/// <summary>
/// End-to-end orchestrator for creating a Workload Identity Federation
/// Azure Resource Manager service connection in Azure DevOps.
///
/// <para>
/// Walks 6 steps:
/// </para>
/// <list type="number">
///   <item><c>az ad app create</c> — Entra application registration.</item>
///   <item><c>az ad sp create</c> — service principal for the app.</item>
///   <item><c>az role assignment create</c> — scope grant.</item>
///   <item>ADO REST POST <c>/_apis/serviceendpoint/endpoints</c> — service connection. Captures the WIF issuer and subject ADO generates.</item>
///   <item>(no separate step) — that issuer and subject are used in step 6.</item>
///   <item><c>az ad app federated-credential create</c> — trust the ADO-issued OIDC token.</item>
/// </list>
///
/// <para>The caller is expected to have authenticated <c>az</c> first
/// (interactive, SPN, MI, or WIF). The wrapper does not invoke
/// <c>az login</c>.</para>
///
/// <para>On any step failure the orchestrator throws and leaves the
/// partial state in place. It does not roll anything back. Caller can read the exception's
/// inner message to identify which step failed and clean up manually.</para>
/// </summary>
public static class AdoServiceConnection
{
    /// <summary>Orchestrate the full 6-step flow. Returns the IDs and the federated-credential issuer and subject for follow-up automation.</summary>
    /// <exception cref="InvalidOperationException">
    /// A step failed. This includes a service connection that ADO returned without an issuer or a subject: the
    /// federated credential is then not created, and the message lists what was created before that point.
    /// </exception>
    public static Task<WifAzureRmResult> CreateWifAzureRmAsync(
        Tool az,
        WifAzureRmRequest request,
        CancellationToken ct = default)
        => CreateWifAzureRmAsync(az, request, http: null, static plan => ProcessRunner.Capture(plan), ct);

    /// <summary>The flow, with the two things it talks to replaceable: the HTTP client for ADO and the runner for <c>az</c>.</summary>
    internal static async Task<WifAzureRmResult> CreateWifAzureRmAsync(
        Tool az,
        WifAzureRmRequest request,
        HttpClient? http,
        Func<CommandPlan, CaptureResult> run,
        CancellationToken ct)
    {
        if (az is null) throw new ArgumentNullException(nameof(az));
        if (request is null) throw new ArgumentNullException(nameof(request));
        Validate(request);

        var appDisplayName = request.AppDisplayName ?? request.Name;
        var fcName = request.FederatedCredentialName ?? $"{request.Name}-fc";

        // 1. Entra app
        var (appId, appObjectId) = await CreateAdAppAsync(az, run, appDisplayName, ct).ConfigureAwait(false);

        // 2. Service principal
        var spObjectId = await CreateAdSpAsync(az, run, appId, ct).ConfigureAwait(false);

        // 3. Role assignment at resource-group scope
        var scope = $"/subscriptions/{request.SubscriptionId}/resourceGroups/{request.ResourceGroup}";
        await CreateRoleAssignmentAsync(az, run, spObjectId, request.RoleDefinitionName, scope, ct).ConfigureAwait(false);

        // 4. ADO service connection (gives us the WIF issuer and subject)
        using var ado = new AdoRestClient(request.AdoOrgUrl, request.AdoPat, http: http);
        var sc = await ado.ServiceEndpoints.CreateWifAzureRmAsync(
            project: request.Project,
            name: request.Name,
            subscriptionId: request.SubscriptionId,
            subscriptionName: request.SubscriptionName,
            tenantId: request.TenantId,
            servicePrincipalClientId: appId,
            creationMode: "Manual",
            ct: ct).ConfigureAwait(false);

        // Both must be the values ADO reports for this connection: Entra compares them with the
        // 'iss' and 'sub' of the token, so a guessed value makes a credential that never matches.
        var wifIssuer = ReadParameter(sc, IssuerParameter);
        // Earlier API previews used the second name for the subject.
        var wifSubject = ReadParameter(sc, SubjectParameter) ?? ReadParameter(sc, "workloadIdentityFederationIssuerSubject");
        if (wifIssuer is null || wifSubject is null)
        {
            var missing = wifIssuer is not null ? $"'{SubjectParameter}'"
                : wifSubject is not null ? $"'{IssuerParameter}'"
                : $"'{IssuerParameter}' and '{SubjectParameter}'";
            throw new InvalidOperationException(
                $"ADO returned the service connection {sc.Id} without {missing} in authorization.parameters, " +
                "so no federated credential was created and the connection cannot sign in yet. " +
                $"Already created, and left in place: Entra app {appId}, service principal {spObjectId}, " +
                $"role assignment '{request.RoleDefinitionName}' at {scope}, service connection {sc.Id} in project '{request.Project}'. " +
                "To finish by hand, add a federated credential to the app with the issuer and subject shown in the service connection's edit dialog. " +
                "To start over, delete the service connection, the role assignment and the app (deleting the app also deletes its service principal).");
        }

        // 6. Federated credential on the Entra app
        var fcId = await CreateFederatedCredentialAsync(
            az,
            run,
            appObjectId,
            fcName,
            issuer: wifIssuer,
            subject: wifSubject,
            audiences: new[] { "api://AzureADTokenExchange" },
            ct).ConfigureAwait(false);

        return new WifAzureRmResult(
            AppId: appId,
            AppObjectId: appObjectId,
            ServicePrincipalObjectId: spObjectId,
            ServiceConnectionId: sc.Id,
            FederatedCredentialId: fcId,
            WifSubject: wifSubject)
        {
            WifIssuer = wifIssuer,
        };
    }

    private static void Validate(WifAzureRmRequest r)
    {
        if (string.IsNullOrEmpty(r.AdoOrgUrl)) throw new ArgumentException("AdoOrgUrl is required.", nameof(r));
        if (r.AdoPat is null) throw new ArgumentException("AdoPat is required.", nameof(r));
        if (string.IsNullOrEmpty(r.Project)) throw new ArgumentException("Project is required.", nameof(r));
        if (string.IsNullOrEmpty(r.Name)) throw new ArgumentException("Name is required.", nameof(r));
        if (string.IsNullOrEmpty(r.SubscriptionId)) throw new ArgumentException("SubscriptionId is required.", nameof(r));
        if (string.IsNullOrEmpty(r.SubscriptionName)) throw new ArgumentException("SubscriptionName is required.", nameof(r));
        if (string.IsNullOrEmpty(r.TenantId)) throw new ArgumentException("TenantId is required.", nameof(r));
        if (string.IsNullOrEmpty(r.ResourceGroup)) throw new ArgumentException("ResourceGroup is required.", nameof(r));
    }

    private static async Task<(string AppId, string ObjectId)> CreateAdAppAsync(Tool az, Func<CommandPlan, CaptureResult> run, string displayName, CancellationToken ct)
    {
        var plan = Az.Raw(az, "ad", "app", "create", "--display-name", displayName, "--output", "json");
        var json = await CaptureJsonAsync(run, plan, $"az ad app create --display-name {displayName}", ct).ConfigureAwait(false);
        var appId = json.GetProperty("appId").GetString()
            ?? throw new InvalidOperationException("az ad app create: response missing 'appId'.");
        var objectId = (json.TryGetProperty("id", out var idElem) ? idElem.GetString() : null)
            ?? (json.TryGetProperty("objectId", out var oidElem) ? oidElem.GetString() : null)
            ?? throw new InvalidOperationException("az ad app create: response missing 'id'/'objectId'.");
        return (appId, objectId);
    }

    private static async Task<string> CreateAdSpAsync(Tool az, Func<CommandPlan, CaptureResult> run, string appId, CancellationToken ct)
    {
        var plan = Az.Raw(az, "ad", "sp", "create", "--id", appId, "--output", "json");
        var json = await CaptureJsonAsync(run, plan, $"az ad sp create --id {appId}", ct).ConfigureAwait(false);
        return (json.TryGetProperty("id", out var idElem) ? idElem.GetString() : null)
            ?? (json.TryGetProperty("objectId", out var oidElem) ? oidElem.GetString() : null)
            ?? throw new InvalidOperationException("az ad sp create: response missing 'id'/'objectId'.");
    }

    private static async Task CreateRoleAssignmentAsync(Tool az, Func<CommandPlan, CaptureResult> run, string assigneeObjectId, string roleName, string scope, CancellationToken ct)
    {
        var plan = Az.Raw(az,
            "role", "assignment", "create",
            "--assignee-object-id", assigneeObjectId,
            "--assignee-principal-type", "ServicePrincipal",
            "--role", roleName,
            "--scope", scope,
            "--output", "none");
        await DispatchAsync(run, plan, $"az role assignment create --role {roleName} --scope {scope}", ct).ConfigureAwait(false);
    }

    private static async Task<string> CreateFederatedCredentialAsync(
        Tool az,
        Func<CommandPlan, CaptureResult> run,
        string appObjectId,
        string fcName,
        string issuer,
        string subject,
        string[] audiences,
        CancellationToken ct)
    {
        // az ad app federated-credential create takes a JSON blob via
        // --parameters. We construct the JSON here and pass it inline.
        var fcPayload = new
        {
            name = fcName,
            issuer,
            subject,
            audiences,
            description = "Created by Tamp.AdoServiceConnection.V1",
        };
        var json = JsonSerializer.Serialize(fcPayload);

        var plan = Az.Raw(az,
            "ad", "app", "federated-credential", "create",
            "--id", appObjectId,
            "--parameters", json,
            "--output", "json");
        var response = await CaptureJsonAsync(run, plan, "az ad app federated-credential create", ct).ConfigureAwait(false);
        return response.GetProperty("id").GetString()
            ?? throw new InvalidOperationException("az ad app federated-credential create: response missing 'id'.");
    }

    private const string IssuerParameter = "workloadIdentityFederationIssuer";
    private const string SubjectParameter = "workloadIdentityFederationSubject";

    /// <summary>A value from the connection's <c>authorization.parameters</c>, or null when it is absent or blank.</summary>
    private static string? ReadParameter(ServiceEndpoint sc, string name)
        => sc.Authorization?.Parameters is { } parameters
           && parameters.TryGetValue(name, out var value)
           && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static async Task<JsonElement> CaptureJsonAsync(Func<CommandPlan, CaptureResult> run, CommandPlan plan, string description, CancellationToken ct)
    {
        var result = await Task.Run(() => run(plan), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"{description} failed with exit code {result.ExitCode}. Stderr: {Truncate(result.StderrText)}");
        try
        {
            using var doc = JsonDocument.Parse(result.StdoutText);
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{description}: stdout was not valid JSON: {Truncate(result.StdoutText)}", ex);
        }
    }

    private static async Task DispatchAsync(Func<CommandPlan, CaptureResult> run, CommandPlan plan, string description, CancellationToken ct)
    {
        var result = await Task.Run(() => run(plan), ct).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"{description} failed with exit code {result.ExitCode}. Stderr: {Truncate(result.StderrText)}");
    }

    private static string Truncate(string s) => s.Length <= 512 ? s : s[..512] + "…";
}
