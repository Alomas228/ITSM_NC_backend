using System.Security.Claims;
using System.Text.Json;
using ItsmNc.Api.Authentication;
using ItsmNc.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace ItsmNc.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/tenants/{tenantId:guid}/users")]
public sealed partial class TenantUsersController(
    IOptions<KeycloakOptions> keycloak,
    IOptions<KeycloakAdministrationOptions> options,
    KeycloakAdministrationClient administration,
    IAuthorizationService authorization,
    ILogger<TenantUsersController> logger) : ControllerBase
{
    [HttpPut("{userId:guid}/roles/supervisor")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> AssignSupervisor(Guid tenantId, Guid userId, CancellationToken cancellationToken)
    {
        var access = ApplicationAccess.From(User, keycloak.Value);
        if (access.TenantId != tenantId
            || !access.Roles.Contains(ApplicationRoles.Administrator, StringComparer.Ordinal)
            || !Guid.TryParseExact(User.FindFirstValue("sub"), "D", out var actorId) || actorId == Guid.Empty
            || actorId == userId)
        {
            return Forbid();
        }

        if (!options.Value.Enabled)
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Управление ролями Keycloak выключено.");

        try
        {
            var session = await administration.OpenAsync(cancellationToken);
            var actor = await session.FindAccountAsync(actorId, cancellationToken);
            if (actor is not { Enabled: true } || actor.TenantId != tenantId)
                return Forbid();

            var actorRoles = await session.ReadRolesAsync(actorId, cancellationToken);
            if (!actorRoles.Contains(ApplicationRoles.Administrator) || actorRoles.Contains(ApplicationRoles.TenantAdministrator))
                return Forbid();

            var target = await session.FindAccountAsync(userId, cancellationToken);
            if (target is not { Enabled: true } || target.TenantId != tenantId)
                return NotFound();

            var targetRoles = await session.ReadRolesAsync(userId, cancellationToken);
            var operation = new RoleAssignmentTarget(tenantId, ApplicationRoles.Supervisor,
                userId.ToString("D"), targetRoles.Contains(ApplicationRoles.SupportEngineer)
                    && !targetRoles.Contains(ApplicationRoles.TenantAdministrator), false);
            var permitted = await authorization.AuthorizeAsync(User, operation, RoleAssignmentTarget.Policy);
            if (!permitted.Succeeded)
                return Forbid();

            if (!targetRoles.Contains(ApplicationRoles.Supervisor))
            {
                await session.AddSupervisorAsync(userId, cancellationToken);
                SupervisorAssigned(logger, actorId, userId, tenantId, HttpContext.TraceIdentifier);
            }

            return NoContent();
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or NotSupportedException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            AdministrationFailed(logger, HttpContext.TraceIdentifier, exception.GetType().Name);
            return Problem(statusCode: StatusCodes.Status502BadGateway, title: "Не удалось подтвердить назначение роли в Keycloak.");
        }
    }

    [LoggerMessage(EventId = 4110, Level = LogLevel.Information,
        Message = "Администратор {ActorId} назначил руководителя {UserId} в тенанте {TenantId} ({TraceId}).")]
    private static partial void SupervisorAssigned(ILogger logger, Guid actorId, Guid userId, Guid tenantId, string traceId);

    [LoggerMessage(EventId = 4111, Level = LogLevel.Warning,
        Message = "Ошибка административного запроса к Keycloak ({TraceId}). Категория: {ErrorCategory}.")]
    private static partial void AdministrationFailed(ILogger logger, string traceId, string errorCategory);
}
