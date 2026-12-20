using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions reflected in the authenticated shopper's account.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, ISubscriptionBillingService>
{
    private readonly CurrentSubscriberResolver _subscriberResolver;

    public MySubscriptionListEndpoint(CurrentSubscriberResolver subscriberResolver)
    {
        _subscriberResolver = subscriberResolver;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionBillingService billingService) => await HandleAsync(billingService))
            .Produces<MySubscriptionListResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    [SwaggerOperation(
        Summary = "Lists the current user's subscriptions",
        Description = "Lists subscriptions held by the authenticated user at the billing provider.",
        OperationId = "subscriptions.listMine",
        Tags = new[] { "SubscriptionEndpoints" })]
    public async Task<IResult> HandleAsync(ISubscriptionBillingService billingService)
    {
        var response = new MySubscriptionListResponse();

        var subscriber = await _subscriberResolver.ResolveAsync();
        if (subscriber is null)
        {
            return Results.Unauthorized();
        }

        var subscriptions = await billingService.GetSubscriptionsForSubscriberAsync(subscriber.UserId);
        IReadOnlyList<SubscriptionDto> dtos = subscriptions.Select(SubscriptionCreateEndpoint.ToDto).ToArray();
        response.Subscriptions.AddRange(dtos);

        return Results.Ok(response);
    }
}
