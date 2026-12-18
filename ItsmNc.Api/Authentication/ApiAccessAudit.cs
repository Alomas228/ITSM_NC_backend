using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace ItsmNc.Api.Authentication;

internal static partial class ApiAccessAudit
{
    internal static Task OnChallenge(JwtBearerChallengeContext context)
    {
        if (context.HttpContext.GetEndpoint() is not RouteEndpoint endpoint)
            return Task.CompletedTask;

        var reason = context.AuthenticateFailure switch
        {
            null => "credentials_missing",
            SecurityTokenExpiredException => "token_expired",
            SecurityTokenNotYetValidException => "token_not_yet_valid",
            SecurityTokenInvalidIssuerException => "invalid_issuer",
            SecurityTokenInvalidAudienceException => "invalid_audience",
            SecurityTokenSignatureKeyNotFoundException => "signing_key_not_found",
            SecurityTokenInvalidSignatureException => "invalid_signature",
            _ => "token_validation_failed"
        };

        // В журнал попадает код причины. Сообщения исключений могут содержать данные токена.
        AuthenticationRejected(GetLogger(context.HttpContext), endpoint.RoutePattern.RawText,
            context.HttpContext.TraceIdentifier, reason);
        return Task.CompletedTask;
    }

    internal static Task OnForbidden(ForbiddenContext context)
    {
        if (context.HttpContext.GetEndpoint() is RouteEndpoint endpoint)
        {
            AuthorizationDenied(GetLogger(context.HttpContext), endpoint.RoutePattern.RawText,
                context.HttpContext.TraceIdentifier, context.HttpContext.User.FindFirstValue("sub"));
        }

        return Task.CompletedTask;
    }

    internal static void RecordProfileAccess(HttpContext context, string subject) =>
        ProfileAccessed(GetLogger(context), context.TraceIdentifier, subject);

    private static ILogger GetLogger(HttpContext context) => context.RequestServices
        .GetRequiredService<ILoggerFactory>()
        .CreateLogger("ItsmNc.Api.Authentication.AccessAudit");

    [LoggerMessage(EventId = 4100, Level = LogLevel.Information,
        Message = "API отклонил аутентификацию для {Route} ({TraceId}). Причина: {Reason}.")]
    private static partial void AuthenticationRejected(ILogger logger, string? route, string traceId, string reason);

    [LoggerMessage(EventId = 4101, Level = LogLevel.Information,
        Message = "API запретил доступ к {Route} ({TraceId}) для пользователя {Subject}.")]
    private static partial void AuthorizationDenied(ILogger logger, string? route, string traceId, string? subject);

    [LoggerMessage(EventId = 4102, Level = LogLevel.Information,
        Message = "Пользователь {Subject} получил свой профиль ({TraceId}).")]
    private static partial void ProfileAccessed(ILogger logger, string traceId, string subject);
}
