using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace SS14.Launcher.Models.Data;

/// <summary>
///     Plain reads for what the launcher needs before its window can show. Dapper generates code for every query it
///         hasn't seen yet, which is what takes the time there, not the database.
/// </summary>
internal static class SanabiSqliteReader
{
    public static List<T> ReadAll<T>(this SqliteConnection connection, string sql, Func<SqliteDataReader, T> readRow)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();

        var rows = new List<T>();
        while (reader.Read())
        {
            rows.Add(readRow(reader));
        }

        return rows;
    }

    public static void RunPlain(this SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public static string? GetStringOrNull(this SqliteDataReader reader, int column)
        => reader.IsDBNull(column) ? null : reader.GetString(column);

    /// <summary>
    ///     The default value if the column is null, as in rows older than the column.
    /// </summary>
    public static DateTimeOffset GetTime(this SqliteDataReader reader, int column)
        => reader.IsDBNull(column) ? default : DateTimeOffset.Parse(reader.GetString(column), CultureInfo.InvariantCulture);
}
