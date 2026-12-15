using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Cancel one of the signed-in shopper's subscriptions.
/// </summary>
public class SubscriptionCancelEndpoint : IEndpoint<IResult, SubscriptionIdRequest, MaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionCancelEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, MaxioBillingService billing, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new SubscriptionIdRequest(subscriptionId), billing, cancellationToken);
            })
            .Produces<SubscriptionViewResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionIdRequest request, MaxioBillingService billing) =>
        HandleAsync(request, billing, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        SubscriptionIdRequest request,
        MaxioBillingService billing,
        CancellationToken cancellationToken)
    {
        var userName = _httpContextAccessor.HttpContext?.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscription = await billing.CancelAsync(userName, request.SubscriptionId, cancellationToken);
            return Results.Ok(new SubscriptionViewResponse { Subscription = subscription });
        }
        catch (MaxioApiException ex)
        {
            return MaxioEndpointResults.FromException(ex);
        }
    }
}
