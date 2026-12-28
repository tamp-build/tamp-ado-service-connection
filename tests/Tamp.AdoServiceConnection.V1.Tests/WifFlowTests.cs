using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Tamp;
using Xunit;

namespace Tamp.AdoServiceConnection.V1.Tests;

/// <summary>
/// The whole flow against a fake ADO and a fake <c>az</c>. ADO's answers have the shape Microsoft documents:
/// https://learn.microsoft.com/azure/devops/pipelines/release/automate-service-connections
/// </summary>
public sealed class WifFlowTests
{
    private const string EntraIssuer = "https://login.microsoftonline.com/aaaabbbb-0000-cccc-1111-dddd2222eeee/v2.0";
    private const string EntraSubject = "/eid1/c/pub/t/abc/a/def/sc/22222222-2222-2222-2222-222222222222/sc-1";
    private const string AdoIssuer = "https://vstoken.dev.azure.com/22222222-2222-2222-2222-222222222222";
    private const string AdoSubject = "sc://contoso/Shop/sp-shop-test";

    [Theory]
    [InlineData(EntraIssuer, EntraSubject)]
    [InlineData(AdoIssuer, AdoSubject)]
    public async Task Federated_Credential_Gets_The_Issuer_And_Subject_Ado_Reported(string issuer, string subject)
    {
        var az = new FakeAz();

        var result = await RunAsync(az, Parameters(("workloadIdentityFederationIssuer", issuer), ("workloadIdentityFederationSubject", subject)));

        var call = Assert.Single(az.Calls, IsFederatedCredentialCreate);
        Assert.Equal("app-object-id", ValueOf(call, "--id"));
        using var credential = JsonDocument.Parse(ValueOf(call, "--parameters"));
        Assert.Equal(issuer, credential.RootElement.GetProperty("issuer").GetString());
        Assert.Equal(subject, credential.RootElement.GetProperty("subject").GetString());
        Assert.Equal("sp-shop-test-fc", credential.RootElement.GetProperty("name").GetString());
        Assert.Equal(["api://AzureADTokenExchange"], credential.RootElement.GetProperty("audiences").EnumerateArray().Select(a => a.GetString()));

        Assert.Equal(issuer, result.WifIssuer);
        Assert.Equal(subject, result.WifSubject);
        Assert.Equal("app-id", result.AppId);
        Assert.Equal("sp-object-id", result.ServicePrincipalObjectId);
        Assert.Equal("sc-1", result.ServiceConnectionId);
        Assert.Equal("fc-id", result.FederatedCredentialId);
    }

    [Theory]
    [InlineData(null, EntraSubject, "'workloadIdentityFederationIssuer'")]
    [InlineData("", EntraSubject, "'workloadIdentityFederationIssuer'")]
    [InlineData(EntraIssuer, null, "'workloadIdentityFederationSubject'")]
    [InlineData(EntraIssuer, " ", "'workloadIdentityFederationSubject'")]
    [InlineData(null, null, "'workloadIdentityFederationIssuer' and 'workloadIdentityFederationSubject'")]
    public async Task Missing_Issuer_Or_Subject_Fails_Before_The_Credential_And_Lists_What_Exists(string? issuer, string? subject, string missing)
    {
        var az = new FakeAz();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunAsync(az, Parameters(("workloadIdentityFederationIssuer", issuer), ("workloadIdentityFederationSubject", subject))));

        Assert.Contains($"without {missing} in", ex.Message);
        Assert.Contains("Entra app app-id", ex.Message);
        Assert.Contains("service principal sp-object-id", ex.Message);
        Assert.Contains("role assignment 'Contributor' at /subscriptions/sub-1/resourceGroups/rg-shop", ex.Message);
        Assert.Contains("service connection sc-1", ex.Message);

        // Neither the credential nor any clean-up: only the three create calls before the connection.
        Assert.Equal(["ad app create", "ad sp create", "role assignment create"], az.Calls.Select(c => string.Join(' ', c.Take(3))));
    }

    [Fact]
    public async Task Response_Without_Authorization_Fails_Before_The_Credential()
    {
        var az = new FakeAz();

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(az, authorization: null));

        Assert.DoesNotContain(az.Calls, IsFederatedCredentialCreate);
    }

    private static Dictionary<string, string> Parameters(params (string Key, string? Value)[] federation)
    {
        var parameters = new Dictionary<string, string> { ["tenantid"] = "tenant-1", ["serviceprincipalid"] = "app-id" };
        foreach (var (key, value) in federation)
            if (value is not null) parameters.Add(key, value);
        return parameters;
    }

    private static async Task<WifAzureRmResult> RunAsync(FakeAz az, Dictionary<string, string>? authorization)
    {
        var body = JsonSerializer.Serialize(new
        {
            id = "sc-1",
            name = "sp-shop-test",
            type = "azurerm",
            url = "https://management.azure.com/",
            authorization = authorization is null ? null : new { scheme = "WorkloadIdentityFederation", parameters = authorization },
        });
        using var http = new HttpClient(new FakeAdo(body));
        var request = new WifAzureRmRequest(
            AdoOrgUrl: "https://ado.example.test/contoso/",
            AdoPat: new Secret("ADO PAT", "made-up-pat-value"),
            Project: "Shop",
            Name: "sp-shop-test",
            SubscriptionId: "sub-1",
            SubscriptionName: "Shop Test",
            TenantId: "tenant-1",
            ResourceGroup: "rg-shop");
        var tool = new Tool(AbsolutePath.Create(Path.Combine(Path.GetTempPath(), "az")));

        return await AdoServiceConnection.CreateWifAzureRmAsync(tool, request, http, az.Run, CancellationToken.None);
    }

    private static bool IsFederatedCredentialCreate(IReadOnlyList<string> arguments) =>
        arguments.Take(4).SequenceEqual(["ad", "app", "federated-credential", "create"]);

    private static string ValueOf(IReadOnlyList<string> arguments, string option) =>
        arguments[arguments.ToList().IndexOf(option) + 1];

    /// <summary>Records every <c>az</c> command and answers with the ids the flow reads.</summary>
    private sealed class FakeAz
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public CaptureResult Run(CommandPlan plan)
        {
            Calls.Add(plan.Arguments);
            var json = string.Join(' ', plan.Arguments.Take(3)) switch
            {
                "ad app create" => """{ "appId": "app-id", "id": "app-object-id" }""",
                "ad sp create" => """{ "id": "sp-object-id" }""",
                "role assignment create" => "",
                "ad app federated-credential" => """{ "id": "fc-id" }""",
                var other => throw new InvalidOperationException($"Unexpected az command: {other}"),
            };
            return new CaptureResult(0, [new OutputLine(OutputType.Stdout, json)]);
        }
    }

    /// <summary>Answers the one ADO call of the flow, the creation of the service connection.</summary>
    private sealed class FakeAdo(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/contoso/_apis/serviceendpoint/endpoints", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
