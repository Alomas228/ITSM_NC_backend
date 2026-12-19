using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ItsmNc.Api.Data;
using ItsmNc.Api.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ItsmNc.Api.Tests;

[TestClass]
public sealed class TenantUserManagementTests
{
    private const string Tenant = "5e6329f6-6e86-4977-be55-47d95a2b8038";
    private const string OtherTenant = "99c2d10a-9612-43fa-9f22-64c9b9ae81bc";
    private const string Actor = "5f339a3c-ea64-4ae3-9595-b76bd90e6d44";
    private const string Engineer = "3892e1e4-e845-45b4-bba1-2114cf367e3a";
    private const string Client = "a838b37c-ef69-43b7-b43d-d62af7e121f3";
    private const string Role = "befcd28e-cdfa-4bdb-ae3d-4c12e0538c3d";
    private const string AdminRoot = "/admin/realms/training";
    private const string AssignmentPath = $"/api/tenants/{Tenant}/users/{Engineer}/roles/supervisor";

    [TestMethod]
    public async Task AssignsOnlySupervisorAndRepeatedRequestDoesNotWriteAgain()
    {
        using var remote = new AdminApi();
        using var factory = new KeycloakApiFactory();
        using var host = Configure(factory, remote);
        using var client = Create(host);

        using var first = await Put(client, AssignmentPath, ActorToken(factory));
        using var second = await Put(client, AssignmentPath, ActorToken(factory));

        Assert.AreEqual(HttpStatusCode.NoContent, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, second.StatusCode);
        Assert.AreEqual(1, remote.Writes);
    }

    [TestMethod]
    [DataRow("foreign", HttpStatusCode.NotFound)]
    [DataRow("missing", HttpStatusCode.NotFound)]
    [DataRow("disabled", HttpStatusCode.NotFound)]
    [DataRow("invalid-tenant", HttpStatusCode.NotFound)]
    [DataRow("non-engineer", HttpStatusCode.Forbidden)]
    [DataRow("stale-actor-role", HttpStatusCode.Forbidden)]
    [DataRow("stale-actor-tenant", HttpStatusCode.Forbidden)]
    [DataRow("composite-role", HttpStatusCode.BadGateway)]
    [DataRow("wrong-client", HttpStatusCode.BadGateway)]
    [DataRow("upstream-rejected", HttpStatusCode.BadGateway)]
    public async Task RejectsAssignmentWithoutWritingOtherRoles(string scenario, HttpStatusCode expected)
    {
        using var remote = new AdminApi(scenario);
        using var factory = new KeycloakApiFactory();
        using var host = Configure(factory, remote);
        using var client = Create(host);
        using var response = await Put(client, AssignmentPath, ActorToken(factory));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, remote.Writes);
        if (expected == HttpStatusCode.BadGateway)
            Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("fake-service-token"));
    }

    [TestMethod]
    public async Task BlocksAnonymousLegacyAndWrongTenantBeforeContactingKeycloak()
    {
        using var remote = new AdminApi();
        using var factory = new KeycloakApiFactory();
        using var host = Configure(factory, remote);
        using var client = Create(host);

        using var anonymous = await Put(client, AssignmentPath, null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var legacy = await Put(client, AssignmentPath, factory.Token(subject: Actor));
        Assert.AreEqual(HttpStatusCode.Forbidden, legacy.StatusCode);

        using var foreign = await Put(client, AssignmentPath.Replace(Tenant, OtherTenant), ActorToken(factory));
        Assert.AreEqual(HttpStatusCode.Forbidden, foreign.StatusCode);

        using var self = await Put(client, AssignmentPath.Replace(Engineer, Actor), ActorToken(factory));
        Assert.AreEqual(HttpStatusCode.Forbidden, self.StatusCode);
        Assert.AreEqual(0, remote.Calls);
    }

    [TestMethod]
    public async Task ManagementIsDisabledByDefault()
    {
        using var remote = new AdminApi();
        using var factory = new KeycloakApiFactory();
        using var host = Configure(factory, remote, enabled: false);
        using var client = Create(host);
        using var response = await Put(client, AssignmentPath, ActorToken(factory));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(0, remote.Calls);
    }

    [TestMethod]
    [DataRow("portal", HttpStatusCode.Created, 1, 1, 1)]
    [DataRow("portal-conflict", HttpStatusCode.Conflict, 1, 0, 0)]
    [DataRow("portal-failed-role", HttpStatusCode.BadGateway, 1, 0, 0)]
    [DataRow("portal-default-admin", HttpStatusCode.BadGateway, 1, 0, 0)]
    [DataRow("portal-wrong-location", HttpStatusCode.BadGateway, 1, 0, 0)]
    [DataRow("portal-stale-admin", HttpStatusCode.Forbidden, 0, 0, 0)]
    public async Task PortalAccountActivationRequiresConfirmedRole(string scenario, HttpStatusCode expected,
        int creations, int writes, int activations)
    {
        using var remote = new AdminApi(scenario);
        using var factory = new KeycloakApiFactory();
        using var host = Configure(factory, remote);
        using var client = Create(host);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/tenants/{Tenant}/users/portal")
        {
            Content = JsonContent.Create(new
            {
                userName = "portal-test", email = "portal@example.invalid", firstName = "Тест",
                lastName = "Портал", role = "Administrator", tenantId = OtherTenant
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ActorToken(factory));
        using var response = await client.SendAsync(request);
        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(creations, remote.Creations);
        Assert.AreEqual(writes, remote.Writes);
        Assert.AreEqual(activations, remote.Activations);
        if (expected == HttpStatusCode.Created)
        {
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual(Engineer, result.GetProperty("userId").GetString());
            Assert.AreEqual(Tenant, result.GetProperty("tenantId").GetString());
        }
    }

    [TestMethod]
    [DataRow("invite-new", HttpStatusCode.NoContent)]
    [DataRow("invite-foreign", HttpStatusCode.NotFound)]
    [DataRow("invite-verified", HttpStatusCode.Conflict)]
    [DataRow("invite-no-actions", HttpStatusCode.Conflict)]
    [DataRow("invite-credentials", HttpStatusCode.Conflict)]
    [DataRow("invite-engineer", HttpStatusCode.Forbidden)]
    [DataRow("invite-smtp-failed", HttpStatusCode.BadGateway)]
    public async Task InvitesOnlyPortalAccountsWaitingForInitialSetup(string scenario, HttpStatusCode expected)
    {
        using var remote = new AdminApi(scenario);
        using var factory = new KeycloakApiFactory();
        using var host = Configure(factory, remote);
        using var client = Create(host);

        using var response = await Invite(client, ActorToken(factory));
        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(scenario is "invite-new" or "invite-smtp-failed" ? 1 : 0, remote.InvitationRequests);
        Assert.AreEqual(0, remote.Writes);
    }

    [TestMethod]
    public async Task CapsInvitationRequestsPerAdministrator()
    {
        using var remote = new AdminApi("invite-new");
        using var factory = new KeycloakApiFactory();
        using var host = Configure(factory, remote);
        using var client = Create(host);

        var token = ActorToken(factory);
        for (var i = 0; i < 5; i++)
        {
            using var response = await Invite(client, token);
            Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        }

        using var limited = await Invite(client, token);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.AreEqual(5, remote.InvitationRequests);
    }

    private static async Task<HttpResponseMessage> Invite(HttpClient client, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/tenants/{Tenant}/users/{Engineer}/portal-invitation")
        {
            Content = JsonContent.Create(new { email = "other@example.invalid", password = "unused-test-value" })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }

    [TestMethod]
    [DataRow("first-created", HttpStatusCode.Created, 1, true, false)]
    [DataRow("first-upstream-failure", HttpStatusCode.BadGateway, 1, false, false)]
    [DataRow("first-conflict", HttpStatusCode.Conflict, 1, false, true)]
    [DataRow("first-missing-tenant", HttpStatusCode.NotFound, 0, false, false)]
    [DataRow("first-stale-role", HttpStatusCode.Forbidden, 0, false, false)]
    public async Task FirstAdministratorUsesPersistedReservation(string scenario, HttpStatusCode expected,
        int creations, bool completed, bool released)
    {
        using var remote = new AdminApi(scenario);
        using var factory = new KeycloakApiFactory();
        var store = new Bootstrap(scenario == "first-missing-tenant");
        using var host = Configure(factory, remote, bootstrap: store);
        using var client = Create(host);
        var platformToken = factory.Token(roles: [ApplicationRoles.TenantAdministrator], subject: Actor);

        using var response = await PostFirstAdministrator(client, platformToken);
        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(creations, remote.Creations);
        Assert.AreEqual(completed, store.Completed);
        Assert.AreEqual(released, store.Released);

        if (completed || scenario == "first-upstream-failure")
        {
            using var repeated = await PostFirstAdministrator(client, platformToken);
            Assert.AreEqual(HttpStatusCode.Conflict, repeated.StatusCode);
            Assert.AreEqual(creations, remote.Creations);
        }
    }

    [TestMethod]
    public async Task OrdinaryTenantAdministratorCannotBootstrapAdministrator()
    {
        using var remote = new AdminApi("first-created");
        using var factory = new KeycloakApiFactory();
        using var host = Configure(factory, remote, bootstrap: new Bootstrap());
        using var client = Create(host);

        using var response = await PostFirstAdministrator(client, ActorToken(factory));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.AreEqual(0, remote.Calls);
    }

    private static async Task<HttpResponseMessage> PostFirstAdministrator(HttpClient client, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/tenants/{Tenant}/users/first-administrator")
        {
            Content = JsonContent.Create(new
            {
                userName = "portal-test", email = "admin@example.invalid", firstName = "Тест",
                lastName = "Администратор", role = "TenantAdministrator", tenantId = OtherTenant
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }

    private sealed class Bootstrap(bool unknown = false) : ITenantBootstrapStore
    {
        private Guid? reservation;
        public bool IsConfigured => true;
        public bool Completed { get; private set; }
        public bool Released { get; private set; }

        public Task<TenantBootstrapReservation> ReserveAsync(Guid tenantId, Guid reservationId, Guid actorId, CancellationToken cancellationToken)
        {
            Assert.AreEqual(Guid.Parse(Tenant), tenantId);
            Assert.AreEqual(Guid.Parse(Actor), actorId);
            if (unknown)
                return Task.FromResult(TenantBootstrapReservation.TenantUnavailable);
            if (reservation is not null)
                return Task.FromResult(TenantBootstrapReservation.AlreadyReserved);

            reservation = reservationId;
            return Task.FromResult(TenantBootstrapReservation.Reserved);
        }

        public Task CompleteAsync(Guid tenantId, Guid reservationId, Guid userId, CancellationToken cancellationToken)
        {
            Assert.AreEqual(reservation, reservationId);
            Assert.AreEqual(Guid.Parse(Engineer), userId);
            Completed = true;
            return Task.CompletedTask;
        }

        public Task ReleaseConflictAsync(Guid tenantId, Guid reservationId, CancellationToken cancellationToken)
        {
            Assert.AreEqual(reservation, reservationId);
            Released = true;
            reservation = null;
            return Task.CompletedTask;
        }
    }

    private static string ActorToken(KeycloakApiFactory factory) =>
        factory.Token(roles: [ApplicationRoles.Administrator], tenantIds: [Tenant], subject: Actor);

    private static WebApplicationFactory<Program> Configure(KeycloakApiFactory factory, AdminApi fake, bool enabled = true, ITenantBootstrapStore? bootstrap = null) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Keycloak:TenantClaimsEnabled"] = "true",
                    ["Keycloak:SaasTenantAdministrationEnabled"] = (bootstrap is not null).ToString(),
                    ["KeycloakAdministration:Enabled"] = enabled.ToString(),
                    ["KeycloakAdministration:ServiceClientId"] = "integration-only",
                    ["KeycloakAdministration:ServiceClientSecret"] = "fake-service-secret",
                    ["KeycloakAdministration:ApplicationClientUuid"] = Client
                }));
            builder.ConfigureServices(services =>
            {
                services.AddHttpClient("KeycloakAdministration").ConfigurePrimaryHttpMessageHandler(() => fake);
                if (bootstrap is not null)
                    services.AddSingleton(bootstrap);
            });
        });

    private static HttpClient Create(WebApplicationFactory<Program> host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private static async Task<HttpResponseMessage> Put(HttpClient client, string path, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, path);
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }

    private sealed class AdminApi(string scenario = "") : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public int Writes { get; private set; }
        public int Creations { get; private set; }
        public int Activations { get; private set; }
        public int InvitationRequests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var uri = request.RequestUri!;
            Assert.AreEqual("https", uri.Scheme);
            Assert.AreEqual("auth.makar-star.space", uri.Host);
            var path = uri.AbsolutePath;
            if (path == "/realms/training/protocol/openid-connect/token")
            {
                Assert.AreEqual(HttpMethod.Post, request.Method);
                var form = await request.Content!.ReadAsStringAsync(cancellationToken);
                StringAssert.Contains(form, "grant_type=client_credentials");
                StringAssert.Contains(form, "client_id=integration-only");
                Assert.IsNull(request.Headers.Authorization);
                return Json(new { access_token = "fake-service-token" });
            }

            Assert.AreEqual("fake-service-token", request.Headers.Authorization?.Parameter);
            var targetMappings = $"{AdminRoot}/users/{Engineer}/role-mappings/clients/{Client}";
            if (request.Method == HttpMethod.Post && path == $"{AdminRoot}/users")
            {
                Creations++;
                using var body = await JsonDocument.ParseAsync(await request.Content!.ReadAsStreamAsync(cancellationToken),
                    cancellationToken: cancellationToken);
                var user = body.RootElement;
                Assert.IsFalse(user.GetProperty("enabled").GetBoolean());
                Assert.IsFalse(user.TryGetProperty("credentials", out _));
                Assert.AreEqual(Tenant, user.GetProperty("attributes").GetProperty("itsm_nc_tenant_id")[0].GetString());
                Assert.AreEqual("portal-test", user.GetProperty("username").GetString());
                if (scenario is "portal-conflict" or "first-conflict")
                    return new HttpResponseMessage(HttpStatusCode.Conflict);

                var created = new HttpResponseMessage(HttpStatusCode.Created);
                created.Headers.Location = scenario == "portal-wrong-location"
                    ? new Uri($"https://wrong.example{AdminRoot}/users/{Engineer}")
                    : new Uri($"{AdminRoot}/users/{Engineer}", UriKind.Relative);
                return created;
            }

            if (request.Method == HttpMethod.Put && path == $"{AdminRoot}/users/{Engineer}/execute-actions-email")
            {
                InvitationRequests++;
                Assert.AreEqual("?lifespan=900", uri.Query);
                using var body = await JsonDocument.ParseAsync(await request.Content!.ReadAsStreamAsync(cancellationToken),
                    cancellationToken: cancellationToken);
                CollectionAssert.AreEquivalent(new[] { "VERIFY_EMAIL", "UPDATE_PASSWORD" },
                    body.RootElement.EnumerateArray().Select(value => value.GetString()).ToArray());
                return new HttpResponseMessage(scenario == "invite-smtp-failed"
                    ? HttpStatusCode.BadRequest
                    : HttpStatusCode.NoContent);
            }

            if (request.Method == HttpMethod.Put)
            {
                Assert.AreEqual($"{AdminRoot}/users/{Engineer}", path);
                Assert.AreEqual(1, Writes);
                using var body = await JsonDocument.ParseAsync(await request.Content!.ReadAsStreamAsync(cancellationToken),
                    cancellationToken: cancellationToken);
                Assert.IsTrue(body.RootElement.GetProperty("enabled").GetBoolean());
                Activations++;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (request.Method == HttpMethod.Post)
            {
                Assert.AreEqual(targetMappings, path);
                using var body = await JsonDocument.ParseAsync(await request.Content!.ReadAsStreamAsync(cancellationToken),
                    cancellationToken: cancellationToken);
                var posted = body.RootElement.EnumerateArray().Single();
                Assert.AreEqual(scenario.StartsWith("first-") ? ApplicationRoles.Administrator
                    : scenario.StartsWith("portal") ? ApplicationRoles.PortalUser : ApplicationRoles.Supervisor,
                    posted.GetProperty("name").GetString());
                Assert.AreEqual(Role, posted.GetProperty("id").GetString());
                if (scenario is "upstream-rejected" or "portal-failed-role" or "first-upstream-failure")
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                Writes++;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return path switch
            {
                $"{AdminRoot}/clients/{Client}" => Json(new
                    { id = Client, clientId = scenario == "wrong-client" ? "service-desk" : "student-service" }),
                $"{AdminRoot}/users/{Actor}" when scenario.StartsWith("first-") => Json(new { id = Actor, enabled = true }),
                $"{AdminRoot}/users/{Actor}" => Account(Actor, true, scenario == "stale-actor-tenant" ? [OtherTenant] : [Tenant]),
                $"{AdminRoot}/users/{Engineer}" when scenario == "missing" => new HttpResponseMessage(HttpStatusCode.NotFound),
                $"{AdminRoot}/users/{Engineer}" when scenario.StartsWith("invite") => Json(new
                {
                    id = Engineer, enabled = true, email = "portal@example.invalid",
                    emailVerified = scenario == "invite-verified",
                    requiredActions = scenario == "invite-no-actions" ? Array.Empty<string>() : new[] { "VERIFY_EMAIL", "UPDATE_PASSWORD" },
                    attributes = new Dictionary<string, string[]> { ["itsm_nc_tenant_id"] = [scenario == "invite-foreign" ? OtherTenant : Tenant] }
                }),
                $"{AdminRoot}/users/{Engineer}/credentials" => Json(scenario == "invite-credentials"
                    ? new object[] { new { type = "password" } } : []),
                $"{AdminRoot}/users/{Engineer}" when scenario.StartsWith("portal") || scenario.StartsWith("first-") => Account(Engineer, false, [Tenant]),
                $"{AdminRoot}/users/{Engineer}" => Account(Engineer, scenario != "disabled",
                    scenario == "foreign" ? [OtherTenant] : scenario == "invalid-tenant" ? [Tenant, OtherTenant] : [Tenant]),
                $"{AdminRoot}/users/{Actor}/role-mappings/clients/{Client}/composite" when scenario.StartsWith("first-") =>
                    Json(new[] { ClientRole(scenario == "first-stale-role" ? ApplicationRoles.Administrator : ApplicationRoles.TenantAdministrator) }),
                $"{AdminRoot}/users/{Actor}/role-mappings/clients/{Client}/composite" =>
                    Json(new[] { ClientRole(scenario is "stale-actor-role" or "portal-stale-admin" ? ApplicationRoles.PortalUser : ApplicationRoles.Administrator) }),
                var mapping when mapping == targetMappings + "/composite" && scenario.StartsWith("first-") =>
                    Json(Writes > 0 ? new[] { ClientRole(ApplicationRoles.Administrator) } : Array.Empty<object>()),
                var mapping when mapping == targetMappings + "/composite" && scenario.StartsWith("invite") =>
                    Json(new[] { ClientRole(scenario == "invite-engineer" ? ApplicationRoles.SupportEngineer : ApplicationRoles.PortalUser) }),
                var mapping when mapping == targetMappings + "/composite" && scenario.StartsWith("portal") =>
                    Json(scenario == "portal-default-admin" ? new[] { ClientRole(ApplicationRoles.Administrator) }
                        : Writes > 0 ? new[] { ClientRole(ApplicationRoles.PortalUser) } : Array.Empty<object>()),
                var mapping when mapping == targetMappings + "/composite" =>
                    Json(Writes > 0
                        ? new[] { ClientRole(ApplicationRoles.SupportEngineer), ClientRole(ApplicationRoles.Supervisor) }
                        : new[] { ClientRole(scenario == "non-engineer" ? ApplicationRoles.PortalUser : ApplicationRoles.SupportEngineer) }),
                $"{AdminRoot}/clients/{Client}/roles/Administrator" => Json(ClientRole(ApplicationRoles.Administrator)),
                $"{AdminRoot}/clients/{Client}/roles/PortalUser" => Json(ClientRole(ApplicationRoles.PortalUser)),
                $"{AdminRoot}/clients/{Client}/roles/Supervisor" =>
                    Json(ClientRole(ApplicationRoles.Supervisor, scenario == "composite-role")),
                _ => throw new InvalidOperationException("Неожиданный маршрут административного API Keycloak.")
            };
        }

        private static HttpResponseMessage Account(string id, bool enabled, string[] tenantIds) =>
            Json(new { id, enabled, attributes = new Dictionary<string, string[]> { ["itsm_nc_tenant_id"] = tenantIds } });

        private static object ClientRole(string name, bool composite = false) =>
            new { id = Role, name, composite, clientRole = true, containerId = Client };

        private static HttpResponseMessage Json(object body) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
