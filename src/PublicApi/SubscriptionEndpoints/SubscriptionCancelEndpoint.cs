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
/// Cancels one of the signed-in shopper's subscriptions.
/// </summary>
public class SubscriptionCancelEndpoint : IEndpoint<IResult, SubscriptionActionRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, MaxioBillingService service) =>
                await HandleAsync(new SubscriptionActionRequest { SubscriptionId = subscriptionId }, service))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionActionRequest request, MaxioBillingService service)
    {
        try
        {
            return Results.Ok(await service.CancelAsync(request.SubscriptionId));
        }
        catch (BillingException ex)
        {
            return ApiResults.Failure(ex);
        }
    }
}
