using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions of the authenticated user, as tracked by Maxio.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, IHttpContextAccessor, ISubscriptionProvisioningService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (IHttpContextAccessor httpContextAccessor, ISubscriptionProvisioningService provisioningService) =>
            {
                return await HandleAsync(httpContextAccessor, provisioningService);
            })
           .Produces<ListMySubscriptionsResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(IHttpContextAccessor httpContextAccessor, ISubscriptionProvisioningService provisioningService)
    {
        var response = new ListMySubscriptionsResponse();

        var userName = httpContextAccessor.HttpContext?.User.GetUserName();
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscriptions = await provisioningService.GetSubscriptionsAsync(userName);

            response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.FromSubscription));

            return Results.Ok(response);
        }
        catch (UserNotFoundException)
        {
            return Results.Unauthorized();
        }
        catch (MaxioApiException)
        {
            return Results.Problem(
                title: "The Maxio Billing API could not be reached or rejected the request.",
                statusCode: StatusCodes.Status502BadGateway);
        }
    }
}