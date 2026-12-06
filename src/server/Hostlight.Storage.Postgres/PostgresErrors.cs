using Npgsql;

namespace Hostlight.Storage.Postgres;

/// <summary>Classifies PostgreSQL failures.</summary>
public static class PostgresErrors
{
    /// <summary>True when the database cannot be reached (as opposed to a query or constraint error).</summary>
    public static bool IsUnavailable(Exception ex) =>
        ex is NpgsqlException and not PostgresException or TimeoutException or System.Net.Sockets.SocketException
        || ex is InvalidOperationException { InnerException: NpgsqlException or TimeoutException }
        || ex is Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException;

    /// <summary>True for a unique constraint violation.</summary>
    public static bool IsUniqueViolation(Exception ex) =>
        (ex as PostgresException ?? ex.InnerException as PostgresException)?.SqlState == PostgresErrorCodes.UniqueViolation;
}
