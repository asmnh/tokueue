using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Tokueue.Core;

namespace Tokueue.IntegrationTests;

internal abstract class DispatchTransactionInterceptor(ExecutionStatus status) : DbTransactionInterceptor, IDbCommandInterceptor
{
    private readonly ConcurrentDictionary<Guid, byte> transitions = new();

    protected bool TakeTransition(Guid transactionId) => transitions.TryRemove(transactionId, out _);

    ValueTask<int> IDbCommandInterceptor.NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
        int result, CancellationToken cancellationToken)
    {
        if (result > 0 && IsSubmissionTransition(command, status) && eventData.Context?.Database.CurrentTransaction is { } transaction)
        {
            transitions.TryAdd(transaction.TransactionId, 0);
        }
        return ValueTask.FromResult(result);
    }

    internal static bool IsSubmissionTransition(DbCommand command, ExecutionStatus status)
    {
        var sql = command.CommandText;
        if (!sql.StartsWith("UPDATE \"Submissions\"", StringComparison.Ordinal))
        {
            return false;
        }

        const string assignment = "\"Status\" = ";
        var beforeWhere = sql.Split("WHERE", 2)[0];
        var position = beforeWhere.IndexOf(assignment, StringComparison.Ordinal);
        if (position < 0)
        {
            return false;
        }

        var expression = beforeWhere[(position + assignment.Length)..].Split(',', 2)[0].Trim();
        var value = status.ToString();
        return expression == $"'{value}'" || command.Parameters.Cast<DbParameter>().Any(parameter =>
            expression == $"@{parameter.ParameterName.TrimStart('@')}" && Equals(parameter.Value, value));
    }
}
