using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace ItsmNc.Api.Authentication;

internal sealed class TenantMemberRequirement : IAuthorizationRequirement
{
    internal const string Policy = "TenantMember";
}

internal sealed class TenantMemberAuthorization(IOptions<KeycloakOptions> options)
    : AuthorizationHandler<TenantMemberRequirement, Guid>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context, TenantMemberRequirement requirement, Guid tenantId)
    {
        if (ApplicationAccess.From(context.User, options.Value).TenantId == tenantId)
            context.Succeed(requirement);

        return Task.CompletedTask;
    }
}
