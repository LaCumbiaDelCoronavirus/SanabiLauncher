using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Dapper;
using DynamicData;
using JetBrains.Annotations;
using Microsoft.Data.Sqlite;
using Microsoft.Toolkit.Mvvm.Messaging;
using ReactiveUI;
using Sanabi.Framework.Data;
using Sanabi.Framework.Misc;
using Serilog;
using Splat;
using SS14.Common.Data.CVars;
using SS14.Launcher.Models.Logins;
using SS14.Launcher.Utility;

namespace SS14.Launcher.Models.Data;

/// <summary>
/// A CVar entry in the <see cref="DataManager"/>. This is a separate object to allow data binding easily.
/// </summary>
/// <typeparam name="T">The type of value stored by the CVar.</typeparam>
public interface ICVarEntry<T> : INotifyPropertyChanged
{
    public T Value { get; set; }
}

/// <summary>
///     Handles storage of all permanent data,
///     like username, current build, favorite servers...
/// </summary>
/// <remarks>
/// All data is stored in an SQLite DB. Simple config variables are stored K/V in a single table.
/// More complex things like logins is stored in individual tables.
/// </remarks>
public sealed class DataManager : ReactiveObject
{
    private readonly SourceCache<FavoriteServer, string> _favoriteServers = new(f => f.Address);

    private readonly SourceCache<LoginInfo, Guid> _logins = new(l => l.UserId);

    // When using dynamic engine management, this is used to keep track of installed engine versions.
    private readonly SourceCache<InstalledEngineVersion, string> _engineInstallations = new(v => v.Version);

    private readonly HashSet<ServerFilter> _filters = new();
    private readonly List<Hub> _hubs = new();

    // Requests read it on any thread while the UI thread adds the settings of more accounts.
    private readonly ConcurrentDictionary<string, CVarEntry> _configEntries = new();

    // TODO: I got lazy and this is a flat list.
    // This probably results in some bad O(n*m) behavior.
    // I don't care for now.
    private readonly List<InstalledEngineModule> _modules = new();

    private readonly SanabiConfigWriter _configWriter = new(GetCfgDbConnectionString());

    // How long closing waits for the last settings to reach the disk.
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(10);

    // Privacy policy IDs accepted along with the last accepted version.
    private readonly Dictionary<string, string> _acceptedPrivacyPolicies = new();

    /// <summary>
    ///     String form of a Guid specifying this launcher's fingerprint.
    /// </summary>
    public string SpoofedFingerprint = string.Empty;
    public event Action? OnSpoofedFingerprintRegenerated;

    // Used while no account is active (including before the selected account is restored). Generated once per
    // launcher process with the OS CSPRNG (Guid.NewGuid) instead of falling back to the default seed, which would
    // give every logged-out user the same spoofed fingerprint before they ever connect.
    private readonly Guid _loggedOutSpoofedFingerprint = Guid.NewGuid();

    private bool _passSpoofedFingerprint = false;
    private LoginManager? _loginManager;

    public DataManager()
    {
        Filters = new ServerFilterCollection(this);
        Hubs = new HubCollection(this);
        // Set up subscriptions to listen for when the list-data (e.g. logins) changes in any way.
        // All these operations match directly SQL UPDATE/INSERT/DELETE.

        // Favorites
        _favoriteServers.Connect()
            .WhenAnyPropertyChanged()
            .Subscribe(c => ChangeFavoriteServer(ChangeReason.Update, c!));

        _favoriteServers.Connect()
            .ForEachChange(c => ChangeFavoriteServer(c.Reason, c.Current))
            .Subscribe(_ => WeakReferenceMessenger.Default.Send(new FavoritesChanged()));

        // Logins
        _logins.Connect()
            .ForEachChange(c => ChangeLogin(c.Reason, c.Current))
            .Subscribe();

        _logins.Connect()
            .WhenAnyPropertyChanged()
            .Subscribe(c => ChangeLogin(ChangeReason.Update, c!));

        // Engine installations. Doesn't need UPDATE because immutable.
        _engineInstallations.Connect()
            .ForEachChange(c => ChangeEngineInstallation(c.Reason, c.Current))
            .Subscribe();
    }

    public void SetLoginManager(LoginManager loginManager)
    {
        _loginManager = loginManager;
        _loginManager.BeforeActiveAccountUpdate += BeforeActiveAccountUpdate;
        _loginManager.AfterActiveAccountUpdate += _ => RegenerateSpoofedFingerprint();
    }

    private void BeforeActiveAccountUpdate(LoggedInAccount? newlyActiveAccount)
    {
        if (newlyActiveAccount == null)
            return;

        AssignAccountCVars([newlyActiveAccount.UserId], typeof(SanabiAccountCVars), overwrite: false);
    }

    /// <summary>
    ///     May be spoofed.
    /// </summary>
    public Guid DynamicFingerprint => Guid.Parse(_passSpoofedFingerprint ? SpoofedFingerprint : GetCVar(CVars.Fingerprint));

    public Guid? SelectedLoginId
    {
        get
        {
            var value = GetCVar(CVars.SelectedLogin);
            if (value == "")
                return null;

            return Guid.Parse(value);
        }
        set
        {
            if (value != null && !_logins.Lookup(value.Value).HasValue)
            {
                throw new ArgumentException("We are not logged in for that user ID.");
            }

            SetCVar(CVars.SelectedLogin, value.ToString()!);
            CommitConfig();
        }
    }

    public IObservableCache<FavoriteServer, string> FavoriteServers => _favoriteServers;
    public IObservableCache<LoginInfo, Guid> Logins => _logins;
    public IObservableCache<InstalledEngineVersion, string> EngineInstallations => _engineInstallations;
    public IEnumerable<InstalledEngineModule> EngineModules => _modules;
    public ICollection<ServerFilter> Filters { get; }

    /// <summary>
    ///     Excludes default hub.
    /// </summary>
    public ICollection<Hub> Hubs { get; }

    public bool HasCustomHubs => Hubs.Count > 1;

    public bool ActuallyMultiAccounts =>
#if DEBUG
        true;
#else
            GetCVar(CVars.MultiAccounts);
#endif

    public void AddFavoriteServer(FavoriteServer server)
    {
        if (_favoriteServers.Lookup(server.Address).HasValue)
        {
            throw new ArgumentException("A server with that address is already a favorite.");
        }

        _favoriteServers.AddOrUpdate(server);
    }

    public void RemoveFavoriteServer(FavoriteServer server)
    {
        _favoriteServers.Remove(server);
    }

    public void RaiseFavoriteServer(FavoriteServer server)
    {
        _favoriteServers.Remove(server);
        server.RaiseTime = DateTimeOffset.UtcNow;
        _favoriteServers.AddOrUpdate(server);
    }

    public void AddEngineInstallation(InstalledEngineVersion version)
    {
        _engineInstallations.AddOrUpdate(version);
    }

    public void RemoveEngineInstallation(InstalledEngineVersion version)
    {
        _engineInstallations.Remove(version);
    }

    public void AddEngineModule(InstalledEngineModule module)
    {
        _modules.Add(module);
        AddDbCommand(c => c.Execute("INSERT INTO EngineModule VALUES (@Name, @Version)", module));
    }

    public void RemoveEngineModule(InstalledEngineModule module)
    {
        _modules.Remove(module);
        AddDbCommand(c => c.Execute("DELETE FROM EngineModule WHERE Name = @Name AND Version = @Version", module));
    }

    public void AddLogin(LoginInfo login)
    {
        if (_logins.Lookup(login.UserId).HasValue)
        {
            throw new ArgumentException("A login with that UID already exists.");
        }

        _logins.AddOrUpdate(login);
    }

    public void RemoveLogin(LoginInfo loginInfo)
    {
        _logins.Remove(loginInfo);

        if (loginInfo.UserId == SelectedLoginId)
        {
            SelectedLoginId = null;
        }
    }

    /// <summary>
    /// Overwrites hubs in database with a new list of hubs.
    /// </summary>
    public void SetHubs(List<Hub> hubs)
    {
        Hubs.Clear();
        foreach (var hub in hubs)
        {
            Hubs.Add(hub);
        }
        CommitConfig();
    }

    public bool HasAcceptedPrivacyPolicy(string privacyPolicy, [NotNullWhen(true)] out string? version)
    {
        return _acceptedPrivacyPolicies.TryGetValue(privacyPolicy, out version);
    }

    public void AcceptPrivacyPolicy(string privacyPolicy, string version)
    {
        if (_acceptedPrivacyPolicies.ContainsKey(privacyPolicy))
        {
            // Accepting new version
            AddDbCommand(db => db.Execute("""
                UPDATE AcceptedPrivacyPolicy
                SET Version = @Version, LastConnected = DATETIME('now')
                WHERE Identifier = @Identifier
                """, new { Identifier = privacyPolicy, Version = version }));
        }
        else
        {
            // Accepting new privacy policy entirely.
            AddDbCommand(db => db.Execute("""
                INSERT OR REPLACE INTO AcceptedPrivacyPolicy (Identifier, Version, AcceptedTime, LastConnected)
                VALUES (@Identifier, @Version, DATETIME('now'), DATETIME('now'))
                """, new { Identifier = privacyPolicy, Version = version }));
        }

        _acceptedPrivacyPolicies[privacyPolicy] = version;
    }

    public void UpdateConnectedToPrivacyPolicy(string privacyPolicy)
    {
        // Footprint: this filters Version by an identifier, so it updates nothing and LastConnected keeps the time of
        // acceptance. Upstream has the same bug. Fixing it would store more connection history on disk than the
        // vanilla launcher does, so the WHERE clause must stay as it is.
        AddDbCommand(db => db.Execute("""
            UPDATE AcceptedPrivacyPolicy
            SET LastConnected = DATETIME('now')
            WHERE Version = @Version
            """, new { Version = privacyPolicy }));
    }

    /// <summary>
    ///     Loads config file from disk, or resets the loaded config to default if the config doesn't exist on disk.
    /// </summary>
    public void Load()
    {
        InitializeCVars();

        using var connection = new SqliteConnection(GetCfgDbConnectionString());
        connection.Open();

        var sw = Stopwatch.StartNew();
        var success = Migrator.Migrate(connection, "SS14.Launcher.Models.Data.Migrations");

        if (!success)
            throw new Exception("Migrations failed!");

        Log.Debug("Did migrations in {MigrationTime}", sw.Elapsed);

        // Load from SQLite DB.
        LoadSqliteConfig(connection);

        // Fingerprint spoofing.
        RegenerateSpoofedFingerprint();
        var passSpoofedEntry = GetCVarEntry(SanabiCVars.PassSpoofedFingerprint);
        passSpoofedEntry.PropertyChanged += (_, args) => UpdatePassSpoofedFingerprint();
        UpdatePassSpoofedFingerprint();

        void UpdatePassSpoofedFingerprint() => _passSpoofedFingerprint = GetCVar(SanabiCVars.PassSpoofedFingerprint);

        if (GetCVar(CVars.Fingerprint) == "")
        {
            // If we don't have a fingerprint yet this is either a fresh config or an older config.
            // Generate a fingerprint and immediately save it to disk.
            SetCVar(CVars.Fingerprint, Guid.NewGuid().ToString());
        }

        CommitConfig();
    }

    /// <summary>
    ///     Creates a new spoofed fingerprint and sets the CVar for it.
    /// </summary>
    public void RegenerateSpoofedFingerprint()
    {
        if (_loginManager?.ActiveAccount is { } activeAccount)
        {
            var seed = BitConverter.ToUInt64(
                BitConverter.GetBytes(GetAccountCVarOrDefault(SanabiAccountCVars.SpoofingSeed, activeAccount.UserId)),
                0);
            SpoofedFingerprint = DeriveSpoofedFingerprint(seed).ToString();
        }
        else
        {
            SpoofedFingerprint = _loggedOutSpoofedFingerprint.ToString();
        }

        OnSpoofedFingerprintRegenerated?.Invoke();

        Log.Debug("Spoofed fingerprint regenerated: {Fingerprint}", SpoofedFingerprint);
    }

    /// <summary>
    ///     Derives the spoofed launcher fingerprint for an account seed. Domain-separated HKDF-SHA256 (see
    ///         <see cref="SecureDerivation"/>) from <see cref="Sanabi.Framework.Game.Patches.HwidPatch"/>'s HWID,
    ///         so the fingerprint sent in HTTP headers cannot be predicted from or correlated with the spoofed
    ///         HWID sent after connecting, even though both share the account seed.
    /// </summary>
    internal static Guid DeriveSpoofedFingerprint(ulong seed)
        => SecureDerivation.DeriveGuid(seed, SecureDerivation.LauncherFingerprintDomain);

    /// <summary>
    ///     Reloads one account's CVars from the SQLite DB. Values with a write still on its way are newer than the
    ///         disk's, so they are left alone.
    /// </summary>
    private void LoadAccountCVarsFromSqlite(Guid userId)
    {
        var prefix = GetAccountCVarIdentifier(string.Empty, userId);

        // Chosen before reading: a write finishing in between must not let the older row through.
        var keys = _configEntries.Keys
            .Where(key => key.StartsWith(prefix, StringComparison.Ordinal) && !_configWriter.HasPending(key))
            .ToHashSet();

        using var connection = new SqliteConnection(GetCfgDbConnectionString());
        connection.Open();

        ApplyConfigRows(ReadConfigRows(connection).Where(row => keys.Contains(row.Key)));
    }

    private static List<(string Key, object? Value)> ReadConfigRows(SqliteConnection connection)
        => connection.ReadAll("SELECT Key, Value FROM Config",
            row => (row.GetString(0), row.IsDBNull(1) ? null : row.GetValue(1)));

    private void ApplyConfigRows(IEnumerable<(string Key, object? Value)> configRows)
    {
        foreach (var (k, v) in configRows)
        {
            if (!_configEntries.TryGetValue(k, out var entry))
                continue;

            if (entry.Type == typeof(string))
                Set((string?)v);
            else if (entry.Type == typeof(bool))
                Set((long)v! != 0);
            else if (entry.Type == typeof(int))
                Set((int)(long)v!);
            else if (entry.Type == typeof(long))
                Set((long)v!);

            void Set<T>(T value) => ((CVarEntry<T>)entry).ValueInternal = value;
        }
    }

    private void LoadSqliteConfig(SqliteConnection sqliteConnection)
    {
        // Load logins.
        _logins.AddOrUpdate(
            sqliteConnection.ReadAll("SELECT UserId, UserName, Token, Expires FROM Login",
                row => new LoginInfo
                {
                    UserId = Guid.Parse(row.GetString(0)),
                    Username = row.GetString(1),
                    Token = new LoginToken(row.GetString(2), row.GetTime(3))
                }));

        // Favorites
        _favoriteServers.AddOrUpdate(
            sqliteConnection.ReadAll("SELECT Address, Name, RaiseTime FROM FavoriteServer",
                row => new FavoriteServer(row.GetStringOrNull(1), row.GetString(0), row.GetTime(2))));

        // Engine installations
        _engineInstallations.AddOrUpdate(
            sqliteConnection.ReadAll("SELECT Version, Signature FROM EngineInstallation",
                row => new InstalledEngineVersion(row.GetString(0), row.GetString(1))));

        // Engine modules
        _modules.AddRange(sqliteConnection.ReadAll("SELECT Name, Version FROM EngineModule",
            row => new InstalledEngineModule(row.GetString(0), row.GetString(1))));

        // Load CVars.
        ApplyConfigRows(ReadConfigRows(sqliteConnection));

        _filters.UnionWith(sqliteConnection.ReadAll("SELECT Category, Data FROM ServerFilter",
            row => new ServerFilter((ServerFilterCategory)row.GetInt32(0), row.GetString(1))));
        _hubs.AddRange(sqliteConnection.ReadAll("SELECT Address, Priority FROM Hub",
            row => new Hub(new Uri(row.GetString(0)), row.GetInt64(1))));

        foreach (var (identifier, version) in sqliteConnection.ReadAll("SELECT Identifier, Version FROM AcceptedPrivacyPolicy",
                     row => (row.GetString(0), row.GetString(1))))
        {
            _acceptedPrivacyPolicies[identifier] = version;
        }

        // Avoid DB commands from config load.
        _configWriter.Clear();
    }

    /// <summary>
    ///     Helper method for adding a <see cref="CVarEntry"/>.
    ///         Incase of collisions with existing values, the original
    ///         value is either overwritten with the new one or nothing happens,
    ///         depending on <paramref name="overwrite"/>.
    /// </summary>
    /// <param name="overwrite">If true, CVar collisions will be handled by overwriting the old value with the new value. If false, nothing will happen and the CVar value stays the same.</param>
    private void AssignCVar(MethodInfo baseMethod, CVarDef cVarDef, string assignedName, bool overwrite = false)
    {
        var method = baseMethod.MakeGenericMethod(cVarDef.ValueType);

        if (overwrite || !_configEntries.ContainsKey(assignedName))
            _configEntries[assignedName] = (CVarEntry)method.Invoke(this, [cVarDef, assignedName])!;
    }

    private void SearchAndAssignCVars(MethodInfo baseMethod, FieldInfo[] fieldInfos)
    {
        foreach (var field in fieldInfos)
        {
            if (!field.FieldType.IsAssignableTo(typeof(CVarDef)))
                continue;

            var def = (CVarDef)field.GetValue(null)!;
            AssignCVar(baseMethod, def, def.Name);
        }
    }

    internal void InitializeCVars()
    {
        Debug.Assert(_configEntries.Count == 0);

        var baseMethod = typeof(DataManager)
            .GetMethod(nameof(CreateEntry), BindingFlags.NonPublic | BindingFlags.Instance)!;

        SearchAndAssignCVars(baseMethod, typeof(CVars).GetFields(BindingFlags.Static | BindingFlags.Public));
        SearchAndAssignCVars(baseMethod, typeof(SanabiCVars).GetFields(BindingFlags.Static | BindingFlags.Public));
    }

    /// <summary>
    ///     Initialises CVars that are linked to each
    ///         of the given <see cref="Guid"/>s. If one already
    ///         exists, will either override it or do nothing according
    ///         to <paramref name="overwrite"/>
    ///
    ///     CVars are initialised with their name being the
    ///         guid's string representation + the CVar's name.
    ///
    ///     Unless overwriting, values saved earlier are then loaded from disk.
    /// </summary>
    /// <param name="overwrite">If true, CVar collisions will be handled by overwriting the old value with the new value. If false, nothing will happen and the CVar value stays the same.</param>
    public void AssignAccountCVars(IEnumerable<Guid> guids, Type cVarClass, bool overwrite = false)
    {
        var baseMethod = typeof(DataManager)
            .GetMethod(nameof(CreateEntry), BindingFlags.NonPublic | BindingFlags.Instance)!;

        foreach (var fieldInfo in cVarClass.GetFields(BindingFlags.Static | BindingFlags.Public))
        {
            if (!fieldInfo.FieldType.IsAssignableTo(typeof(CVarDef)))
                continue;

            var cVarDef = (CVarDef)fieldInfo.GetValue(null)!;
            foreach (var guid in guids)
                AssignCVar(baseMethod, cVarDef, GetAccountCVarIdentifier(cVarDef, guid), overwrite: overwrite);
        }

        if (overwrite)
            return;

        // Left at its default, a saved value could be written over.
        foreach (var guid in guids)
            LoadAccountCVarsFromSqlite(guid);
    }

    /// <summary>
    ///     Helper function that returns the string representation of
    ///         a <see cref="CVarDef"/> linked to an account.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string GetAccountCVarIdentifier(string cVarName, Guid guid)
        => guid.ToString() + "::ACCOUNT::" + cVarName;


    /// <inheritdoc cref="GetAccountCVarIdentifier(string, Guid)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string GetAccountCVarIdentifier(CVarDef cVarDef, Guid guid)
        => GetAccountCVarIdentifier(cVarDef.Name, guid);

    /// <summary>
    ///     Gets the value of a <see cref="CVarDef{T}"/> linked to a <see cref="Guid"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T GetAccountCVar<T>(CVarDef<T> cVarDef, Guid guid)
        => GetAccountCVarEntry(cVarDef, guid).Value;

    /// <summary>
    ///     Tries to get the value of a <see cref="CVarDef{T}"/> linked to a <see cref="Guid"/>.
    ///         If no appropriate value is found, returns the given CVar's <see cref="CVarDef.DefaultValue"/>.
    /// </summary>
    public T GetAccountCVarOrDefault<T>(CVarDef<T> cVarDef, Guid? guid)
    {
        if (guid == null ||
            !_configEntries.TryGetValue(GetAccountCVarIdentifier(cVarDef, guid.Value), out var entryNonGeneric))
            return cVarDef.DefaultValue;

        return ((CVarEntry<T>)entryNonGeneric).Value;
    }

    /// <summary>
    ///     Gets the value of a <see cref="CVarDef{T}"/> linked to the <see cref="Guid"/>
    ///         of the currently active account, if one exists. Otherwise,
    ///         returns the given CVar's <see cref="CVarDef.DefaultValue"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T GetActiveAccountCVarOrDefault<T>(CVarDef<T> cVarDef)
        => GetAccountCVarOrDefault(cVarDef, _loginManager?.ActiveAccount?.UserId);

    /// <summary>
    ///     Gets a CVar entry linked to a <see cref="Guid"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ICVarEntry<T> GetAccountCVarEntry<T>(CVarDef<T> cVarDef, Guid guid)
        => (CVarEntry<T>)_configEntries[GetAccountCVarIdentifier(cVarDef, guid)];

    /// <summary>
    ///     Sets a CVar linked to a <see cref="Guid"/>.
    /// </summary>
    public void SetAccountCVar<T>(CVarDef<T> cVarDef, Guid guid, T value)
        => SetCVar(cVarDef, value, dbKey: GetAccountCVarIdentifier(cVarDef, guid));

    /// <summary>
    ///     Sets a CVar linked to the <see cref="Guid"/> of the
    ///         currently active account, if one exists. Otherwise
    ///         does nothing.
    /// </summary>
    /// <returns>Whether anything actually happened. However, nothing ever happens.</returns>
    public bool TrySetActiveAccountCVar<T>(CVarDef<T> cVarDef, T value)
    {
        if (_loginManager?.ActiveAccount?.UserId is { } guid)
        {
            SetAccountCVar(cVarDef, guid, value);
            return true;
        }

        return false;
    }


    private CVarEntry<T> CreateEntry<T>(CVarDef<T> def, string dbKey)
    {
        return new CVarEntry<T>(this, def, dbKey);
    }

    public void CommitConfig() => _configWriter.Commit();

    /// <summary>
    ///     Commits and waits for the writes to reach the disk.
    /// </summary>
    public void Close() => _configWriter.Flush(CloseTimeout);

    private static string GetCfgDbConnectionString()
    {
        var path = Path.Combine(LauncherPaths.DirUserData, "settings.db");
        return $"Data Source={path};Mode=ReadWriteCreate";
    }

    private void AddDbCommand(Action<SqliteConnection> cmd, string? key = null)
    {
        _configWriter.Enqueue(cmd, key);
    }

    private void ChangeFavoriteServer(ChangeReason reason, FavoriteServer server)
    {
        // Make immutable copy to avoid race condition bugs.
        var data = new
        {
            server.Address,
            server.RaiseTime,
            server.Name
        };
        AddDbCommand(con =>
        {
            con.Execute(reason switch
            {
                ChangeReason.Add => "INSERT INTO FavoriteServer VALUES (@Address, @Name, @RaiseTime)",
                ChangeReason.Update => "UPDATE FavoriteServer SET Name = @Name, RaiseTime = @RaiseTime WHERE Address = @Address",
                ChangeReason.Remove => "DELETE FROM FavoriteServer WHERE Address = @Address",
                _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null)
            },
                data
            );
        });
    }

    private void ChangeLogin(ChangeReason reason, LoginInfo login)
    {
        // Make immutable copy to avoid race condition bugs.
        var data = new
        {
            login.UserId,
            UserName = login.Username,
            login.Token.Token,
            Expires = login.Token.ExpireTime
        };
        AddDbCommand(con =>
        {
            con.Execute(reason switch
            {
                ChangeReason.Add => "INSERT INTO Login VALUES (@UserId, @UserName, @Token, @Expires)",
                ChangeReason.Update =>
                    "UPDATE Login SET UserName = @UserName, Token = @Token, Expires = @Expires WHERE UserId = @UserId",
                ChangeReason.Remove => "DELETE FROM Login WHERE UserId = @UserId",
                _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null)
            },
                data
            );
        });
    }

    private void ChangeEngineInstallation(ChangeReason reason, InstalledEngineVersion engine)
    {
        AddDbCommand(con => con.Execute(reason switch
        {
            ChangeReason.Add => "INSERT INTO EngineInstallation VALUES (@Version, @Signature)",
            ChangeReason.Update =>
                "UPDATE EngineInstallation SET Signature = @Signature WHERE Version = @Version",
            ChangeReason.Remove => "DELETE FROM EngineInstallation WHERE Version = @Version",
            _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null)
        },
            // Already immutable.
            engine
        ));
    }

    public T GetCVar<T>([ValueProvider("SS14.Launcher.Models.Data.CVars")] CVarDef<T> cVar)
    {
        var entry = (CVarEntry<T>)_configEntries[cVar.Name];
        return entry.Value;
    }

    public ICVarEntry<T> GetCVarEntry<T>([ValueProvider("SS14.Launcher.Models.Data.CVars")] CVarDef<T> cVar)
    {
        return (CVarEntry<T>)_configEntries[cVar.Name];
    }

    public void SetCVar<T>([ValueProvider("SS14.Launcher.Models.Data.CVars")] CVarDef<T> cVar, T value, string? dbKey = null)
    {
        dbKey ??= cVar.Name;
        var entry = (CVarEntry<T>)_configEntries[dbKey];

        if (EqualityComparer<T>.Default.Equals(entry.ValueInternal, value))
            return;

        entry.ValueInternal = value;
        entry.FireValueChanged();

        AddDbCommand(con => con.Execute(
            "INSERT OR REPLACE INTO Config VALUES (@Key, @Value)",
            new
            {
                Key = dbKey,
                Value = value
            }), key: dbKey);
    }

    private abstract class CVarEntry
    {
        public abstract Type Type { get; }
    }

    private sealed class CVarEntry<T> : CVarEntry, ICVarEntry<T>
    {
        private readonly DataManager _mgr;
        private readonly CVarDef<T> _cVar;

        // Not the CVar's name for account CVars.
        private readonly string _dbKey;

        public CVarEntry(DataManager mgr, CVarDef<T> cVar, string dbKey)
        {
            _mgr = mgr;
            _cVar = cVar;
            _dbKey = dbKey;
            ValueInternal = cVar.DefaultValue;
        }

        public override Type Type => typeof(T);

        public event PropertyChangedEventHandler? PropertyChanged;

        public T Value
        {
            get => ValueInternal;
            set => _mgr.SetCVar(_cVar, value, dbKey: _dbKey);
        }

        public T ValueInternal;

        public void FireValueChanged()
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
        }
    }

    private sealed class ServerFilterCollection : ICollection<ServerFilter>
    {
        private readonly DataManager _parent;

        public ServerFilterCollection(DataManager parent)
        {
            _parent = parent;
        }

        public IEnumerator<ServerFilter> GetEnumerator() => _parent._filters.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public void Add(ServerFilter item)
        {
            if (!_parent._filters.Add(item))
                return;

            _parent.AddDbCommand(cmd => cmd.Execute(
                "INSERT INTO ServerFilter (Category, Data) VALUES (@Category, @Data)",
                new { item.Category, item.Data }));
        }

        public void Clear()
        {
            _parent._filters.Clear();

            _parent.AddDbCommand(cmd => cmd.Execute("DELETE FROM ServerFilter"));
        }

        public bool Remove(ServerFilter item)
        {
            if (!_parent._filters.Remove(item))
                return false;

            _parent.AddDbCommand(cmd => cmd.Execute(
                "DELETE FROM ServerFilter WHERE Category = @Category AND Data = @Data",
                new { item.Category, item.Data }));

            return true;
        }

        public bool Contains(ServerFilter item) => _parent._filters.Contains(item);
        public void CopyTo(ServerFilter[] array, int arrayIndex) => _parent._filters.CopyTo(array, arrayIndex);
        public int Count => _parent._filters.Count;
        public bool IsReadOnly => false;
    }

    private sealed class HubCollection : ICollection<Hub>
    {
        private readonly DataManager _parent;

        public HubCollection(DataManager parent)
        {
            _parent = parent;
        }

        public IEnumerator<Hub> GetEnumerator() => _parent._hubs.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public void Add(Hub item)
        {
            _parent._hubs.Add(item);

            _parent.AddDbCommand(cmd => cmd.Execute(
            "INSERT INTO Hub (Address, Priority) VALUES (@Address, @Priority)",
            new { item.Address, item.Priority }));
        }

        public void Clear()
        {
            _parent._hubs.Clear();

            _parent.AddDbCommand(cmd => cmd.Execute("DELETE FROM Hub"));
        }

        public bool Remove(Hub item)
        {
            if (!_parent._hubs.Remove(item))
                return false;

            _parent.AddDbCommand(cmd => cmd.Execute(
                "DELETE FROM Hub WHERE Address = @Address",
                new { item.Address, item.Priority }));

            return true;
        }

        public void CopyTo(Hub[] array, int arrayIndex) => _parent._hubs.CopyTo(array, arrayIndex);
        public bool Contains(Hub item) => _parent._hubs.Contains(item);
        public int Count => _parent._hubs.Count;
        public bool IsReadOnly => false;
    }
}

public record FavoritesChanged;
