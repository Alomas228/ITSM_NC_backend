using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ItsmNc.Api.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ItsmNc.Api.Tests;

[TestClass]
public sealed class TenantAccessTests
{
    private const string TenantA = "5e6329f6-6e86-4977-be55-47d95a2b8038";
    private const string TenantB = "99c2d10a-9612-43fa-9f22-64c9b9ae81bc";
    private const string ProfilePath = "/api/auth/me";

    [TestMethod]
    [DataRow(ApplicationRoles.Administrator)]
    [DataRow(ApplicationRoles.SupportEngineer)]
    [DataRow(ApplicationRoles.PortalUser)]
    public async Task TenantRoleAllowsOwnProfileAndDeniesAnotherTenant(string role)
    {
        using var factory = new KeycloakApiFactory();
        using var host = Configure(factory, tenantClaimsEnabled: true);
        using var client = CreateClient(host);
        var token = factory.Token(roles: [role], tenantIds: [TenantA]);

        using var own = await Get(client, TenantProfile(TenantA), token);
        Assert.AreEqual(HttpStatusCode.OK, own.StatusCode);
        var body = await own.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(TenantA, body.GetProperty("tenantId").GetString());
        CollectionAssert.AreEqual(new[] { role }, ReadRoles(body));

        using var other = await Get(client, TenantProfile(TenantB), token);
        Assert.AreEqual(HttpStatusCode.Forbidden, other.StatusCode);
    }

    [TestMethod]
    public async Task SupervisorRequiresEngineerRole()
    {
        using var factory = new KeycloakApiFactory();
        using var host = Configure(factory, tenantClaimsEnabled: true);
        using var client = CreateClient(host);

        using var invalid = await Get(client, TenantProfile(TenantA),
            factory.Token(roles: [ApplicationRoles.Supervisor], tenantIds: [TenantA]));
        Assert.AreEqual(HttpStatusCode.Forbidden, invalid.StatusCode);

        using var valid = await Get(client, TenantProfile(TenantA),
            factory.Token(roles: [ApplicationRoles.Supervisor, ApplicationRoles.SupportEngineer], tenantIds: [TenantA]));
        Assert.AreEqual(HttpStatusCode.OK, valid.StatusCode);
        var body = await valid.Content.ReadFromJsonAsync<JsonElement>();
        CollectionAssert.AreEqual(new[] { ApplicationRoles.Supervisor, ApplicationRoles.SupportEngineer }, ReadRoles(body));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GlobalRoleIsSaasOnlyAndDoesNotMakeUserATenantMember(bool saas)
    {
        using var factory = new KeycloakApiFactory();
        using var host = Configure(factory, tenantClaimsEnabled: true, saas: saas);
        using var client = CreateClient(host);
        var token = factory.Token(roles: [ApplicationRoles.TenantAdministrator]);

        using var profile = await Get(client, ProfilePath, token);
        Assert.AreEqual(HttpStatusCode.OK, profile.StatusCode);
        var body = await profile.Content.ReadFromJsonAsync<JsonElement>();
        CollectionAssert.AreEqual(saas ? new[] { ApplicationRoles.TenantAdministrator } : [], ReadRoles(body));

        using var tenant = await Get(client, TenantProfile(TenantA), token);
        Assert.AreEqual(HttpStatusCode.Forbidden, tenant.StatusCode);

        using var conflicting = await Get(client, ProfilePath,
            factory.Token(roles: [ApplicationRoles.TenantAdministrator, ApplicationRoles.Administrator], tenantIds: [TenantA]));
        var conflictingBody = await conflicting.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(0, ReadRoles(conflictingBody).Length);
    }

    [TestMethod]
    public async Task LegacyAndUntrustedTenantInputsCannotGrantAccess()
    {
        using var factory = new KeycloakApiFactory();
        using var host = Configure(factory, tenantClaimsEnabled: true);
        using var client = CreateClient(host);

        var tokens = new[]
        {
            factory.Token(roles: ["user", "moderator", "admin"], tenantIds: [TenantA]),
            factory.Token(roles: [ApplicationRoles.Administrator]),
            factory.Token(roles: [ApplicationRoles.Administrator], tenantIds: [TenantA, TenantB]),
            factory.Token(roles: [ApplicationRoles.Administrator], tenantIds: [TenantA, TenantA]),
            factory.Token(roles: [ApplicationRoles.Administrator], tenantIds: ["invalid"]),
            factory.Token(roles: [ApplicationRoles.Administrator], tenantIds: [Guid.Empty.ToString()]),
            factory.Token(roles: ["administrator"], tenantIds: [TenantA])
        };

        foreach (var token in tokens)
        {
            using var response = await Get(client, TenantProfile(TenantA) + "?tenantId=" + TenantA, token);
            Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        }

        using var baseline = await Get(client, ProfilePath, tokens[0]);
        Assert.AreEqual(HttpStatusCode.OK, baseline.StatusCode);
        var body = await baseline.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(JsonValueKind.Null, body.GetProperty("tenantId").ValueKind);
        Assert.AreEqual(0, ReadRoles(body).Length);

        using var anonymous = await client.GetAsync(TenantProfile(TenantA));
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var rejected = await Get(client, TenantProfile(TenantA),
            factory.Token(roles: [ApplicationRoles.Administrator], tenantIds: [TenantA], wrongSignature: true));
        Assert.AreEqual(HttpStatusCode.Unauthorized, rejected.StatusCode);
    }

    [TestMethod]
    public async Task TenantClaimsAreDisabledUntilProviderIsConfigured()
    {
        using var factory = new KeycloakApiFactory();
        using var host = Configure(factory, tenantClaimsEnabled: false);
        using var client = CreateClient(host);

        using var response = await Get(client, TenantProfile(TenantA),
            factory.Token(roles: [ApplicationRoles.PortalUser], tenantIds: [TenantA]));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static WebApplicationFactory<Program> Configure(
        KeycloakApiFactory factory, bool tenantClaimsEnabled, bool saas = false) =>
        factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Keycloak:TenantClaimsEnabled"] = tenantClaimsEnabled.ToString(),
                ["Keycloak:SaasTenantAdministrationEnabled"] = saas.ToString()
            })));

    private static HttpClient CreateClient(WebApplicationFactory<Program> host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private static string TenantProfile(string tenant) => $"/api/auth/tenants/{tenant}/me";

    private static string?[] ReadRoles(JsonElement body) => body
        .GetProperty("applicationRoles").EnumerateArray().Select(role => role.GetString()).ToArray();

    private static async Task<HttpResponseMessage> Get(HttpClient client, string path, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("X-Tenant-Id", TenantA);
        return await client.SendAsync(request);
    }
}
