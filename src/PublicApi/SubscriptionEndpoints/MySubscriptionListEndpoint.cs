using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the subscriptions belonging to the authenticated shopper.</summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, ClaimsPrincipal>
{
    private readonly ISubscriptionService _subscriptionService;
    private readonly UserManager<ApplicationUser> _userManager;

    public MySubscriptionListEndpoint(ISubscriptionService subscriptionService, UserManager<ApplicationUser> userManager)
    {
        _subscriptionService = subscriptionService;
        _userManager = userManager;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user) => await HandleAsync(user))
            .Produces<SubscriptionListResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "List my subscriptions",
                Description = "Lists the Maxio subscriptions belonging to the JWT-authenticated shopper.",
                OperationId = "subscriptions.listMine",
                Tags = new[] { "SubscriptionEndpoints" }
            });
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal principal)
    {
        var (userId, _) = await SubscriptionUser.ResolveAsync(principal, _userManager);
        var subscriptions = await _subscriptionService.ListSubscriptionsAsync(userId);

        var response = new SubscriptionListResponse(Guid.NewGuid());
        response.Subscriptions.AddRange(subscriptions.Select(SubscriptionMapper.ToDto));
        return Results.Ok(response);
    }
}
