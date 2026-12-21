using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated eShopOnWeb user's subscriptions as held in Maxio.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, HttpContext>
{
    private readonly ISubscriptionBillingService _billingService;
    private readonly UserManager<ApplicationUser> _userManager;

    public MySubscriptionListEndpoint(
        ISubscriptionBillingService billingService,
        UserManager<ApplicationUser> userManager)
    {
        _billingService = billingService;
        _userManager = userManager;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context) =>
            {
                return await HandleAsync(context);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "List my subscriptions",
                Description = "Lists Maxio subscriptions belonging to the authenticated user.",
                OperationId = "subscriptions.listMine",
                Tags = new[] { "SubscriptionEndpoints" }
            });
    }

    public async Task<IResult> HandleAsync(HttpContext context)
    {
        var response = new ListMySubscriptionsResponse();

        try
        {
            var userName = context.User.Identity?.Name;
            if (string.IsNullOrWhiteSpace(userName))
            {
                return Results.Unauthorized();
            }

            var user = await _userManager.FindByNameAsync(userName);
            if (user is null)
            {
                return Results.Unauthorized();
            }

            var subscriptions = await _billingService.GetSubscriptionsForUserAsync(user.Id, context.RequestAborted);
            response.Subscriptions.AddRange(subscriptions.Select(SubscriptionDto.From));
            return Results.Ok(response);
        }
        catch (System.Exception ex)
        {
            return SubscriptionErrorResults.From(ex);
        }
    }
}
