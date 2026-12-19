using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using ItsmNc.Api.Authentication;
using ItsmNc.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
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
            if (!await IsCurrentTenantAdministrator(session, actorId, tenantId, cancellationToken))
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
        catch (Exception exception) when (IsAdministrationFailure(exception, cancellationToken))
        {
            AdministrationFailed(logger, HttpContext.TraceIdentifier, exception.GetType().Name);
            return Problem(statusCode: StatusCodes.Status502BadGateway, title: "Не удалось подтвердить назначение роли в Keycloak.");
        }
    }

    [HttpPost("portal")]
    [ProducesResponseType<PortalUserCreated>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> CreatePortalUser(Guid tenantId, CreatePortalUserRequest request,
        CancellationToken cancellationToken)
    {
        var permitted = await authorization.AuthorizeAsync(User,
            new RoleAssignmentTarget(tenantId, ApplicationRoles.PortalUser, null, false, false),
            RoleAssignmentTarget.Policy);
        if (!permitted.Succeeded || !Guid.TryParseExact(User.FindFirstValue("sub"), "D", out var actorId) || actorId == Guid.Empty)
            return Forbid();

        if (!options.Value.Enabled)
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Управление пользователями Keycloak выключено.");

        try
        {
            var session = await administration.OpenAsync(cancellationToken);
            if (!await IsCurrentTenantAdministrator(session, actorId, tenantId, cancellationToken))
                return Forbid();

            var id = await session.CreatePortalUserAsync(tenantId, request.UserName.Trim(), request.Email.Trim(),
                request.FirstName.Trim(), request.LastName.Trim(), cancellationToken);

            if (id is null)
                return Problem(statusCode: StatusCodes.Status409Conflict, title: "Учётная запись с указанными данными уже существует.");

            PortalUserCreatedLog(logger, actorId, id.Value, tenantId, HttpContext.TraceIdentifier);
            return StatusCode(StatusCodes.Status201Created, new PortalUserCreated(id.Value, tenantId));
        }
        catch (Exception exception) when (IsAdministrationFailure(exception, cancellationToken))
        {
            AdministrationFailed(logger, HttpContext.TraceIdentifier, exception.GetType().Name);
            return Problem(statusCode: StatusCodes.Status502BadGateway, title: "Не удалось подтвердить создание пользователя в Keycloak.");
        }
    }

    [HttpPost("{userId:guid}/portal-invitation")]
    [EnableRateLimiting("PortalInvitation")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> SendPortalInvitation(Guid tenantId, Guid userId,
        CancellationToken cancellationToken)
    {
        var access = ApplicationAccess.From(User, keycloak.Value);
        if (access.TenantId != tenantId || !access.Roles.Contains(ApplicationRoles.Administrator, StringComparer.Ordinal)
            || !Guid.TryParseExact(User.FindFirstValue("sub"), "D", out var actorId) || actorId == Guid.Empty || actorId == userId)
            return Forbid();

        if (!options.Value.Enabled)
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Управление пользователями Keycloak выключено.");

        try
        {
            var session = await administration.OpenAsync(cancellationToken);
            if (!await IsCurrentTenantAdministrator(session, actorId, tenantId, cancellationToken))
                return Forbid();

            var target = await session.FindAccountAsync(userId, cancellationToken);
            if (target is not { Enabled: true } || target.TenantId != tenantId)
                return NotFound();

            var roles = await session.ReadRolesAsync(userId, cancellationToken);
            if (!roles.SetEquals([ApplicationRoles.PortalUser]))
                return Forbid();

            if (!await session.SendInitialPortalInvitationAsync(target, cancellationToken))
                return Problem(statusCode: StatusCodes.Status409Conflict, title: "Учётная запись не ожидает первого входа.");

            PortalInvitationSent(logger, actorId, userId, tenantId, HttpContext.TraceIdentifier);
            return NoContent();
        }
        catch (Exception exception) when (IsAdministrationFailure(exception, cancellationToken))
        {
            AdministrationFailed(logger, HttpContext.TraceIdentifier, exception.GetType().Name);
            return Problem(statusCode: StatusCodes.Status502BadGateway, title: "Keycloak не подтвердил отправку приглашения.");
        }
    }

    [LoggerMessage(EventId = 4113, Level = LogLevel.Information,
        Message = "Администратор {ActorId} отправил приглашение {UserId} в тенанте {TenantId} ({TraceId}).")]
    private static partial void PortalInvitationSent(ILogger logger, Guid actorId, Guid userId, Guid tenantId, string traceId);

    private static async Task<bool> IsCurrentTenantAdministrator(KeycloakAdministrationClient.Session session,
        Guid actorId, Guid tenantId, CancellationToken cancellationToken)
    {
        var actor = await session.FindAccountAsync(actorId, cancellationToken);
        if (actor is not { Enabled: true } || actor.TenantId != tenantId)
            return false;

        var roles = await session.ReadRolesAsync(actorId, cancellationToken);
        return roles.Contains(ApplicationRoles.Administrator) && !roles.Contains(ApplicationRoles.TenantAdministrator);
    }

    private static bool IsAdministrationFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is HttpRequestException or JsonException or NotSupportedException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested;

    [LoggerMessage(EventId = 4112, Level = LogLevel.Information,
        Message = "Администратор {ActorId} создал пользователя портала {UserId} в тенанте {TenantId} ({TraceId}).")]
    private static partial void PortalUserCreatedLog(ILogger logger, Guid actorId, Guid userId, Guid tenantId, string traceId);

    [LoggerMessage(EventId = 4110, Level = LogLevel.Information,
        Message = "Администратор {ActorId} назначил руководителя {UserId} в тенанте {TenantId} ({TraceId}).")]
    private static partial void SupervisorAssigned(ILogger logger, Guid actorId, Guid userId, Guid tenantId, string traceId);

    [LoggerMessage(EventId = 4111, Level = LogLevel.Warning,
        Message = "Ошибка административного запроса к Keycloak ({TraceId}). Категория: {ErrorCategory}.")]
    private static partial void AdministrationFailed(ILogger logger, string traceId, string errorCategory);
}

public sealed record CreatePortalUserRequest(
    [Required, StringLength(100)] string UserName,
    [Required, EmailAddress, StringLength(254)] string Email,
    [Required, StringLength(100)] string FirstName,
    [Required, StringLength(100)] string LastName);

public sealed record PortalUserCreated(Guid UserId, Guid TenantId);
