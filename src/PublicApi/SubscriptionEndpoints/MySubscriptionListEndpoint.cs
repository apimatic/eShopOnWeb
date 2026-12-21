using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Shows the authenticated user's subscriptions with live Maxio state.</summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, IMaxioBillingService>
{
    private readonly UserManager<ApplicationUser> _userManager;

    public MySubscriptionListEndpoint(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, IMaxioBillingService billing, HttpContext httpContext) =>
                await HandleAsync(user, new ListMySubscriptionsRequest(), billing, httpContext.RequestAborted))
            .Produces<ListMySubscriptionsResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ListMySubscriptionsRequest request, IMaxioBillingService billing) =>
        HandleAsync(new ClaimsPrincipal(), request, billing, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        ClaimsPrincipal principal, ListMySubscriptionsRequest request, IMaxioBillingService billing,
        CancellationToken cancellationToken)
    {
        var (userId, _) = await SubscriptionUser.ResolveAsync(principal, _userManager).ConfigureAwait(false);
        var response = new ListMySubscriptionsResponse(request.CorrelationId());
        response.Subscriptions = await billing.ListMySubscriptionsAsync(userId, cancellationToken).ConfigureAwait(false);
        return Results.Ok(response);
    }
}
