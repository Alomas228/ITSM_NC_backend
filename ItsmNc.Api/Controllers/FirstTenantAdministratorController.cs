using System.Security.Claims;
using System.Text.Json;
using ItsmNc.Api.Authentication;
using ItsmNc.Api.Data;
using ItsmNc.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Npgsql;

namespace ItsmNc.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/tenants/{tenantId:guid}/users/first-administrator")]
public sealed partial class FirstTenantAdministratorController(
    IOptions<KeycloakOptions> keycloak,
    IOptions<KeycloakAdministrationOptions> options,
    KeycloakAdministrationClient administration,
    ITenantBootstrapStore bootstrap,
    IAuthorizationService authorization,
    ILogger<FirstTenantAdministratorController> logger) : ControllerBase
{
    [HttpPost]
    [ProducesResponseType<FirstTenantAdministratorCreated>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Create(Guid tenantId, CreateTenantUserRequest request,
        CancellationToken cancellationToken)
    {
        var access = ApplicationAccess.From(User, keycloak.Value);
        if (tenantId == Guid.Empty || !access.Roles.Contains(ApplicationRoles.TenantAdministrator)
            || !Guid.TryParseExact(User.FindFirstValue("sub"), "D", out var actorId) || actorId == Guid.Empty)
            return Forbid();

        if (!options.Value.Enabled || !bootstrap.IsConfigured)
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Создание первого администратора недоступно.");

        var reservationId = Guid.NewGuid();
        try
        {
            var session = await administration.OpenAsync(cancellationToken);
            var actor = await session.FindAccountAsync(actorId, cancellationToken);
            if (actor is not { Enabled: true } || actor.Attributes?.ContainsKey(ApplicationAccess.TenantIdClaim) == true)
                return Forbid();

            var actorRoles = await session.ReadRolesAsync(actorId, cancellationToken);
            if (!actorRoles.Contains(ApplicationRoles.TenantAdministrator))
                return Forbid();

            var reservation = await bootstrap.ReserveAsync(tenantId, reservationId, actorId, cancellationToken);
            if (reservation == TenantBootstrapReservation.TenantUnavailable)
                return NotFound();
            if (reservation != TenantBootstrapReservation.Reserved)
                return Problem(statusCode: StatusCodes.Status409Conflict, title: "Первый администратор уже создан или зарезервирован.");

            var target = new RoleAssignmentTarget(tenantId, ApplicationRoles.Administrator, null, false, true);
            if (!(await authorization.AuthorizeAsync(User, target, RoleAssignmentTarget.Policy)).Succeeded)
                return Forbid();

            var userId = await session.CreateFirstAdministratorAsync(tenantId, request.UserName.Trim(), request.Email.Trim(),
                request.FirstName.Trim(), request.LastName.Trim(), cancellationToken);

            if (userId is null)
            {
                // Keycloak подтвердил конфликт при создании. Запрос не создал новую учётную запись.
                await bootstrap.ReleaseConflictAsync(tenantId, reservationId, cancellationToken);
                return Problem(statusCode: StatusCodes.Status409Conflict, title: "Учётная запись с указанными данными уже существует.");
            }

            await bootstrap.CompleteAsync(tenantId, reservationId, userId.Value, cancellationToken);
            AdministratorCreated(logger, tenantId, userId.Value, reservationId);
            return StatusCode(StatusCodes.Status201Created, new FirstTenantAdministratorCreated(userId.Value, tenantId));
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or NotSupportedException
            || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            BootstrapFailed(logger, tenantId, reservationId, exception.GetType().Name);
            return Problem(statusCode: StatusCodes.Status502BadGateway, title: "Keycloak не подтвердил создание первого администратора.");
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or InvalidOperationException or ArgumentException)
        {
            BootstrapFailed(logger, tenantId, reservationId, exception.GetType().Name);
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Не удалось подтвердить состояние первого администратора.");
        }
    }

    [LoggerMessage(EventId = 4114, Level = LogLevel.Information,
        Message = "В тенанте {TenantId} создан первый администратор {UserId}. Резервирование {ReservationId}.")]
    private static partial void AdministratorCreated(ILogger logger, Guid tenantId, Guid userId, Guid reservationId);

    [LoggerMessage(EventId = 4115, Level = LogLevel.Warning,
        Message = "Ошибка создания первого администратора тенанта {TenantId}. Резервирование {ReservationId}. Категория {Category}.")]
    private static partial void BootstrapFailed(ILogger logger, Guid tenantId, Guid reservationId, string category);
}

public sealed record FirstTenantAdministratorCreated(Guid UserId, Guid TenantId);
