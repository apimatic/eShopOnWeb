using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated shopper's Maxio subscriptions.
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly UserManager<ApplicationUser> _userManager;

    public MySubscriptionsEndpoint(
        IHttpContextAccessor httpContextAccessor,
        UserManager<ApplicationUser> userManager)
    {
        _httpContextAccessor = httpContextAccessor;
        _userManager = userManager;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ISubscriptionBillingService billingService) =>
            {
                return await HandleAsync(billingService);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionBillingService billingService)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        if (httpContext is null)
        {
            return SubscriptionEndpointHelpers.Unauthorized("The request is not authenticated.");
        }

        var profile = await SubscriptionEndpointHelpers.ResolveCustomerProfileAsync(
            httpContext.User,
            _userManager,
            httpContext.RequestAborted);
        if (profile is null)
        {
            return SubscriptionEndpointHelpers.Unauthorized("The authenticated user could not be resolved.");
        }

        try
        {
            var subscriptions = await billingService.GetSubscriptionsAsync(
                profile.Reference,
                httpContext.RequestAborted);
            var response = new MySubscriptionsResponse();
            response.Subscriptions.AddRange(subscriptions.Select(subscription => subscription.ToDto()));
            return Results.Ok(response);
        }
        catch (BillingException exception)
        {
            return SubscriptionEndpointHelpers.ToErrorResult(exception);
        }
    }
}
