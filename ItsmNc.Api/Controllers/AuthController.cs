using System.Security.Claims;
using ItsmNc.Api.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace ItsmNc.Api.Controllers;

[ApiController]
[Route("api/auth")]
[Authorize]
public sealed class AuthController(
    IOptions<KeycloakOptions> options, IAuthorizationService authorization) : ControllerBase
{
    [HttpGet("me")]
    [ProducesResponseType<CurrentUserResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public ActionResult<CurrentUserResponse> Me() => ReadProfile();

    [HttpGet("tenants/{tenantId:guid}/me")]
    [ProducesResponseType<CurrentUserResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<CurrentUserResponse>> MeForTenant(Guid tenantId)
    {
        var access = await authorization.AuthorizeAsync(User, tenantId, TenantMemberRequirement.Policy);
        if (!access.Succeeded)
            return Forbid();

        return ReadProfile();
    }

    private CurrentUserResponse ReadProfile()
    {
        var roles = User.FindAll(ClaimTypes.Role)
            .Select(claim => claim.Value)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        var subject = User.FindFirstValue("sub")!;
        var access = ApplicationAccess.From(User, options.Value);
        ApiAccessAudit.RecordProfileAccess(HttpContext, subject);

        return new CurrentUserResponse(
            subject,
            User.FindFirstValue("preferred_username"),
            roles,
            User.FindFirstValue("team_slug"),
            access.Roles,
            access.TenantId);
    }
}

public sealed record CurrentUserResponse(
    string Subject,
    string? UserName,
    IReadOnlyList<string> Roles,
    string? TeamSlug,
    IReadOnlyList<string> ApplicationRoles,
    Guid? TenantId);
