using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using ClientReq = MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Studio features. Reads are in StudioService.Reads.cs; bookings, cancellations and the first-booking client
/// creation are in StudioService.Bookings.cs. Every write follows: claim (insert-or-fail on a primary key)
/// -> Mindbody call -> record the result on the claim.
/// </summary>
public partial class StudioService
{
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan ClaimPoll = TimeSpan.FromMilliseconds(200);

    private readonly StudioGateway _gateway;
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioService> _logger;

    public StudioService(StudioGateway gateway, IServiceScopeFactory scopes, TimeProvider time, ILogger<StudioService> logger)
    {
        _gateway = gateway;
        _scopes = scopes;
        _time = time;
        _logger = logger;
    }

    public static string UserKey(string userName) => userName.Trim().ToUpperInvariant();

    // ------------------------------------------------------------------ claim store helpers (each op in its own scope)

    private async Task<T> Db<T>(Func<AppIdentityDbContext, Task<T>> work)
    {
        await using var scope = _scopes.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>());
    }

    private static bool IsKeyConflict(Exception ex) =>
        ex is DbUpdateException || ex is InvalidOperationException || ex is ArgumentException;

    private Task<bool> TryInsert<TRow>(TRow row) where TRow : class => Db(async db =>
    {
        db.Add(row);
        try { await db.SaveChangesAsync(); return true; }
        catch (Exception ex) when (IsKeyConflict(ex)) { return false; }
    });

    private static bool IsStale(DateTime updatedUtc, bool unknown, DateTimeOffset now) =>
        unknown || now.UtcDateTime - updatedUtc > StaleClaim;
}
