using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Dapper;
using Microsoft.Data.Sqlite;
using Serilog;

namespace SS14.Launcher.Models.Data;

/// <summary>
/// Utility class to do SQLite database migrations.
/// </summary>
public static class Migrator
{
    // Listed because looking through every type in the assembly delays startup. A test checks that none is missing.
    internal static readonly Type[] CodeScripts = [typeof(Migrations.Script0002_ContentDB)];

    internal static bool Migrate(SqliteConnection connection, string prefix)
    {
        Log.Debug("Migrating with prefix {Prefix}", prefix);

        using var transaction = connection.BeginTransaction();

        connection.RunPlain(@"
        CREATE TABLE IF NOT EXISTS SchemaVersions(
            SchemaVersionID INTEGER PRIMARY KEY,
            ScriptName TEXT NOT NULL,
            Applied DATETIME NOT NULL
        );");

        var appliedScripts = connection.ReadAll("SELECT ScriptName FROM main.SchemaVersions", row => row.GetString(0));

        // ReSharper disable once InvokeAsExtensionMethod
        var scriptsToApply = Enumerable.Concat(
            MigrationFileScriptList(prefix),
            MigrationCodeScriptList(prefix)
        ).ExceptBy(appliedScripts, s => s.name).OrderBy(x => x.name);

        var success = true;
        foreach (var (name, script) in scriptsToApply)
        {
            Log.Information("Applying migration {Transaction}!", name);
            transaction.Save(name);

            try
            {
                SanabiDapperSetup.Ensure();

                var code = script.Up(connection);

                connection.Execute(code);

                connection.Execute(
                    "INSERT INTO SchemaVersions(ScriptName, Applied) VALUES (@Script, datetime('now'))",
                    new { Script = name });

                transaction.Release(name);
            }
            catch (Exception e)
            {
                Log.Error(e, "Exception during migration {Transaction}, rolling back...!", name);
                transaction.Rollback(name);
                success = false;
                break;
            }
        }

        Log.Information("Committing migrations");
        transaction.Commit();
        return success;
    }

    private static IEnumerable<(string name, IMigrationScript)> MigrationCodeScriptList(string prefix)
    {
        foreach (var type in CodeScripts)
        {
            if (type.Namespace != prefix)
                continue;

            var name = type.Name["Script".Length..];
            yield return (name, (IMigrationScript)Activator.CreateInstance(type)!);
        }
    }

    private static IEnumerable<(string name, IMigrationScript)> MigrationFileScriptList(string prefix)
    {
        var assembly = typeof(DataManager).Assembly;
        foreach (var resourceName in assembly.GetManifestResourceNames())
        {
            if (!resourceName.EndsWith(".sql") || !resourceName.StartsWith(prefix))
                continue;

            var index = resourceName.LastIndexOf('.', resourceName.Length - 5, resourceName.Length - 4);
            index += 1;

            var name = resourceName[(index + "Script".Length)..^4];

            yield return (name, new FileMigrationScript(assembly, resourceName));
        }
    }

    public interface IMigrationScript
    {
        string Up(SqliteConnection connection);
    }

    private sealed class FileMigrationScript : IMigrationScript
    {
        private readonly Assembly _assembly;
        private readonly string _resourceName;

        public FileMigrationScript(Assembly assembly, string resourceName)
        {
            _assembly = assembly;
            _resourceName = resourceName;
        }

        public string Up(SqliteConnection connection)
        {
            // Only read if it has to be applied, which is almost never.
            using var reader = new StreamReader(_assembly.GetManifestResourceStream(_resourceName)!);
            return reader.ReadToEnd();
        }
    }
}
