using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using ItsmNc.Api.Models;
using Microsoft.Extensions.Options;

namespace ItsmNc.Api.Authentication;

public sealed class KeycloakAdministrationClient(
    IHttpClientFactory factory,
    IOptions<KeycloakOptions> keycloak,
    IOptions<KeycloakAdministrationOptions> options)
{
    internal static IServiceCollection AddKeycloakAdministration(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<KeycloakAdministrationOptions>()
            .Bind(configuration.GetSection(KeycloakAdministrationOptions.Section))
            .Validate<IOptions<KeycloakOptions>>((admin, auth) =>
                !admin.Enabled || (auth.Value.TenantClaimsEnabled
                    && admin.ApplicationClientUuid != Guid.Empty
                    && !string.IsNullOrWhiteSpace(admin.ServiceClientId)
                    && !string.IsNullOrWhiteSpace(admin.ServiceClientSecret)
                    && admin.ServiceClientId != auth.Value.ClientId
                    && TryGetAdminRoot(auth.Value.Authority, out _)),
                "Для KeycloakAdministration нужны отдельный сервисный клиент с секретом, UUID клиента приложения, адрес realm и проверка тенанта.")
            .ValidateOnStart();

        services.AddHttpClient(KeycloakAdministrationOptions.HttpClientName, client =>
                client.Timeout = TimeSpan.FromSeconds(5))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            })
            .RedactLoggedHeaders(_ => true);
        services.AddScoped<KeycloakAdministrationClient>();
        return services;
    }

    private static bool TryGetAdminRoot(string authority, out Uri? root)
    {
        root = null;
        if (!Uri.TryCreate(authority, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps)
            return false;

        var path = address.AbsolutePath.TrimEnd('/');
        var separator = path.LastIndexOf("/realms/", StringComparison.Ordinal);
        if (separator < 0 || path[(separator + "/realms/".Length)..] is "" ||
            path[(separator + "/realms/".Length)..].Contains('/'))
            return false;

        root = new UriBuilder(address) { Path = path.Insert(separator, "/admin") + "/" }.Uri;
        return true;
    }

    internal async Task<Session> OpenAsync(CancellationToken cancellationToken)
    {
        if (!TryGetAdminRoot(keycloak.Value.Authority, out var root))
            throw new InvalidOperationException("Не настроен адрес административного API Keycloak.");

        var http = factory.CreateClient(KeycloakAdministrationOptions.HttpClientName);
        var tokenUrl = keycloak.Value.Authority.TrimEnd('/') + "/protocol/openid-connect/token";
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = options.Value.ServiceClientId,
            ["client_secret"] = options.Value.ServiceClientSecret
        });

        using var response = await http.PostAsync(tokenUrl, form, cancellationToken);
        var token = await ReadAsync<ServiceToken>(response, cancellationToken);
        if (string.IsNullOrWhiteSpace(token.AccessToken))
            throw new HttpRequestException("Keycloak не вернул токен сервисной учётной записи.");

        var session = new Session(http, root!, token.AccessToken, options.Value.ApplicationClientUuid);
        await session.VerifyClientAsync(keycloak.Value.ClientId, cancellationToken);
        return session;
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken)
            ?? throw new HttpRequestException("Keycloak вернул пустой ответ.");
    }

    private sealed record ServiceToken([property: JsonPropertyName("access_token")] string? AccessToken);
    private sealed record ClientRepresentation(Guid Id, string? ClientId);
    private sealed record RoleRepresentation(Guid Id, string? Name, bool ClientRole, bool Composite, Guid ContainerId);

    internal sealed record Account(Guid Id, bool Enabled, Dictionary<string, string[]>? Attributes)
    {
        internal Guid? TenantId => Attributes?.GetValueOrDefault(ApplicationAccess.TenantIdClaim) is [var value]
            && Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty ? id : null;
    }

    internal sealed class Session(HttpClient http, Uri root, string token, Guid clientId)
    {
        internal async Task VerifyClientAsync(string expectedClientId, CancellationToken cancellationToken)
        {
            using var response = await SendAsync(HttpMethod.Get, $"clients/{clientId:D}", cancellationToken);
            var client = await ReadAsync<ClientRepresentation>(response, cancellationToken);
            if (client.Id != clientId || client.ClientId != expectedClientId)
                throw new HttpRequestException("Настроен UUID другого клиента Keycloak.");
        }

        internal async Task<Account?> FindAccountAsync(Guid id, CancellationToken cancellationToken)
        {
            using var response = await SendAsync(HttpMethod.Get, $"users/{id:D}", cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;

            var account = await ReadAsync<Account>(response, cancellationToken);
            if (account.Id != id)
                throw new HttpRequestException("Keycloak вернул другую учётную запись.");

            return account;
        }

        internal async Task<HashSet<string>> ReadRolesAsync(Guid id, CancellationToken cancellationToken)
        {
            using var response = await SendAsync(HttpMethod.Get, $"{RoleMappings(id)}/composite", cancellationToken);
            var roles = await ReadAsync<RoleRepresentation[]>(response, cancellationToken);
            return roles.Where(role => role.ClientRole && role.ContainerId == clientId && role.Name is not null)
                .Select(role => role.Name!)
                .ToHashSet(StringComparer.Ordinal);
        }

        internal async Task AddSupervisorAsync(Guid id, CancellationToken cancellationToken)
        {
            using var roleResponse = await SendAsync(HttpMethod.Get,
                $"clients/{clientId:D}/roles/{ApplicationRoles.Supervisor}", cancellationToken);
            var role = await ReadAsync<RoleRepresentation>(roleResponse, cancellationToken);
            if (role.Id == Guid.Empty || role.ContainerId != clientId || !role.ClientRole || role.Composite
                || role.Name != ApplicationRoles.Supervisor)
            {
                throw new HttpRequestException("Keycloak вернул неподходящую роль руководителя.");
            }

            using var response = await SendAsync(HttpMethod.Post, RoleMappings(id), cancellationToken, JsonContent.Create(new[] { role }));
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.NoContent)
                throw new HttpRequestException("Keycloak не подтвердил назначение роли.");
        }

        private string RoleMappings(Guid id) => $"users/{id:D}/role-mappings/clients/{clientId:D}";

        private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path,
            CancellationToken cancellationToken, HttpContent? content = null)
        {
            using var request = new HttpRequestMessage(method, new Uri(root, path)) { Content = content };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            return await http.SendAsync(request, cancellationToken);
        }
    }
}
