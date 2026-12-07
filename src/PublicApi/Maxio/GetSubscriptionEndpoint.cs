using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class GetSubscriptionEndpoint : IEndpoint<IResult, SubscriptionIdRequest>
{
    private readonly MaxioApiService _api;
    private readonly MaxioCustomerService _customers;
    private readonly IHttpContextAccessor _http;

    public GetSubscriptionEndpoint(
        MaxioApiService api,
        MaxioCustomerService customers,
        IHttpContextAccessor http)
    {
        _api = api;
        _customers = customers;
        _http = http;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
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

        try
        {
            var customerId = await _customers.GetOrCreateCustomerIdAsync(username, ct);
            var owned = await _api.GetOwnedSubscriptionAsync(customerId, request.SubscriptionId, ct);
            if (owned is null)
            {
                return MaxioResults.Error(StatusCodes.Status404NotFound, "Subscription not found for this shopper.");
            }

            var subscription = await _api.ReadSubscriptionAsync(request.SubscriptionId, ct);
            if (subscription.BalanceInCents is null)
            {
                return MaxioResults.Error(
                    StatusCodes.Status422UnprocessableEntity,
                    "Maxio did not return a balance for the subscription.");
            }

            return Results.Ok(MaxioMapping.ToSubscriptionDto(subscription));
        }
        catch (Exception ex)
        {
            return MaxioResults.FromException(ex);
        }
    }
}
