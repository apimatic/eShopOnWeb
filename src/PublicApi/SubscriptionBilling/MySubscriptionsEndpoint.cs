using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, MaxioSubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (HttpContext context, MaxioSubscriptionBillingService billing) => await HandleAsync(context, billing))
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext context, MaxioSubscriptionBillingService billing)
    {
        try
        {
            return Results.Ok(await billing.GetMySubscriptionsAsync(context));
        }
        catch (SubscriptionBillingException exception)
        {
            return SubscriptionEndpointResults.Problem(context, exception);
        }
    }
}
