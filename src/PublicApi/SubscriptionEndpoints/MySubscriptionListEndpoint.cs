using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists every subscription (any state) belonging to the authenticated user, as recorded in Maxio.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            async (
                HttpContext httpContext,
                ISubscriptionBillingService billingService,
                UserManager<ApplicationUser> userManager) =>
            {
                var (userId, _, error) = await SubscriptionEndpointHelpers.ResolveUserAsync(httpContext, userManager);
                if (error is not null)
                {
                    return error;
                }

                return await HandleAsync(new ListMySubscriptionsRequest { UserId = userId! }, billingService);
            })
            .RequireAuthorization(JwtBearerDefaults.AuthenticationScheme)
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsRequest request, ISubscriptionBillingService billingService)
    {
        var response = new ListMySubscriptionsResponse(request.CorrelationId());

        try
        {
            var subscriptions = await billingService.ListUserSubscriptionsAsync(request.UserId!);
            response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.FromSubscription));
            return Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            return SubscriptionEndpointHelpers.ToProblem(ex, request.CorrelationId());
        }
    }
}