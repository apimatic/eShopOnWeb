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

public sealed record SubscribeRequest(string? ProductHandle);

public sealed class SubscriptionCreateEndpoint : IEndpoint<IResult, SubscribeRequest, UserManager<ApplicationUser>>
{
    private readonly SubscriptionEnrollmentService _subscriptions;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<SubscriptionCreateEndpoint> _logger;

    public SubscriptionCreateEndpoint(
        SubscriptionEnrollmentService subscriptions,
        UserManager<ApplicationUser> userManager,
        IHttpContextAccessor httpContextAccessor,
        ILogger<SubscriptionCreateEndpoint> logger)
    {
        _subscriptions = subscriptions;
        _userManager = userManager;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (SubscribeRequest request, CancellationToken cancellationToken) =>
                await HandleAsync(request, _httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal(), cancellationToken))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, UserManager<ApplicationUser> userManager)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        return HandleAsync(request, httpContext?.User ?? new ClaimsPrincipal(), httpContext?.RequestAborted ?? CancellationToken.None);
    }

    private async Task<IResult> HandleAsync(
        SubscribeRequest request,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        var userName = principal.FindFirstValue(ClaimTypes.Name) ?? principal.Identity?.Name;
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscription = await _subscriptions.SubscribeAsync(user, request.ProductHandle?.Trim(), cancellationToken);
            return Results.Created($"api/subscriptions/{subscription.SubscriptionId}", subscription);
        }
        catch (SubscriptionPlanNotFoundException)
        {
            return Results.NotFound(new { error = "The requested plan is not available." });
        }
        catch (SubscriptionEnrollmentInProgressException)
        {
            return Results.Conflict(new { error = "This enrollment is still being reconciled with the billing service. Retry shortly." });
        }
        catch (MaxioApiException exception)
        {
            _logger.LogWarning("Maxio enrollment failed with HTTP {StatusCode}.", (int)exception.StatusCode);
            return Results.Problem("The billing service could not complete the enrollment.", statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
