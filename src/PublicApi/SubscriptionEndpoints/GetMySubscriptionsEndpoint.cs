using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class GetMySubscriptionsEndpoint : IEndpoint<IResult, GetMySubscriptionsRequest, MaxioSubscriptionService>
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public GetMySubscriptionsEndpoint(UserManager<ApplicationUser> userManager, IHttpContextAccessor httpContextAccessor)
    {
        _userManager = userManager;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (MaxioSubscriptionService service) =>
                await HandleAsync(new GetMySubscriptionsRequest(), service))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionResponse[]>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(GetMySubscriptionsRequest request, MaxioSubscriptionService service)
    {
        var context = _httpContextAccessor.HttpContext;
        var user = await _userManager.FindByNameAsync(context?.User.Identity?.Name ?? string.Empty);
        if (user is null)
            return Results.Unauthorized();

        var cancellationToken = context?.RequestAborted ?? CancellationToken.None;
        var subscriptions = await service.GetMySubscriptionsAsync(user, cancellationToken);
        return Results.Ok(subscriptions);
    }
}

public sealed class GetMySubscriptionsRequest
{
}

