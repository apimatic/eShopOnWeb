using System;
using System.Linq;
using System.Threading;
using Microsoft.eShopWeb.Infrastructure.Data;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeRequest>
{
    private readonly MaxioApiService _api;
    private readonly MaxioCustomerService _customers;
    private readonly MaxioClaimStore _claims;
    private readonly IHttpContextAccessor _http;
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(
        MaxioApiService api,
        MaxioCustomerService customers,
        MaxioClaimStore claims,
        IHttpContextAccessor http,
        ILogger<CreateSubscriptionEndpoint> logger)
    {
        _api = api;
        _customers = customers;
        _claims = claims;
        _http = http;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscribeRequest request) => await HandleAsync(request))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request)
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
        var claimKey = $"subscribe:{username}:{planHandle}";
        var subscriptionReference = $"{claimKey}:{Guid.NewGuid():N}";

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
            claim = await _claims.AcquireAsync(claimKey, TimeSpan.FromSeconds(60), subscriptionReference, ct);
            var paymentCollectionMethod = await _api.GetPaymentCollectionMethodAsync(ct);

            var subscription = await _api.CreateSubscriptionAsync(
                customerId,
                planHandle,
                paymentCollectionMethod,
                subscriptionReference,
                ct);

            await _claims.CompleteAsync(claim, subscriptionReference, ct);
            _logger.LogInformation("Created Maxio subscription {SubscriptionId} for {UserKey}", subscription.Id, username);

            return Results.Created(
                $"api/subscriptions/{subscription.Id}",
                MaxioMapping.ToSubscriptionDto(subscription));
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
            return await ReconcileAsync(claim, subscriptionReference, username, ct, ex);
        }
        catch (SdkConnectionException ex)
        {
            return await ReconcileAsync(claim, subscriptionReference, username, ct, ex);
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
        string subscriptionReference,
        string username,
        CancellationToken ct,
        Exception failure)
    {
        if (claim is null)
        {
            return MaxioResults.FromException(failure);
        }

        try
        {
            var found = await _api.TryFindSubscriptionByReferenceAsync(subscriptionReference, ct);
            if (found is not null)
            {
                await _claims.CompleteAsync(claim, subscriptionReference, ct);
                _logger.LogInformation("Reconciled Maxio subscription {SubscriptionId} for {UserKey}", found.Id, username);
                return Results.Created(
                    $"api/subscriptions/{found.Id}",
                    MaxioMapping.ToSubscriptionDto(found));
            }
        }
        catch
        {
            // The outcome remains unknown; record it for the sweep.
        }

        await _claims.MarkUnknownAsync(claim, subscriptionReference, ct);
        return MaxioResults.Error(
            StatusCodes.Status503ServiceUnavailable,
            "Maxio did not confirm the subscription; it may still be created.");
    }
}
