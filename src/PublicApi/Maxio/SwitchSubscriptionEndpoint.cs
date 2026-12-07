using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Data;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionRequest>
{
    private readonly MaxioApiService _api;
    private readonly MaxioCustomerService _customers;
    private readonly MaxioClaimStore _claims;
    private readonly IHttpContextAccessor _http;

    public SwitchSubscriptionEndpoint(
        MaxioApiService api,
        MaxioCustomerService customers,
        MaxioClaimStore claims,
        IHttpContextAccessor http)
    {
        _api = api;
        _customers = customers;
        _claims = claims;
        _http = http;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, SwitchPlanRequest request) =>
                    await HandleAsync(new SwitchSubscriptionRequest
                    {
                        SubscriptionId = subscriptionId,
                        PlanHandle = request.PlanHandle
                    }))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionRequest request)
    {
        var ct = _http.HttpContext?.RequestAborted ?? default;
        var username = _http.HttpContext?.User?.Identity?.Name;

        if (string.IsNullOrWhiteSpace(username))
        {
            return MaxioResults.Error(StatusCodes.Status401Unauthorized, "A signed-in shopper is required.");
        }

        var planHandle = request.PlanHandle?.Trim();
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            return MaxioResults.Error(StatusCodes.Status422UnprocessableEntity, "A plan handle is required.");
        }

        MaxioOperationClaim? claim = null;
        var claimKey = $"switch:{request.SubscriptionId}:{planHandle}";

        try
        {
            var plans = await _api.ListPlansAsync(ct);
            if (!plans.Any(plan => string.Equals(plan.Handle, planHandle, StringComparison.OrdinalIgnoreCase)))
            {
                return MaxioResults.Error(
                    StatusCodes.Status422UnprocessableEntity,
                    $"Unknown plan handle '{planHandle}'.");
            }

            var customerId = await _customers.GetOrCreateCustomerIdAsync(username, ct);
            var owned = await _api.GetOwnedSubscriptionAsync(customerId, request.SubscriptionId, ct);
            if (owned is null)
            {
                return MaxioResults.Error(StatusCodes.Status404NotFound, "Subscription not found for this shopper.");
            }

            claim = await _claims.AcquireAsync(claimKey, TimeSpan.FromSeconds(30), request.SubscriptionId.ToString(), ct);

            if (MaxioMapping.IsCanceled(owned))
            {
                await _api.ReactivateSubscriptionAsync(request.SubscriptionId, ct);
            }

            var switched = await _api.UpdateSubscriptionAsync(
                request.SubscriptionId,
                new UpdateSubscription { ProductHandle = planHandle },
                ct);

            await _claims.CompleteAsync(claim, request.SubscriptionId.ToString(), ct);
            return Results.Ok(MaxioMapping.ToSubscriptionDto(switched));
        }
        catch (MaxioProviderException ex)
        {
            if (claim is not null)
            {
                await _claims.ReleaseAsync(claim, ct);
            }

            return MaxioResults.FromException(ex);
        }
        catch (SdkTimeoutException ex)
        {
            return await ReconcileAsync(claim, request.SubscriptionId, planHandle, ct, ex);
        }
        catch (SdkConnectionException ex)
        {
            return await ReconcileAsync(claim, request.SubscriptionId, planHandle, ct, ex);
        }
        catch (Exception ex)
        {
            if (claim is not null)
            {
                await _claims.ReleaseAsync(claim, ct);
            }

            return MaxioResults.FromException(ex);
        }
    }

    private async Task<IResult> ReconcileAsync(
        MaxioOperationClaim? claim,
        int subscriptionId,
        string planHandle,
        CancellationToken ct,
        Exception failure)
    {
        if (claim is null)
        {
            return MaxioResults.FromException(failure);
        }

        try
        {
            var current = await _api.TryReadSubscriptionAsync(subscriptionId, ct);
            if (string.Equals(current?.Product?.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            {
                await _claims.CompleteAsync(claim, subscriptionId.ToString(), ct);
                return Results.Ok(MaxioMapping.ToSubscriptionDto(current!));
            }
        }
        catch
        {
        }

        await _claims.MarkUnknownAsync(claim, subscriptionId.ToString(), ct);
        return MaxioResults.Error(StatusCodes.Status503ServiceUnavailable, "Maxio did not confirm the plan switch.");
    }
}
