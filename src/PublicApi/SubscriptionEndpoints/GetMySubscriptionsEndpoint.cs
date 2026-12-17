using System.Linq;
using System.Threading.Tasks;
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
/// Lists the subscriptions belonging to the authenticated user
/// </summary>
public class GetMySubscriptionsEndpoint : IEndpoint<IResult, GetMySubscriptionsCommand, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, UserManager<ApplicationUser> userManager, IMaxioBillingService billingService) =>
            {
                var user = await CurrentUserResolver.ResolveAsync(userManager, context.User);
                if (user is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new GetMySubscriptionsCommand(user), billingService);
            })
            .Produces<GetMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(GetMySubscriptionsCommand command, IMaxioBillingService billingService)
    {
        var subscriptions = await billingService.GetMySubscriptionsAsync(command.User);
        var response = new GetMySubscriptionsResponse(command.CorrelationId());
        response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDtoMapper.Map));
        return Results.Ok(response);
    }
}

public class GetMySubscriptionsCommand : BaseRequest
{
    public BillingUser User { get; }

    public GetMySubscriptionsCommand(BillingUser user)
    {
        User = user;
    }
}
