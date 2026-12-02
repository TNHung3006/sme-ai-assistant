using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace SmeAssistant.Modules.AnomalyAutomation.Services;

internal static class SqliteRetryHelper
{
    public static async Task<T> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> action,
        Action? onRetryCleanup = null,
        CancellationToken ct = default,
        int maxAttempts = 8)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await action(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < maxAttempts && IsTransientSqliteLock(ex))
            {
                onRetryCleanup?.Invoke();
                await Task.Delay(Random.Shared.Next(10, 35), ct).ConfigureAwait(false);
            }
        }
    }

    public static bool IsTransientSqliteLock(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (TryGetSqliteErrorCodes(current, out var errorCode, out _) && errorCode is 5 or 6)
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsUniqueConstraintViolation(DbUpdateException exception)
    {
        for (var current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is PostgresException pgEx &&
                string.Equals(pgEx.SqlState, PostgresErrorCodes.UniqueViolation, StringComparison.Ordinal))
            {
                return true;
            }

            if (TryGetSqliteErrorCodes(current, out var errorCode, out var extendedCode) &&
                (extendedCode == 2067 ||
                 (errorCode == 19 && current.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetSqliteErrorCodes(Exception exception, out int errorCode, out int extendedCode)
    {
        if (string.Equals(exception.GetType().FullName, "Microsoft.Data.Sqlite.SqliteException", StringComparison.Ordinal))
        {
            var type = exception.GetType();
            errorCode = type.GetProperty("SqliteErrorCode")?.GetValue(exception) is int code ? code : 0;
            extendedCode = type.GetProperty("SqliteExtendedErrorCode")?.GetValue(exception) is int ext ? ext : 0;
            return true;
        }

        errorCode = 0;
        extendedCode = 0;
        return false;
    }
}
