using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Data;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class PauseSubscriptionEndpoint : IEndpoint<IResult, SubscriptionIdRequest>
{
    private readonly MaxioApiService _api;
    private readonly MaxioCustomerService _customers;
    private readonly MaxioClaimStore _claims;
    private readonly IHttpContextAccessor _http;

    public PauseSubscriptionEndpoint(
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
        app.MapPost("api/subscriptions/{subscriptionId:int}/pause",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId) => await HandleAsync(new SubscriptionIdRequest(subscriptionId)))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionIdRequest request)
    {
        var ct = _http.HttpContext?.RequestAborted ?? default;
        var username = _http.HttpContext?.User?.Identity?.Name;

        if (string.IsNullOrWhiteSpace(username))
        {
            return MaxioResults.Error(StatusCodes.Status401Unauthorized, "A signed-in shopper is required.");
        }

        MaxioOperationClaim? claim = null;
        var claimKey = $"pause:{request.SubscriptionId}";

        try
        {
            var customerId = await _customers.GetOrCreateCustomerIdAsync(username, ct);
            var owned = await _api.GetOwnedSubscriptionAsync(customerId, request.SubscriptionId, ct);
            if (owned is null)
            {
                return MaxioResults.Error(StatusCodes.Status404NotFound, "Subscription not found for this shopper.");
            }

            var subscription = await _api.ReadSubscriptionAsync(request.SubscriptionId, ct);
            if (subscription.NextAssessmentAt is not null
                && subscription.NextAssessmentAt <= DateTimeOffset.UtcNow.AddHours(24))
            {
                return MaxioResults.Error(
                    StatusCodes.Status422UnprocessableEntity,
                    "A subscription cannot be paused within 24 hours of its next billing date.");
            }

            claim = await _claims.AcquireAsync(claimKey, TimeSpan.FromSeconds(30), request.SubscriptionId.ToString(), ct);
            var paused = await _api.PauseSubscriptionAsync(request.SubscriptionId, ct);
            await _claims.CompleteAsync(claim, request.SubscriptionId.ToString(), ct);
            return Results.Ok(MaxioMapping.ToSubscriptionDto(paused));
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
            return await ReconcileAsync(claim, claimKey, request.SubscriptionId, ct, ex);
        }
        catch (SdkConnectionException ex)
        {
            return await ReconcileAsync(claim, claimKey, request.SubscriptionId, ct, ex);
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
        string claimKey,
        int subscriptionId,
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
            if (MaxioMapping.IsPaused(current))
            {
                await _claims.CompleteAsync(claim, subscriptionId.ToString(), ct);
                return Results.Ok(MaxioMapping.ToSubscriptionDto(current!));
            }
        }
        catch
        {
        }

        await _claims.MarkUnknownAsync(claim, subscriptionId.ToString(), ct);
        return MaxioResults.Error(StatusCodes.Status503ServiceUnavailable, "Maxio did not confirm the pause.");
    }
}
