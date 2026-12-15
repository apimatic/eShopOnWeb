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
/// Subscribes the signed-in shopper to a plan without card details.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, MaxioBillingService service) => await HandleAsync(request, service))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, MaxioBillingService service)
    {
        try
        {
            var dto = await service.SubscribeAsync(request.PlanHandle ?? request.Handle ?? request.Plan);
            return Results.Created($"api/subscriptions/{dto.Id}", dto);
        }
        catch (BillingException ex)
        {
            return ApiResults.Failure(ex);
        }
    }
}
