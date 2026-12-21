using System;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Refreshes the shopper's balances (feature 4): asks Spinwheel for fresh balance data on every
/// debt that supports it, waits until the data is ready, then returns the debts as feature 1 does.
/// </summary>
public class RefreshDebtsEndpoint : IEndpoint
{
    /// <summary>How long a single request waits for the refresh before answering 409. Kept just
    /// under 60 seconds so the endpoint always answers within the minute.</summary>
    private static readonly TimeSpan WaitBudget = TimeSpan.FromSeconds(55);

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/refresh",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, DebtService svc, ILinkedUserStore store,
                RefreshCoordinator coordinator, CancellationToken ct) =>
                await HandleAsync(user, svc, store, coordinator, ct))
            .Produces<DebtsResponse>()
            .WithTags("DebtEndpoints");
    }

    private static async Task<IResult> HandleAsync(ClaimsPrincipal user, DebtService svc,
        ILinkedUserStore store, RefreshCoordinator coordinator, CancellationToken ct)
    {
        if (!DebtApiHelpers.TryGetLinkedUser(user, store, out var userId, out var error))
            return error;

        try
        {
            var liabilities = await svc.GetLiabilitiesAsync(userId, ct);
            var refreshable = liabilities.Where(l => l.SupportsRefresh).Select(l => l.DebtId).ToList();
            if (refreshable.Count == 0)
                return DebtApiHelpers.Problem((int)HttpStatusCode.Conflict,
                    "None of your debts support a balance refresh, so there is nothing to refresh.");

            // Resume the in-flight refresh if there is one, otherwise start a new one. Starting
            // happens exactly once per in-flight refresh even under concurrent requests.
            var entry = coordinator.GetOrCreate(userId);
            await entry.EnsureStartedAsync(extId => svc.StartRefreshAsync(userId, extId, refreshable, ct));

            var deadline = DateTimeOffset.UtcNow + WaitBudget;
            while (true)
            {
                if (await svc.IsRefreshDoneAsync(userId, entry.ExtRequestId, ct))
                {
                    coordinator.Complete(userId, entry);
                    var updated = await svc.GetLiabilitiesAsync(userId, ct);
                    return Results.Ok(new DebtsResponse { Debts = updated.Select(d => d.ToDto()).ToList() });
                }

                if (DateTimeOffset.UtcNow >= deadline)
                    return DebtApiHelpers.Problem((int)HttpStatusCode.Conflict,
                        "The refresh is still running. Ask again shortly to pick it up.");

                await Task.Delay(PollInterval, ct);
            }
        }
        catch (SpinwheelException ex)
        {
            return DebtApiHelpers.FromSpinwheel(ex);
        }
    }
}
