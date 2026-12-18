using System.Security.Claims;
using ItsmNc.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace ItsmNc.Api.Authentication;

// Backend заполняет ресурс из доверенных сведений о целевом пользователе и тенанте.
public sealed record RoleAssignmentTarget(
    Guid TenantId,
    string RequestedRole,
    string? ExistingUserSubject,
    bool ExistingUserIsSupportEngineer,
    bool FirstAdministratorSlotReserved)
{
    public const string Policy = "AssignApplicationRole";
}

internal sealed class RoleAssignmentRequirement : IAuthorizationRequirement;

internal sealed class RoleAssignmentAuthorization(IOptions<KeycloakOptions> options)
    : AuthorizationHandler<RoleAssignmentRequirement, RoleAssignmentTarget>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context, RoleAssignmentRequirement requirement, RoleAssignmentTarget target)
    {
        if (target.TenantId == Guid.Empty)
            return Task.CompletedTask;

        var actor = ApplicationAccess.From(context.User, options.Value);
        var isNewUser = target.ExistingUserSubject is null;
        var isAdministratorOfTargetTenant = actor.TenantId == target.TenantId
            && actor.Roles.Contains(ApplicationRoles.Administrator, StringComparer.Ordinal);

        var allowed = target.RequestedRole switch
        {
            ApplicationRoles.Administrator => isNewUser
                && target.FirstAdministratorSlotReserved
                && actor.Roles.Contains(ApplicationRoles.TenantAdministrator, StringComparer.Ordinal),
            ApplicationRoles.PortalUser => isNewUser && isAdministratorOfTargetTenant,
            ApplicationRoles.Supervisor => isAdministratorOfTargetTenant
                && !string.IsNullOrWhiteSpace(target.ExistingUserSubject)
                && target.ExistingUserIsSupportEngineer
                && target.ExistingUserSubject != context.User.FindFirstValue("sub"),
            _ => false
        };

        if (allowed)
            context.Succeed(requirement);

        return Task.CompletedTask;
    }
}
