using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan (hero flow).
/// Idempotent: a repeated subscribe for the same plan returns the existing
/// live subscription instead of creating a duplicate.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, MaxioSubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly UserManager<ApplicationUser> _userManager;

    public CreateSubscriptionEndpoint(IHttpContextAccessor httpContextAccessor, UserManager<ApplicationUser> userManager)
    {
        _httpContextAccessor = httpContextAccessor;
        _userManager = userManager;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreateSubscriptionRequest request, MaxioSubscriptionService subscriptionService) =>
            {
                return await HandleAsync(request, subscriptionService);
            })
           .Produces<CreateSubscriptionResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, MaxioSubscriptionService subscriptionService)
    {
        var identity = await ResolveIdentityAsync();
        if (identity is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var result = await subscriptionService.SubscribeAsync(identity, request.ProductHandle);

            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                AlreadySubscribed = !result.WasNewlyCreated,
                Subscription = SubscriptionDto.FromSubscription(result.Subscription)
            };

            return Results.Ok(response);
        }
        catch (MaxioProductNotFoundException ex)
        {
            return Results.NotFound(new { message = ex.Message });
        }
    }

    private async Task<MaxioCustomerIdentity?> ResolveIdentityAsync()
    {
        var userName = AuthenticatedUserResolver.ResolveUserName(_httpContextAccessor.HttpContext?.User);
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        // The token carries the username; resolve the current identity record so the
        // Maxio customer is created with the user's real email (and stale tokens for
        // deleted users are rejected).
        var user = await _userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        return MaxioCustomerIdentity.FromUser(user.UserName!, user.Email);
    }
}