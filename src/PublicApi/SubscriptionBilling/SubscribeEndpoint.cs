using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, MaxioSubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (SubscribeRequest request, HttpContext context, MaxioSubscriptionBillingService billing) => await HandleAsync(request, context, billing))
            .Produces<MySubscriptionResponse>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context, MaxioSubscriptionBillingService billing)
    {
        try
        {
            var subscription = await billing.SubscribeAsync(request, context);
            return Results.Created("/api/my-subscriptions", subscription);
        }
        catch (SubscriptionBillingException exception)
        {
            return SubscriptionEndpointResults.Problem(context, exception);
        }
    }
}
