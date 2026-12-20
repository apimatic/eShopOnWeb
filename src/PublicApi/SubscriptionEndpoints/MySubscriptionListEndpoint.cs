using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions belonging to the authenticated eShopOnWeb user.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, IMaxioBillingService>
{
    private readonly ISubscriptionUserAccessor _userAccessor;

    public MySubscriptionListEndpoint(ISubscriptionUserAccessor userAccessor)
    {
        _userAccessor = userAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (IMaxioBillingService billingService) =>
            {
                return await HandleAsync(billingService);
            })
            .Produces<ListMySubscriptionsResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    [SwaggerOperation(
        Summary = "Lists my subscriptions",
        Description = "Returns the current user's subscriptions as recorded in Maxio.",
        OperationId = "subscriptions.listMine",
        Tags = new[] { "SubscriptionEndpoints" })]
    public async Task<IResult> HandleAsync(IMaxioBillingService billingService)
    {
        var response = new ListMySubscriptionsResponse();
        var user = await _userAccessor.GetCurrentUserAsync();
        var subscriptions = await billingService.GetMySubscriptionsAsync(user);
        response.Subscriptions.AddRange(subscriptions);
        return Results.Ok(response);
    }
}
