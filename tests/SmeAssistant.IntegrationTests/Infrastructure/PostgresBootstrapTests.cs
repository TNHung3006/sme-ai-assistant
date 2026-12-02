using System.Data.Common;
using System.Text.RegularExpressions;
using Npgsql;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Persistence;
using SmeAssistant.SharedKernel.Tenancy;
using Testcontainers.PostgreSql;

namespace SmeAssistant.IntegrationTests.Infrastructure;

public sealed class PostgresBootstrapTests
{
    private static string GetBootstrapScriptPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "backend", "SmeAssistant.sln")))
            {
                return Path.Combine(dir.FullName, "database", "scripts", "01_extensions_and_roles.sql");
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing src/backend/SmeAssistant.sln.");
    }

    [Fact]
    public void BootstrapScript_ContainsAllRequiredExtensionsAndNonSuperuserRoles()
    {
        var scriptPath = GetBootstrapScriptPath();
        Assert.True(File.Exists(scriptPath), $"Bootstrap script not found at {scriptPath}");

        var sql = File.ReadAllText(scriptPath);

        Assert.Matches(new Regex(@"CREATE\s+EXTENSION\s+IF\s+NOT\s+EXISTS\s+vector\b", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"CREATE\s+EXTENSION\s+IF\s+NOT\s+EXISTS\s+pg_trgm\b", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"CREATE\s+EXTENSION\s+IF\s+NOT\s+EXISTS\s+unaccent\b", RegexOptions.IgnoreCase), sql);

        var expectedRoles = new[]
        {
            "app_rw_role",
            "analytics_view_owner",
            "ai_connector",
            "ai_ro_owner",
            "ai_ro_accountant",
            "ai_ro_warehouse",
            "ai_ro_sales"
        };

        foreach (var role in expectedRoles)
        {
            Assert.Contains(role, sql, StringComparison.Ordinal);
        }

        Assert.Contains("NOSUPERUSER", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NOBYPASSRLS", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NOLOGIN", sql, StringComparison.OrdinalIgnoreCase);

        foreach (var roRole in new[] { "ai_ro_owner", "ai_ro_accountant", "ai_ro_warehouse", "ai_ro_sales" })
        {
            Assert.Matches(
                new Regex($@"GRANT\s+{roRole}\s+TO\s+ai_connector\b", RegexOptions.IgnoreCase),
                sql);
        }
    }

    [Fact]
    public void TenantSessionInterceptor_GeneratesExpectedLocalSetConfigSql()
    {
        var tenantId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var userId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var context = new MutableTenantContext();
        context.SetContext(tenantId, userId, "Accountant", isPlatformAdmin: false);

        var sql = TenantSessionInterceptor.BuildLocalSetConfigSql();
        var parameters = TenantSessionInterceptor.BuildLocalSetConfigParameters(context);

        Assert.Contains("set_config('app.current_tenant_id'", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("set_config('app.current_user_id'", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("set_config('app.current_role'", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Matches(new Regex(@"set_config\('app\.current_tenant_id'\s*,\s*[^,]+,\s*true\s*\)", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"set_config\('app\.current_user_id'\s*,\s*[^,]+,\s*true\s*\)", RegexOptions.IgnoreCase), sql);
        Assert.Matches(new Regex(@"set_config\('app\.current_role'\s*,\s*[^,]+,\s*true\s*\)", RegexOptions.IgnoreCase), sql);

        Assert.Equal(tenantId.ToString("D"), parameters["@tenant_id"]);
        Assert.Equal(userId.ToString("D"), parameters["@user_id"]);
        Assert.Equal("Accountant", parameters["@role"]);

        using var fakeCommand = new RecordingDbCommand();
        var interceptor = new TenantSessionInterceptor(context);
        interceptor.ConfigureCommand(fakeCommand);

        Assert.Equal(sql, fakeCommand.CommandText);
        Assert.Equal(3, fakeCommand.Parameters.Count);
    }

    [Fact]
    public void Result_SuccessAndFailure_PreserveState()
    {
        var ok = Result<string>.Success("payload");
        Assert.True(ok.IsSuccess);
        Assert.False(ok.IsFailure);
        Assert.Equal("payload", ok.Value);
        Assert.Null(ok.ErrorCode);
        Assert.Null(ok.ErrorMessage);

        var fail = Result<string>.Failure("TENANT_FORBIDDEN", "Access denied.");
        Assert.False(fail.IsSuccess);
        Assert.True(fail.IsFailure);
        Assert.Null(fail.Value);
        Assert.Equal("TENANT_FORBIDDEN", fail.ErrorCode);
        Assert.Equal("Access denied.", fail.ErrorMessage);

        var nonGenericOk = Result.Success();
        Assert.True(nonGenericOk.IsSuccess);
        Assert.Null(nonGenericOk.ErrorCode);

        var nonGenericFail = Result.Failure("INVALID_STATE", "Invalid state transition.");
        Assert.False(nonGenericFail.IsSuccess);
        Assert.Equal("INVALID_STATE", nonGenericFail.ErrorCode);
        Assert.Equal("Invalid state transition.", nonGenericFail.ErrorMessage);
    }

    [Fact]
    [Trait("Category", "PostgresDocker")]
    public async Task BootstrapScript_ExecutesOnLivePostgres16_CreatesExtensionsAndNonSuperuserRoles()
    {
        var scriptPath = GetBootstrapScriptPath();
        var sql = await File.ReadAllTextAsync(scriptPath);

        await using var postgres = new PostgreSqlBuilder()
            .WithImage("pgvector/pgvector:pg16")
            .Build();

        await postgres.StartAsync();

        await using var connection = new NpgsqlConnection(postgres.GetConnectionString());
        await connection.OpenAsync();

        // Execute twice to verify idempotency on live PostgreSQL 16
        await using (var cmd1 = new NpgsqlCommand(sql, connection))
        {
            await cmd1.ExecuteNonQueryAsync();
        }

        await using (var cmd2 = new NpgsqlCommand(sql, connection))
        {
            await cmd2.ExecuteNonQueryAsync();
        }

        await using (var extCmd = new NpgsqlCommand(
            "SELECT extname FROM pg_extension WHERE extname IN ('vector', 'pg_trgm', 'unaccent') ORDER BY extname;",
            connection))
        await using (var reader = await extCmd.ExecuteReaderAsync())
        {
            var extensions = new List<string>();
            while (await reader.ReadAsync())
            {
                extensions.Add(reader.GetString(0));
            }

            Assert.Equal(new[] { "pg_trgm", "unaccent", "vector" }, extensions);
        }

        await using (var roleCmd = new NpgsqlCommand(
            """
            SELECT rolname, rolsuper, rolbypassrls, rolcanlogin
            FROM pg_roles
            WHERE rolname IN (
                'app_rw_role',
                'analytics_view_owner',
                'ai_connector',
                'ai_ro_owner',
                'ai_ro_accountant',
                'ai_ro_warehouse',
                'ai_ro_sales'
            )
            ORDER BY rolname;
            """,
            connection))
        await using (var reader = await roleCmd.ExecuteReaderAsync())
        {
            var roles = new Dictionary<string, (bool Super, bool BypassRls, bool CanLogin)>();
            while (await reader.ReadAsync())
            {
                roles[reader.GetString(0)] = (reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3));
            }

            Assert.Equal(7, roles.Count);
            foreach (var (name, flags) in roles)
            {
                Assert.False(flags.Super, $"Role {name} must not be superuser");
                Assert.False(flags.BypassRls, $"Role {name} must have NOBYPASSRLS");
            }

            foreach (var roRole in new[] { "ai_ro_owner", "ai_ro_accountant", "ai_ro_warehouse", "ai_ro_sales" })
            {
                Assert.False(roles[roRole].CanLogin, $"Read-only role {roRole} must have NOLOGIN");
            }
        }

        await using (var memberCmd = new NpgsqlCommand(
            """
            SELECT r.rolname
            FROM pg_auth_members am
            JOIN pg_roles r ON r.oid = am.roleid
            JOIN pg_roles m ON m.oid = am.member
            WHERE m.rolname = 'ai_connector'
            ORDER BY r.rolname;
            """,
            connection))
        await using (var reader = await memberCmd.ExecuteReaderAsync())
        {
            var memberships = new List<string>();
            while (await reader.ReadAsync())
            {
                memberships.Add(reader.GetString(0));
            }

            Assert.Equal(
                new[] { "ai_ro_accountant", "ai_ro_owner", "ai_ro_sales", "ai_ro_warehouse" },
                memberships);
        }

        // Verify TenantSessionInterceptor sets local PostgreSQL session settings inside live Npgsql transactions
        var expectedTenantId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var expectedUserId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var tenantContext = new MutableTenantContext();
        tenantContext.SetContext(expectedTenantId, expectedUserId, "Owner");
        var interceptor = new TenantSessionInterceptor(tenantContext);

        await using (var tx = await connection.BeginTransactionAsync())
        {
            await interceptor.TransactionStartedAsync(connection, null!, tx);

            await using (var settingCmd = new NpgsqlCommand(
                "SELECT current_setting('app.current_tenant_id', true), current_setting('app.current_user_id', true), current_setting('app.current_role', true);",
                connection,
                tx))
            await using (var reader = await settingCmd.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal(expectedTenantId.ToString("D"), reader.GetString(0));
                Assert.Equal(expectedUserId.ToString("D"), reader.GetString(1));
                Assert.Equal("Owner", reader.GetString(2));
            }

            await tx.CommitAsync();
        }

        await using (var postCommitCmd = new NpgsqlCommand(
            "SELECT NULLIF(current_setting('app.current_tenant_id', true), '');",
            connection))
        {
            var postCommitTenant = await postCommitCmd.ExecuteScalarAsync();
            Assert.True(postCommitTenant is null || postCommitTenant is DBNull);
        }
    }

    private sealed class RecordingDbCommand : DbCommand
    {
        private readonly RecordingDbParameterCollection _parameters = new();

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override System.Data.CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override System.Data.UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }
        public override int ExecuteNonQuery() => 0;
        public override object? ExecuteScalar() => null;
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new RecordingDbParameter();
        protected override DbDataReader ExecuteDbDataReader(System.Data.CommandBehavior behavior)
            => throw new NotSupportedException();
    }

    private sealed class RecordingDbParameter : DbParameter
    {
        public override System.Data.DbType DbType { get; set; }
        public override System.Data.ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ParameterName { get; set; } = string.Empty;
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;
        public override object? Value { get; set; }
        public override bool SourceColumnNullMapping { get; set; }
        public override int Size { get; set; }
        public override void ResetDbType() { }
    }

    private sealed class RecordingDbParameterCollection : DbParameterCollection
    {
        private readonly List<DbParameter> _items = [];

        public override int Count => _items.Count;
        public override object SyncRoot => _items;

        public override int Add(object value)
        {
            _items.Add((DbParameter)value);
            return _items.Count - 1;
        }

        public override void AddRange(Array values)
        {
            foreach (var v in values)
            {
                Add(v!);
            }
        }

        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains((DbParameter)value);
        public override bool Contains(string value) => _items.Any(p => p.ParameterName == value);
        public override void CopyTo(Array array, int index) => ((System.Collections.ICollection)_items).CopyTo(array, index);
        public override System.Collections.IEnumerator GetEnumerator() => _items.GetEnumerator();
        public override int IndexOf(object value) => _items.IndexOf((DbParameter)value);
        public override int IndexOf(string parameterName) => _items.FindIndex(p => p.ParameterName == parameterName);
        public override void Insert(int index, object value) => _items.Insert(index, (DbParameter)value);
        public override void Remove(object value) => _items.Remove((DbParameter)value);
        public override void RemoveAt(int index) => _items.RemoveAt(index);
        public override void RemoveAt(string parameterName)
        {
            var idx = IndexOf(parameterName);
            if (idx >= 0) _items.RemoveAt(idx);
        }

        protected override DbParameter GetParameter(int index) => _items[index];
        protected override DbParameter GetParameter(string parameterName) => _items.First(p => p.ParameterName == parameterName);
        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;
        protected override void SetParameter(string parameterName, DbParameter value)
        {
            var idx = IndexOf(parameterName);
            if (idx >= 0) _items[idx] = value;
        }
    }
}
