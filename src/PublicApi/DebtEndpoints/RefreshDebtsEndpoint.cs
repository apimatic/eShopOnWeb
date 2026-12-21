using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.Extensions.DependencyInjection;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Refreshes real-time balances for the linked shopper's eligible debts (feature 4).
/// Waits up to 60 seconds for the data; a retry while a refresh is still running
/// resumes the same refresh rather than starting another.
/// </summary>
public class RefreshDebtsEndpoint : IEndpoint<IResult, HttpContext>
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/debts/refresh",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (HttpContext context, CancellationToken cancellationToken) => await HandleAsync(context))
            .Produces<ListDebtsResponse>()
            .WithTags("DebtEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext context)
    {
        var links = context.RequestServices.GetRequiredService<ISpinwheelUserLinkStore>();
        if (!DebtEndpointHelpers.TryResolveLinkedUser(context, links, out var shopperId, out var spinwheelUserId, out var error))
        {
            return error!;
        }

        var client = context.RequestServices.GetRequiredService<ISpinwheelClient>();
        var coordinator = context.RequestServices.GetRequiredService<IRefreshCoordinator>();
        var ct = context.RequestAborted;

        var debtsResult = await client.GetDebtsAsync(spinwheelUserId, ct);
        if (!debtsResult.IsSuccess)
        {
            return DebtEndpointHelpers.FromUpstream(debtsResult.UpstreamStatusCode, debtsResult.Reason);
        }

        var refreshableCardIds = debtsResult.Value!
            .Where(d => d.Type == DebtType.CreditCard && d.SupportsBalanceRefresh)
            .Select(d => d.DebtId)
            .ToList();

        if (refreshableCardIds.Count == 0)
        {
            return DebtEndpointHelpers.Error(StatusCodes.Status409Conflict,
                "None of your debts support a balance refresh.");
        }

        // Start a new refresh, or resume the shopper's in-flight one.
        var acquire = await coordinator.AcquireAsync(
            shopperId,
            extRequestId => client.StartRefreshAsync(spinwheelUserId, extRequestId, refreshableCardIds, ct),
            ct);
        if (!acquire.IsSuccess)
        {
            return DebtEndpointHelpers.FromUpstream(acquire.UpstreamStatusCode, acquire.Reason);
        }

        var extRequestId = acquire.Value!;
        var deadline = DateTimeOffset.UtcNow + MaxWait;

        while (true)
        {
            var status = await client.GetRefreshStatusAsync(spinwheelUserId, extRequestId, ct);
            if (status.IsSuccess && status.Value!.AllDone && !status.Value.IsEmpty)
            {
                coordinator.Complete(shopperId);
                return await FreshDebtsAsync(client, spinwheelUserId, ct);
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                // Keep the in-flight refresh so the next request resumes it.
                return DebtEndpointHelpers.Error(StatusCodes.Status409Conflict,
                    "Your balance refresh is still running. Try again shortly.");
            }

            await Task.Delay(PollInterval, ct);
        }
    }

    private static async Task<IResult> FreshDebtsAsync(ISpinwheelClient client, string spinwheelUserId, CancellationToken ct)
    {
        var result = await client.GetDebtsAsync(spinwheelUserId, ct);
        if (!result.IsSuccess)
        {
            return DebtEndpointHelpers.FromUpstream(result.UpstreamStatusCode, result.Reason);
        }
        return Results.Ok(new ListDebtsResponse { Debts = result.Value!.Select(DebtDto.From).ToList() });
    }
}
