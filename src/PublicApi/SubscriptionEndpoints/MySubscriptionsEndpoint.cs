using System.Linq;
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

public class MySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ISubscriptionService subscriptionService) =>
            {
                return await HandleAsync(subscriptionService);
            })
            .Produces<ListMySubscriptionsResponse>()
            .Produces<ApiError>(StatusCodes.Status502BadGateway)
            .Produces<ApiError>(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService)
    {
        var userName = SubscriptionEndpointHelpers.GetUserName(_httpContextAccessor.HttpContext);
        if (userName is null)
        {
            return SubscriptionEndpointHelpers.Unauthorized("The authenticated user identity was not found in the token.");
        }

        var cancellationToken = SubscriptionEndpointHelpers.GetCancellationToken(_httpContextAccessor);

        try
        {
            var subscriptions = await subscriptionService.GetSubscriptionsAsync(userName, cancellationToken);
            var response = new ListMySubscriptionsResponse
            {
                Subscriptions = subscriptions.Select(SubscriptionDto.FromDomain).ToList()
            };

            return Results.Ok(response);
        }
        catch (MaxioConfigurationException ex)
        {
            return SubscriptionEndpointHelpers.ConfigurationError(ex);
        }
        catch (MaxioApiException ex)
        {
            return SubscriptionEndpointHelpers.MaxioError(ex);
        }
    }
}
