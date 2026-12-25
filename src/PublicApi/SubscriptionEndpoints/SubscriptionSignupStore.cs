using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscriptionSignupStore(AppIdentityDbContext db, InMemorySignupReservations inMemory)
{
    public async Task<bool> TryReserveAsync(string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        key = NormalizeKey(key);
        var now = DateTimeOffset.UtcNow;

        if (db.Database.IsInMemory())
        {
            return inMemory.TryReserve(key, now);
        }

        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO [SubscriptionSignupIntents] ([Key], [ReservedAtUtc]) VALUES ({key}, {now})", ct);
            return true;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            // The reservation key is the table's only unique constraint.
            return false;
        }
    }

    // Only release when the provider explicitly rejects the signup with a 422.
    public async Task ReleaseAsync(string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        key = NormalizeKey(key);

        if (db.Database.IsInMemory())
        {
            inMemory.Release(key);
            return;
        }

        await db.SubscriptionSignupIntents.Where(intent => intent.Key == key).ExecuteDeleteAsync(ct);
    }

    private static string NormalizeKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length > SubscriptionSignupIntent.KeyMaxLength)
        {
            throw new ArgumentException($"Reservation keys cannot exceed {SubscriptionSignupIntent.KeyMaxLength} characters.", nameof(key));
        }

        // SQL Server ignores trailing spaces in comparisons, even with a binary collation.
        key = key.TrimEnd(' ');
        ArgumentException.ThrowIfNullOrEmpty(key);
        return key;
    }
}

internal sealed class InMemorySignupReservations
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _reservations = new(StringComparer.Ordinal);

    internal bool TryReserve(string key, DateTimeOffset reservedAtUtc) => _reservations.TryAdd(key, reservedAtUtc);

    internal void Release(string key) => _reservations.TryRemove(key, out _);
}
