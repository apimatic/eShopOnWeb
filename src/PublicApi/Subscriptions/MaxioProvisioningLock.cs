using System;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioProvisioningLock(AppIdentityDbContext dbContext)
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ProcessLocks = new();

    public async Task<IAsyncDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
    {
        if (!dbContext.Database.IsSqlServer())
        {
            var semaphore = ProcessLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
            await semaphore.WaitAsync(cancellationToken);
            return new SemaphoreLease(semaphore);
        }

        var resource = "eshop-maxio:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var connection = dbContext.Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
        {
            await dbContext.Database.OpenConnectionAsync(cancellationToken);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "DECLARE @result int; EXEC @result = sys.sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 15000; SELECT @result;";
            AddResourceParameter(command, resource);
            var result = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
            if (result < 0)
            {
                throw new TimeoutException("Timed out waiting for the Maxio provisioning lock.");
            }

            return new SqlServerLease(dbContext, connection, resource, openedHere);
        }
        catch
        {
            if (openedHere)
            {
                await dbContext.Database.CloseConnectionAsync();
            }

            throw;
        }
    }

    private static void AddResourceParameter(DbCommand command, string resource)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@resource";
        parameter.DbType = DbType.String;
        parameter.Size = 255;
        parameter.Value = resource;
        command.Parameters.Add(parameter);
    }

    private sealed class SemaphoreLease(SemaphoreSlim semaphore) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            semaphore.Release();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SqlServerLease(
        AppIdentityDbContext dbContext,
        DbConnection connection,
        string resource,
        bool openedHere) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "EXEC sys.sp_releaseapplock @Resource = @resource, @LockOwner = 'Session';";
                AddResourceParameter(command, resource);
                await command.ExecuteNonQueryAsync(CancellationToken.None);
            }
            finally
            {
                if (openedHere)
                {
                    await dbContext.Database.CloseConnectionAsync();
                }
            }
        }
    }
}
