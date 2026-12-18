using System.Security.Claims;
using ItsmNc.Api.Models;

namespace ItsmNc.Api.Authentication;

internal sealed record ApplicationAccess(Guid? TenantId, IReadOnlyList<string> Roles)
{
    internal const string TenantIdClaim = "itsm_nc_tenant_id";

    internal static ApplicationAccess From(ClaimsPrincipal user, KeycloakOptions options)
    {
        if (user.Identity?.IsAuthenticated != true || !options.TenantClaimsEnabled)
            return new(null, []);

        var tenantClaims = user.FindAll(TenantIdClaim).ToArray();
        if (user.IsInRole(ApplicationRoles.TenantAdministrator))
        {
            // Администратор платформы действует вне контекста отдельного тенанта.
            return options.SaasTenantAdministrationEnabled && tenantClaims.Length == 0
                ? new(null, [ApplicationRoles.TenantAdministrator])
                : new(null, []);
        }

        if (tenantClaims is not [{ ValueType: ClaimValueTypes.String } claim]
            || !Guid.TryParseExact(claim.Value, "D", out var tenantId) || tenantId == Guid.Empty)
        {
            return new(null, []);
        }

        var isEngineer = user.IsInRole(ApplicationRoles.SupportEngineer);
        var roles = user.FindAll(ClaimTypes.Role)
            .Select(role => role.Value)
            .Where(role => role is ApplicationRoles.Administrator or ApplicationRoles.SupportEngineer or ApplicationRoles.PortalUser
                || role == ApplicationRoles.Supervisor && isEngineer)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        return roles.Length > 0 ? new(tenantId, roles) : new(null, []);
    }
}
