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
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeRequest, UserManager<ApplicationUser>, SubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateSubscriptionEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (SubscribeRequest request, UserManager<ApplicationUser> userManager, SubscriptionBillingService billingService) => HandleAsync(request, userManager, billingService))
            .Produces<SubscribeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, UserManager<ApplicationUser> userManager, SubscriptionBillingService billingService)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var user = await ResolveUserAsync(httpContext?.User, userManager);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var cancellationToken = httpContext?.RequestAborted ?? CancellationToken.None;
            var response = await billingService.SubscribeAsync(user, request.PlanHandle ?? string.Empty, cancellationToken);
            return response.IsPending
                ? Results.Accepted("/api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (MaxioBillingException ex)
        {
            return Results.Problem(statusCode: ex.StatusCode, detail: ex.PublicMessage);
        }
    }

    internal static async Task<ApplicationUser?> ResolveUserAsync(
        ClaimsPrincipal? principal,
        UserManager<ApplicationUser> userManager)
    {
        var userName = principal?.FindFirstValue(ClaimTypes.Name) ?? principal?.Identity?.Name;
        return string.IsNullOrWhiteSpace(userName)
            ? null
            : await userManager.FindByNameAsync(userName);
    }
}
