using Npgsql;

namespace FileExport.Server;

internal static class Sql
{
    internal static NpgsqlCommand Command(this NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string statement, params object[] values)
    {
        var command = new NpgsqlCommand(statement, connection, transaction);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return command;
    }
}
