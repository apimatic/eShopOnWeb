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
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, UserManager<ApplicationUser>>
{
    private readonly SubscriptionEnrollmentService _subscriptions;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<MySubscriptionsEndpoint> _logger;

    public MySubscriptionsEndpoint(
        SubscriptionEnrollmentService subscriptions,
        UserManager<ApplicationUser> userManager,
        IHttpContextAccessor httpContextAccessor,
        ILogger<MySubscriptionsEndpoint> logger)
    {
        _subscriptions = subscriptions;
        _userManager = userManager;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CancellationToken cancellationToken) =>
                await HandleAsync(_httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal(), cancellationToken))
            .Produces<SubscriptionDto[]>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(UserManager<ApplicationUser> userManager)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        return HandleAsync(httpContext?.User ?? new ClaimsPrincipal(), httpContext?.RequestAborted ?? CancellationToken.None);
    }

    private async Task<IResult> HandleAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var userName = principal.FindFirstValue(ClaimTypes.Name) ?? principal.Identity?.Name;
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            return Results.Ok(await _subscriptions.GetMySubscriptionsAsync(user, cancellationToken));
        }
        catch (MaxioApiException exception)
        {
            _logger.LogWarning("Maxio subscription lookup failed with HTTP {StatusCode}.", (int)exception.StatusCode);
            return Results.Problem("The billing service is unavailable.", statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
