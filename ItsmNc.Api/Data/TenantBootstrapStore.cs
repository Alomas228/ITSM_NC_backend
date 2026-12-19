using Npgsql;

namespace ItsmNc.Api.Data;

public enum TenantBootstrapReservation
{
    Reserved,
    TenantUnavailable,
    AlreadyReserved
}

public interface ITenantBootstrapStore
{
    bool IsConfigured { get; }

    Task<TenantBootstrapReservation> ReserveAsync(Guid tenantId, Guid reservationId, Guid actorId, CancellationToken cancellationToken);
    Task CompleteAsync(Guid tenantId, Guid reservationId, Guid userId, CancellationToken cancellationToken);
    Task ReleaseConflictAsync(Guid tenantId, Guid reservationId, CancellationToken cancellationToken);
}

internal sealed class TenantBootstrapStore(IConfiguration configuration) : ITenantBootstrapStore
{
    private readonly string? connectionString = configuration.GetConnectionString("TenantsDatabase");

    public bool IsConfigured => !string.IsNullOrWhiteSpace(connectionString);

    public async Task<TenantBootstrapReservation> ReserveAsync(
        Guid tenantId, Guid reservationId, Guid actorId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        // Условный UPDATE фиксируется до запроса к Keycloak и допускает только одну резервацию.
        await using var command = new NpgsqlCommand("""
            UPDATE itsm_tenant_bootstrap
            SET reservation_id = @reservation, reserved_at = CURRENT_TIMESTAMP, reserved_by = @actor
            WHERE tenant_id = @tenant AND enabled AND reservation_id IS NULL AND first_administrator_id IS NULL
            """, connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("reservation", reservationId);
        command.Parameters.AddWithValue("actor", actorId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 1)
            return TenantBootstrapReservation.Reserved;

        await using var tenant = new NpgsqlCommand(
            "SELECT enabled FROM itsm_tenant_bootstrap WHERE tenant_id = @tenant", connection);
        tenant.Parameters.AddWithValue("tenant", tenantId);
        return await tenant.ExecuteScalarAsync(cancellationToken) is true
            ? TenantBootstrapReservation.AlreadyReserved
            : TenantBootstrapReservation.TenantUnavailable;
    }

    public Task CompleteAsync(Guid tenantId, Guid reservationId, Guid userId, CancellationToken cancellationToken) =>
        UpdateReservationAsync("""
            UPDATE itsm_tenant_bootstrap SET first_administrator_id = @user_id
            WHERE tenant_id = @tenant AND reservation_id = @reservation AND first_administrator_id IS NULL
            """, tenantId, reservationId, userId, cancellationToken);

    public Task ReleaseConflictAsync(Guid tenantId, Guid reservationId, CancellationToken cancellationToken) =>
        UpdateReservationAsync("""
            UPDATE itsm_tenant_bootstrap SET reservation_id = NULL, reserved_at = NULL, reserved_by = NULL
            WHERE tenant_id = @tenant AND reservation_id = @reservation AND first_administrator_id IS NULL
            """, tenantId, reservationId, null, cancellationToken);

    private async Task UpdateReservationAsync(string sql, Guid tenantId, Guid reservationId, Guid? userId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("reservation", reservationId);
        if (userId is { } id)
            command.Parameters.AddWithValue("user_id", id);

        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Состояние резервирования первого администратора изменилось.");
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
