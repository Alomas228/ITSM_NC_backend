using System.Security.Claims;
using ItsmNc.Api.Authentication;
using ItsmNc.Api.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ItsmNc.Api.Tests;

[TestClass]
public sealed class RoleAssignmentTests
{
    private static readonly Guid TenantA = Guid.Parse("5e6329f6-6e86-4977-be55-47d95a2b8038");
    private static readonly Guid TenantB = Guid.Parse("99c2d10a-9612-43fa-9f22-64c9b9ae81bc");

    [TestMethod]
    public async Task TenantAdministratorCreatesOnlyFirstAdministrator()
    {
        using var factory = new KeycloakApiFactory();
        using var host = EnableTenants(factory, saas: true);
        using var scope = host.Services.CreateScope();
        var actor = await Authenticate(scope.ServiceProvider,
            factory.Token(roles: [ApplicationRoles.TenantAdministrator]));
        var authorization = scope.ServiceProvider.GetRequiredService<IAuthorizationService>();
        var firstAdmin = new RoleAssignmentTarget(TenantA, ApplicationRoles.Administrator, null, false, true);

        Assert.IsTrue(await CanAssign(authorization, actor, firstAdmin));
        Assert.IsFalse(await CanAssign(authorization, actor, firstAdmin with { FirstAdministratorSlotReserved = false }));
        Assert.IsFalse(await CanAssign(authorization, actor, firstAdmin with { ExistingUserSubject = "existing-admin" }));
        Assert.IsFalse(await CanAssign(authorization, actor, firstAdmin with { TenantId = Guid.Empty }));
        Assert.IsFalse(await CanAssign(authorization, actor, firstAdmin with { RequestedRole = ApplicationRoles.PortalUser }));
        Assert.IsFalse(await CanAssign(authorization, actor, firstAdmin with { RequestedRole = ApplicationRoles.TenantAdministrator }));
    }

    [TestMethod]
    public async Task TenantAdminCreatesPortalAccountsAndAppointsOnlyAnEngineerFromOwnTenant()
    {
        using var factory = new KeycloakApiFactory();
        using var host = EnableTenants(factory, saas: false);
        using var scope = host.Services.CreateScope();
        var actor = await Authenticate(scope.ServiceProvider, factory.Token(
            roles: [ApplicationRoles.Administrator], tenantIds: [TenantA.ToString()]));
        var authorization = scope.ServiceProvider.GetRequiredService<IAuthorizationService>();
        var portal = new RoleAssignmentTarget(TenantA, ApplicationRoles.PortalUser, null, false, false);
        var supervisor = new RoleAssignmentTarget(TenantA, ApplicationRoles.Supervisor, "existing-engineer", true, false);

        Assert.IsTrue(await CanAssign(authorization, actor, portal));
        Assert.IsTrue(await CanAssign(authorization, actor, supervisor));
        Assert.IsFalse(await CanAssign(authorization, actor, portal with { ExistingUserSubject = "existing-user" }));
        Assert.IsFalse(await CanAssign(authorization, actor, portal with { TenantId = TenantB }));
        Assert.IsFalse(await CanAssign(authorization, actor, supervisor with { TenantId = TenantB }));
        Assert.IsFalse(await CanAssign(authorization, actor, supervisor with { ExistingUserIsSupportEngineer = false }));
        Assert.IsFalse(await CanAssign(authorization, actor, supervisor with { ExistingUserSubject = "integration-subject" }));
        Assert.IsFalse(await CanAssign(authorization, actor, portal with { RequestedRole = ApplicationRoles.SupportEngineer }));
        Assert.IsFalse(await CanAssign(authorization, actor, portal with
        {
            RequestedRole = ApplicationRoles.Administrator,
            FirstAdministratorSlotReserved = true
        }));
    }

    [TestMethod]
    [DataRow(ApplicationRoles.SupportEngineer)]
    [DataRow(ApplicationRoles.PortalUser)]
    [DataRow(ApplicationRoles.TenantAdministrator)]
    [DataRow("admin")]
    public async Task OtherRolesCannotCreateAccounts(string role)
    {
        using var factory = new KeycloakApiFactory();
        using var host = EnableTenants(factory, saas: false);
        using var scope = host.Services.CreateScope();
        var actor = await Authenticate(scope.ServiceProvider,
            factory.Token(roles: [role], tenantIds: role == ApplicationRoles.TenantAdministrator ? [] : [TenantA.ToString()]));
        var authorization = scope.ServiceProvider.GetRequiredService<IAuthorizationService>();

        Assert.IsFalse(await CanAssign(authorization, actor,
            new RoleAssignmentTarget(TenantA, ApplicationRoles.PortalUser, null, false, false)));
        Assert.IsFalse(await CanAssign(authorization, actor,
            new RoleAssignmentTarget(TenantA, ApplicationRoles.Administrator, null, false, true)));
    }

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> EnableTenants(
        KeycloakApiFactory factory, bool saas) => factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Keycloak:TenantClaimsEnabled"] = "true",
                    ["Keycloak:SaasTenantAdministrationEnabled"] = saas.ToString()
                })));

    private static async Task<ClaimsPrincipal> Authenticate(IServiceProvider services, string token)
    {
        var request = new DefaultHttpContext { RequestServices = services };
        request.Request.Headers.Authorization = "Bearer " + token;
        var result = await request.AuthenticateAsync();
        Assert.IsTrue(result.Succeeded);
        return result.Principal!;
    }

    private static async Task<bool> CanAssign(IAuthorizationService authorization,
        ClaimsPrincipal actor, RoleAssignmentTarget target) =>
        (await authorization.AuthorizeAsync(actor, target, RoleAssignmentTarget.Policy)).Succeeded;
}
