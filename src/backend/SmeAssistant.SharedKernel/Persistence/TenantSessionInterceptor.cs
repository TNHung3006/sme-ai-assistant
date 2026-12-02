using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.SharedKernel.Persistence;

public sealed class TenantSessionInterceptor : DbTransactionInterceptor
{
    public const string SetSessionContextSql =
        "SELECT set_config('app.current_tenant_id', @tenant_id, true), " +
        "set_config('app.current_user_id', @user_id, true), " +
        "set_config('app.current_role', @role, true);";

    private readonly ITenantContext _tenantContext;

    public TenantSessionInterceptor(ITenantContext tenantContext)
    {
        ArgumentNullException.ThrowIfNull(tenantContext);
        _tenantContext = tenantContext;
    }

    public static string BuildLocalSetConfigSql() => SetSessionContextSql;

    public static IReadOnlyDictionary<string, string> BuildLocalSetConfigParameters(ITenantContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.TenantId.HasValue)
        {
            throw new InvalidOperationException("Cannot build tenant session parameters when TenantId is null.");
        }

        return new Dictionary<string, string>
        {
            ["@tenant_id"] = context.TenantId.Value.ToString("D"),
            ["@user_id"] = context.UserId?.ToString("D") ?? string.Empty,
            ["@role"] = context.WorkspaceRole ?? string.Empty
        };
    }

    public void ConfigureCommand(DbCommand command, DbTransaction? transaction = null)
    {
        ArgumentNullException.ThrowIfNull(command);

        command.Transaction = transaction;
        command.CommandText = SetSessionContextSql;

        foreach (var (name, value) in BuildLocalSetConfigParameters(_tenantContext))
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.DbType = DbType.String;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }

    public override DbTransaction TransactionStarted(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result)
    {
        ApplyTenantContext(connection, result);
        return base.TransactionStarted(connection, eventData, result);
    }

    public override async ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken = default)
    {
        await ApplyTenantContextAsync(connection, result, cancellationToken).ConfigureAwait(false);
        return await base.TransactionStartedAsync(connection, eventData, result, cancellationToken).ConfigureAwait(false);
    }

    public override DbTransaction TransactionUsed(
        DbConnection connection,
        TransactionEventData eventData,
        DbTransaction result)
    {
        ApplyTenantContext(connection, result);
        return base.TransactionUsed(connection, eventData, result);
    }

    public override async ValueTask<DbTransaction> TransactionUsedAsync(
        DbConnection connection,
        TransactionEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken = default)
    {
        await ApplyTenantContextAsync(connection, result, cancellationToken).ConfigureAwait(false);
        return await base.TransactionUsedAsync(connection, eventData, result, cancellationToken).ConfigureAwait(false);
    }

    private bool ShouldApply(DbConnection? connection)
        => _tenantContext.TenantId.HasValue && IsNpgsqlConnection(connection);

    private static bool IsNpgsqlConnection(DbConnection? connection)
        => connection is not null &&
           string.Equals(connection.GetType().Namespace, "Npgsql", StringComparison.Ordinal);

    private void ApplyTenantContext(DbConnection connection, DbTransaction transaction)
    {
        if (!ShouldApply(connection))
        {
            return;
        }

        using var command = connection.CreateCommand();
        ConfigureCommand(command, transaction);
        command.ExecuteNonQuery();
    }

    private async Task ApplyTenantContextAsync(
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (!ShouldApply(connection))
        {
            return;
        }

        await using var command = connection.CreateCommand();
        ConfigureCommand(command, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
