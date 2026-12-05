using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Dapper;
using nexthire_api.Data;

namespace nexthire_api.Billing;

/// <summary>
/// Serializes count → check → create for one organization and feature, so two concurrent activations cannot both pass
/// a check computed on the same count (9/10 + 2 concurrent = exactly one succeeds).
/// </summary>
public interface ICapacityLock
{
    /// <summary>Returns null when the lock could not be acquired in time.</summary>
    Task<IAsyncDisposable?> TryAcquireAsync(Guid orgId, string featureKey, TimeSpan timeout, CancellationToken ct = default);
}

/// <summary>SQL Server application lock (sp_getapplock, session owner) in the NextHire database: works across API instances.</summary>
public sealed class SqlCapacityLock : ICapacityLock
{
    private readonly IDbConnectionFactory _db;

    public SqlCapacityLock(IDbConnectionFactory db) => _db = db;

    internal static string Resource(Guid orgId, string featureKey) => $"nexa-billing:{orgId:N}:{featureKey}".ToLowerInvariant();

    public async Task<IAsyncDisposable?> TryAcquireAsync(Guid orgId, string featureKey, TimeSpan timeout, CancellationToken ct = default)
    {
        var connection = _db.CreateConnection();
        try
        {
            if (connection is DbConnection dbc) await dbc.OpenAsync(ct); else connection.Open();
            var result = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "DECLARE @r int; EXEC @r = sp_getapplock @Resource = @res, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = @ms; SELECT @r;",
                new { res = Resource(orgId, featureKey), ms = (int)Math.Clamp(timeout.TotalMilliseconds, 0, 120_000) },
                commandTimeout: (int)Math.Ceiling(timeout.TotalSeconds) + 15, cancellationToken: ct));
            if (result < 0)
            {
                connection.Dispose();
                return null;
            }
            return new Handle(connection, Resource(orgId, featureKey));
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private sealed class Handle(IDbConnection connection, string resource) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await connection.ExecuteAsync("EXEC sp_releaseapplock @Resource = @res, @LockOwner = 'Session';", new { res = resource });
            }
            catch
            {
                // Closing the session releases the lock anyway.
            }
            finally
            {
                connection.Dispose();
            }
        }
    }
}

/// <summary>Process-local lock (tests, single-instance tools).</summary>
public sealed class InMemoryCapacityLock : ICapacityLock
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public async Task<IAsyncDisposable?> TryAcquireAsync(Guid orgId, string featureKey, TimeSpan timeout, CancellationToken ct = default)
    {
        var gate = _locks.GetOrAdd(SqlCapacityLock.Resource(orgId, featureKey), _ => new SemaphoreSlim(1, 1));
        return await gate.WaitAsync(timeout, ct) ? new Release(gate) : null;
    }

    private sealed class Release(SemaphoreSlim gate) : IAsyncDisposable
    {
        private int _done;
        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) gate.Release();
            return ValueTask.CompletedTask;
        }
    }
}
