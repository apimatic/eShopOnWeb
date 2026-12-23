using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateSubscriptionEndpoint(
        UserManager<ApplicationUser> userManager,
        IHttpContextAccessor httpContextAccessor)
    {
        _userManager = userManager;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (
                CreateSubscriptionRequest request,
                ISubscriptionBillingService billingService,
                CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, billingService, cancellationToken);
            })
            .RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
            })
            .WithTags("SubscriptionEndpoints")
            .Produces<BillingSubscriptionDto>(StatusCodes.Status200OK)
            .Produces<BillingSubscriptionDto>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .Produces<SubscriptionPlanUnavailableResponse>(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway);
    }

    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionBillingService billingService)
    {
        return HandleAsync(request, billingService, CancellationToken.None);
    }

    private Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionBillingService billingService,
        CancellationToken cancellationToken)
    {
        var context = _httpContextAccessor.HttpContext;
        return HandleAsync(
            request,
            context?.User,
            _userManager,
            billingService,
            context?.RequestAborted ?? cancellationToken);
    }

    private static async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ClaimsPrincipal? principal,
        UserManager<ApplicationUser> userManager,
        ISubscriptionBillingService billingService,
        CancellationToken cancellationToken)
    {
        if (principal is null)
        {
            return Results.Unauthorized();
        }

        var customer = await SubscriptionEndpointUser.ResolveAsync(principal, userManager);
        if (customer is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request?.PlanHandle))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["planHandle"] = new[] { "A plan handle is required." }
            });
        }

        try
        {
            var enrollment = await billingService.SubscribeAsync(customer, request.PlanHandle, cancellationToken);
            var subscription = enrollment.Subscription;
            var response = new BillingSubscriptionDto(
                subscription.Id,
                subscription.PlanHandle,
                subscription.PlanName,
                subscription.PriceInCents,
                subscription.Currency,
                subscription.Interval,
                subscription.IntervalUnit,
                subscription.State,
                subscription.NextBillingAt,
                subscription.CreatedAt);

            return enrollment.Created
                ? Results.Created("/api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (SubscriptionPlanNotFoundException)
        {
            return Results.NotFound(new SubscriptionPlanUnavailableResponse("The requested subscription plan is not available."));
        }
    }
}

public sealed class CreateSubscriptionRequest
{
    public string? PlanHandle { get; set; }
}

public sealed record SubscriptionPlanUnavailableResponse(string Message);

internal static class SubscriptionEndpointUser
{
    public static async Task<SubscriptionCustomer?> ResolveAsync(
        ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager)
    {
        var username = principal.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrWhiteSpace(username))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(username);
        if (user is null || string.IsNullOrWhiteSpace(user.Id) || string.IsNullOrWhiteSpace(user.Email))
        {
            return null;
        }

        var localPart = user.Email.Split('@').FirstOrDefault() ?? "eshop";
        var nameParts = localPart.Split(new[] { '.', '_', '-', ' ' }, System.StringSplitOptions.RemoveEmptyEntries);
        var firstName = nameParts.FirstOrDefault() ?? "eShop";
        var lastName = nameParts.Length > 1 ? string.Join(" ", nameParts.Skip(1)) : "Customer";
        return new SubscriptionCustomer(user.Id, user.Email, firstName, lastName);
    }
}
