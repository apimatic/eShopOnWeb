using System.Security.Claims;
using System.Threading.Tasks;
using AutoMapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscriptions recorded for the authenticated user in Maxio (all states, including
/// canceled/expired). Returns an empty list when the user has no Maxio customer yet.
/// GET /api/my-subscriptions
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, SubscriptionSignupInfo, IMaxioSubscriptionService>
{
    private readonly IMapper _mapper;

    public MySubscriptionListEndpoint(IMapper mapper)
    {
        _mapper = mapper;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (UserManager<ApplicationUser> userManager, ClaimsPrincipal principal, IMaxioSubscriptionService subscriptionService) =>
            {
                var signupInfo = await SubscriptionUserResolver.ResolveAsync(userManager, principal);
                if (signupInfo is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(signupInfo, subscriptionService);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionSignupInfo signupInfo, IMaxioSubscriptionService subscriptionService)
    {
        var response = new ListMySubscriptionsResponse();

        var subscriptions = await subscriptionService.GetSubscriptionsAsync(signupInfo);

        foreach (var subscription in subscriptions)
        {
            response.Subscriptions.Add(_mapper.Map<SubscriptionDto>(subscription));
        }

        return Results.Ok(response);
    }
}