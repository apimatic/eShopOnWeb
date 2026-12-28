using System.Security.Claims;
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
/// Moves one of the calling user's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest request, ClaimsPrincipal user,
                ISubscriptionBilling billing, CancellationToken ct) =>
                await HandleAsync(subscriptionId, request, user, billing, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, SwitchSubscriptionRequest request,
        ClaimsPrincipal user, ISubscriptionBilling billing, CancellationToken ct)
    {
        var response = new SubscriptionResponse(request.CorrelationId());
        try
        {
            response.Subscription = await billing.SwitchAsync(user, subscriptionId, request.PlanHandle, ct);
            return Results.Ok(response);
        }
        catch (BillingException ex) { return BillingResults.Failure(ex); }
    }
}
