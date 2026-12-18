using System.Net.Sockets;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace GymCore.Infrastructure.Data.Resilience
{
    public static class TransientDatabaseExceptionDetector
    {
        public static bool IsExplicitlyNonTransient(Exception? exception)
        {
            return exception is RetryLimitExceededException
                or OperationCanceledException
                or OutOfMemoryException
                or NpgsqlOperationInProgressException;
        }

        public static bool IsTransient(Exception? exception)
        {
            if (exception is null || IsExplicitlyNonTransient(exception))
            {
                return false;
            }

            return exception switch
            {
                SocketException socketException => IsTransientSocketError(socketException.SocketErrorCode),
                TimeoutException => true,
                PostgresException postgresException => postgresException.IsTransient,
                NpgsqlException npgsqlException => npgsqlException.IsTransient || IsTransient(npgsqlException.InnerException),
                AggregateException aggregateException => aggregateException.InnerExceptions.Count > 0 &&
                                                         aggregateException.InnerExceptions.All(IsTransient),
                _ => IsTransient(exception.InnerException)
            };
        }

        public static bool IsTransientSocketError(SocketError errorCode)
        {
            return errorCode is SocketError.TryAgain
                or SocketError.TimedOut
                or SocketError.HostNotFound
                or SocketError.HostUnreachable
                or SocketError.HostDown
                or SocketError.NetworkUnreachable
                or SocketError.NetworkDown
                or SocketError.NetworkReset
                or SocketError.ConnectionRefused
                or SocketError.ConnectionReset
                or SocketError.ConnectionAborted
                or SocketError.WouldBlock
                or SocketError.NoData
                or SocketError.SystemNotReady;
        }

        public static string GetSafeReason(Exception? exception)
        {
            if (exception is null)
            {
                return "transient";
            }

            return exception switch
            {
                SocketException socketException => $"socket:{socketException.SocketErrorCode}",
                PostgresException postgresException when !string.IsNullOrEmpty(postgresException.SqlState) => $"postgres:{postgresException.SqlState}",
                PostgresException => "postgres:transient",
                TimeoutException => "timeout",
                NpgsqlException npgsqlException when npgsqlException.InnerException is not null => GetSafeReason(npgsqlException.InnerException),
                NpgsqlException => "postgres:transient",
                AggregateException aggregateException when aggregateException.InnerExceptions.Count > 0 => GetSafeReason(aggregateException.InnerExceptions[0]),
                _ when exception.InnerException is not null => GetSafeReason(exception.InnerException),
                _ => "transient"
            };
        }
    }
}
