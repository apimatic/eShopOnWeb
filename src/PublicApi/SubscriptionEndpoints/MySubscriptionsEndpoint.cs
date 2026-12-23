using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext context,
                ISubscriptionBillingService billingService) => HandleAsync(context, billingService))
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext context, ISubscriptionBillingService billingService)
    {
        var customer = SubscriptionEndpointSupport.GetCustomer(context);
        if (customer == null)
        {
            return Results.Unauthorized();
        }

        try
        {
            return Results.Ok(await billingService.GetSubscriptionsAsync(customer, context.RequestAborted));
        }
        catch (SubscriptionBillingException ex)
        {
            return Results.Problem(title: ex.Message, statusCode: (int)ex.StatusCode);
        }
    }
}
