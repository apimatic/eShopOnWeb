using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions owned by the authenticated shopper.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, HttpContext, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (HttpContext httpContext, IMaxioBillingService billingService) =>
            {
                return await HandleAsync(new MySubscriptionsRequest(), httpContext, billingService);
            })
            .Produces<MySubscriptionsResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        MySubscriptionsRequest request,
        HttpContext httpContext,
        IMaxioBillingService billingService)
    {
        var customer = await SubscriptionEndpointIdentity.ResolveAsync(httpContext);
        if (customer is null)
        {
            return Results.Unauthorized();
        }

        var response = new MySubscriptionsResponse(request.CorrelationId());
        var subscriptions = await billingService.GetSubscriptionsAsync(customer, httpContext.RequestAborted);
        response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDtoMapper.ToDto));

        return Results.Ok(response);
    }
}