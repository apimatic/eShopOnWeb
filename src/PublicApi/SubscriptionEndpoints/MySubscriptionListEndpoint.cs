using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.SubscriptionBilling;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions owned by the authenticated shopper.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (HttpContext context, ISubscriptionBillingService billingService) =>
                await HandleAsync(context, billingService))
            .Produces<MySubscriptionListResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Lists my subscriptions",
                Description = "Returns the Maxio subscriptions belonging to the authenticated user"
            });
    }

    public async Task<IResult> HandleAsync(HttpContext context, ISubscriptionBillingService billingService)
    {
        var owner = await SubscriptionEndpointHelpers.ResolveOwnerAsync(context);
        if (owner is null)
        {
            return Results.Unauthorized();
        }

        var response = new MySubscriptionListResponse(Guid.NewGuid());
        try
        {
            var subscriptions = await billingService.GetSubscriptionsAsync(owner, context.RequestAborted);
            foreach (var subscription in subscriptions)
            {
                response.Subscriptions.Add(SubscriptionEndpointHelpers.ToDto(subscription));
            }

            return Results.Ok(response);
        }
        catch (MaxioApiException exception)
        {
            return SubscriptionEndpointHelpers.FromBillingException(exception);
        }
    }
}
