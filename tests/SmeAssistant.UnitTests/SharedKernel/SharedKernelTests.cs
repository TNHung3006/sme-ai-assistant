using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SmeAssistant.Api.Stubs;
using SmeAssistant.SharedKernel.Common;
using SmeAssistant.SharedKernel.Contracts;
using SmeAssistant.SharedKernel.Persistence;
using SmeAssistant.SharedKernel.Tenancy;

namespace SmeAssistant.UnitTests.SharedKernel;

public sealed class SharedKernelTests
{
    [Fact]
    public void MutableTenantContext_SetContextAndClear_UpdatesAndResetsAllFields()
    {
        var ctx = new MutableTenantContext();
        Assert.Null(ctx.TenantId);
        Assert.Null(ctx.UserId);
        Assert.Null(ctx.WorkspaceRole);
        Assert.False(ctx.IsPlatformAdmin);

        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        ctx.SetContext(tenantId, userId, WorkspaceRoles.Owner, isPlatformAdmin: true);

        Assert.Equal(tenantId, ctx.TenantId);
        Assert.Equal(userId, ctx.UserId);
        Assert.Equal(WorkspaceRoles.Owner, ctx.WorkspaceRole);
        Assert.True(ctx.IsPlatformAdmin);

        ctx.Clear();

        Assert.Null(ctx.TenantId);
        Assert.Null(ctx.UserId);
        Assert.Null(ctx.WorkspaceRole);
        Assert.False(ctx.IsPlatformAdmin);
    }

    [Fact]
    public void TenantScopedEntity_InitializesDefaults()
    {
        var entity = new TestEntity();
        Assert.NotEqual(Guid.Empty, entity.Id);
        Assert.Equal(Guid.Empty, entity.TenantId);
        Assert.True(entity.CreatedAt <= DateTimeOffset.UtcNow);
        Assert.True(entity.UpdatedAt <= DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task TenantSessionInterceptor_ActiveExecutionPath_SetsLocalSessionConfigOnAllTransactionHooks()
    {
        var tenantId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var userId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var ctx = new MutableTenantContext();
        ctx.SetContext(tenantId, userId, WorkspaceRoles.Accountant);

        var interceptor = new TestableTenantSessionInterceptor(ctx);
        using var conn = new FakeDbConnection();
        await using var tx = new FakeDbTransaction(conn);

        Assert.Same(tx, interceptor.TransactionStarted(conn, null!, tx));
        Assert.Same(tx, await interceptor.TransactionStartedAsync(conn, null!, tx));
        Assert.Same(tx, interceptor.TransactionUsed(conn, null!, tx));
        Assert.Same(tx, await interceptor.TransactionUsedAsync(conn, null!, tx));

        Assert.Equal(4, conn.ExecutedCommands.Count);
        Assert.Equal([false, true, false, true], conn.ExecutedCommands.Select(c => c.IsAsync));

        foreach (var executed in conn.ExecutedCommands)
        {
            Assert.Equal(TenantSessionInterceptor.SetSessionContextSql, executed.CommandText);
            Assert.Same(tx, executed.Transaction);
            Assert.Equal(3, executed.Parameters.Count);

            Assert.Equal((DbType.String, tenantId.ToString("D")), executed.Parameters["@tenant_id"]);
            Assert.Equal((DbType.String, userId.ToString("D")), executed.Parameters["@user_id"]);
            Assert.Equal((DbType.String, WorkspaceRoles.Accountant), executed.Parameters["@role"]);
        }
    }

    [Fact]
    public async Task TenantSessionInterceptor_WhenNonNpgsqlConnectionOrNullTenant_SafelyNoOps()
    {
        var ctx = new MutableTenantContext();
        var interceptor = new TenantSessionInterceptor(ctx);
        using var conn = new FakeDbConnection();
        await using var tx = new FakeDbTransaction(conn);

        // Null TenantId -> no-op even on TransactionStarted / TransactionStartedAsync / TransactionUsed / TransactionUsedAsync
        Assert.Same(tx, interceptor.TransactionStarted(conn, null!, tx));
        Assert.Same(tx, await interceptor.TransactionStartedAsync(conn, null!, tx));
        Assert.Same(tx, interceptor.TransactionUsed(conn, null!, tx));
        Assert.Same(tx, await interceptor.TransactionUsedAsync(conn, null!, tx));
        Assert.Empty(conn.ExecutedCommands);

        // Non-Npgsql connection with TenantId set -> safely no-ops
        ctx.SetContext(Guid.NewGuid(), Guid.NewGuid(), WorkspaceRoles.SalesStaff);
        Assert.Same(tx, interceptor.TransactionStarted(conn, null!, tx));
        Assert.Same(tx, interceptor.TransactionUsed(conn, null!, tx));
        Assert.Same(tx, await interceptor.TransactionStartedAsync(conn, null!, tx));
        Assert.Same(tx, await interceptor.TransactionUsedAsync(conn, null!, tx));
        Assert.Empty(conn.ExecutedCommands);
    }

    [Fact]
    public void TenantSessionInterceptor_BuildParameters_HandlesOptionalUserAndRole_AndRejectsNullTenant()
    {
        var emptyCtx = new MutableTenantContext();
        Assert.Throws<InvalidOperationException>(() =>
            TenantSessionInterceptor.BuildLocalSetConfigParameters(emptyCtx));

        var tenantId = Guid.NewGuid();
        var ctx = new MutableTenantContext();
        ctx.SetContext(tenantId, userId: null, workspaceRole: null);

        var parameters = TenantSessionInterceptor.BuildLocalSetConfigParameters(ctx);

        Assert.Equal(tenantId.ToString("D"), parameters["@tenant_id"]);
        Assert.Equal(string.Empty, parameters["@user_id"]);
        Assert.Equal(string.Empty, parameters["@role"]);
    }

    [Fact]
    public void Result_ValidatesErrorCodeAndPreservesPayloads()
    {
        var success = Result.Success(123);
        Assert.True(success.IsSuccess);
        Assert.False(success.IsFailure);
        Assert.Equal(123, success.Value);

        var failure = Result.Failure<int>("QUOTA_EXCEEDED", "Token quota reached 100%.");
        Assert.False(failure.IsSuccess);
        Assert.True(failure.IsFailure);
        Assert.Equal("QUOTA_EXCEEDED", failure.ErrorCode);
        Assert.Equal("Token quota reached 100%.", failure.ErrorMessage);

        Assert.Throws<ArgumentException>(() => Result.Failure(string.Empty, "Missing code"));
    }

    [Fact]
    public async Task DefaultModuleStubs_RegistersAllCrossModuleContracts()
    {
        var services = new ServiceCollection();
        services.AddDefaultModuleStubs();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var tenantContext = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        var mutableContext = scope.ServiceProvider.GetRequiredService<MutableTenantContext>();
        Assert.Same(mutableContext, tenantContext);

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<TenantSessionInterceptor>());

        var audit = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
        var quota = scope.ServiceProvider.GetRequiredService<IQuotaService>();
        var notifications = scope.ServiceProvider.GetRequiredService<INotificationDispatcher>();
        var approvals = scope.ServiceProvider.GetRequiredService<IApprovalQueueService>();
        var anomalies = scope.ServiceProvider.GetRequiredService<IAnomalyQueryService>();

        var tenantId = Guid.NewGuid();
        await audit.WriteAsync(new AuditEntry(tenantId, null, "Human", "Test", "Entity"));
        var quotaResult = await quota.CheckAvailableAsync(tenantId);
        Assert.True(quotaResult.IsAllowed);
        await notifications.DispatchAsync(new NotificationMessage(tenantId, [WorkspaceRoles.Owner], "T", "B", "Cat"));
        var proposalResult = await approvals.CreateProposalAsync(new CreateProposalRequest(
            tenantId, "CreatePurchaseRequest", "Title", "Summary", "{}", "AiAgent"));
        Assert.True(proposalResult.IsSuccess);
        Assert.NotEqual(Guid.Empty, proposalResult.Value);
        var activeAnomalies = await anomalies.GetActiveAnomaliesAsync(tenantId, WorkspaceRoles.Owner);
        Assert.Empty(activeAnomalies);
    }

    private sealed class TestEntity : TenantScopedEntity;

    private sealed class TestableTenantSessionInterceptor(ITenantContext tenantContext)
        : TenantSessionInterceptor(tenantContext)
    {
        protected override bool IsSupportedConnection(DbConnection connection) => connection is FakeDbConnection;
    }

    private sealed record ExecutedCommandSnapshot(
        string CommandText,
        DbTransaction? Transaction,
        IReadOnlyDictionary<string, (DbType DbType, object? Value)> Parameters,
        bool IsAsync);

    private sealed class FakeDbConnection : DbConnection
    {
        public List<ExecutedCommandSnapshot> ExecutedCommands { get; } = [];
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;
        public override string Database => "Fake";
        public override string DataSource => "Fake";
        public override string ServerVersion => "1.0";
        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) { }
        public override void Close() { }
        public override void Open() { }
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => new FakeDbTransaction(this);
        protected override DbCommand CreateDbCommand() => new RecordingDbCommand(ExecutedCommands.Add);
    }

    private sealed class FakeDbTransaction(DbConnection connection) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection DbConnection => connection;
        public override void Commit() { }
        public override void Rollback() { }
    }

    private sealed class RecordingDbCommand(Action<ExecutedCommandSnapshot> onExecute) : DbCommand
    {
        private readonly EmptyParams _params = new();
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => _params;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }

        public override int ExecuteNonQuery()
        {
            RecordExecution(isAsync: false);
            return 0;
        }

        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
        {
            RecordExecution(isAsync: true);
            return Task.FromResult(0);
        }

        private void RecordExecution(bool isAsync)
        {
            var snapshot = _params.Cast<DbParameter>()
                .ToDictionary(p => p.ParameterName, p => (p.DbType, p.Value));
            onExecute(new ExecutedCommandSnapshot(CommandText, DbTransaction, snapshot, isAsync));
        }

        public override object? ExecuteScalar() => null;
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new DummyParam();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
    }

    private sealed class DummyParam : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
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

    private sealed class EmptyParams : DbParameterCollection
    {
        private readonly List<DbParameter> _list = [];
        public override int Count => _list.Count;
        public override object SyncRoot => _list;
        public override int Add(object value) { _list.Add((DbParameter)value); return _list.Count - 1; }
        public override void AddRange(Array values) { }
        public override void Clear() => _list.Clear();
        public override bool Contains(object value) => false;
        public override bool Contains(string value) => false;
        public override void CopyTo(Array array, int index) { }
        public override System.Collections.IEnumerator GetEnumerator() => _list.GetEnumerator();
        public override int IndexOf(object value) => -1;
        public override int IndexOf(string parameterName) => -1;
        public override void Insert(int index, object value) { }
        public override void Remove(object value) { }
        public override void RemoveAt(int index) { }
        public override void RemoveAt(string parameterName) { }
        protected override DbParameter GetParameter(int index) => _list[index];
        protected override DbParameter GetParameter(string parameterName) => _list[0];
        protected override void SetParameter(int index, DbParameter value) { }
        protected override void SetParameter(string parameterName, DbParameter value) { }
    }
}
