using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ClaimsPrincipal>
{
    private readonly ISubscriptionBillingService _subscriptionBillingService;
    private readonly UserManager<ApplicationUser> _userManager;

    public CreateSubscriptionEndpoint(
        ISubscriptionBillingService subscriptionBillingService,
        UserManager<ApplicationUser> userManager)
    {
        _subscriptionBillingService = subscriptionBillingService;
        _userManager = userManager;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user) =>
            {
                return await HandleAsync(request, user);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ClaimsPrincipal principal)
    {
        var user = await CurrentUserResolver.ResolveAsync(principal, _userManager);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var productHandle = request.ResolveProductHandle();
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            return Results.BadRequest(new ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "A subscription plan handle is required (productHandle or planHandle)."
            });
        }

        try
        {
            var subscription = await _subscriptionBillingService.SubscribeAsync(
                user.Id,
                user.UserName ?? string.Empty,
                user.Email ?? user.UserName ?? string.Empty,
                productHandle,
                CancellationToken.None);

            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = SubscriptionDtoMapper.ToDto(subscription)
            };

            return Results.Created($"api/subscriptions/{subscription.SubscriptionId}", response);
        }
        catch (SubscriptionPlanNotFoundException ex)
        {
            return Results.NotFound(new ErrorDetails
            {
                StatusCode = StatusCodes.Status404NotFound,
                Message = ex.Message
            });
        }
        catch (SubscriptionValidationException ex)
        {
            return Results.BadRequest(new ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = ex.Message
            });
        }
    }
}

public class CreateSubscriptionRequest : BaseRequest
{
    public string? ProductHandle { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("product_handle")]
    public string? ProductHandleSnakeCase { get; set; }

    public string? PlanHandle { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("plan_handle")]
    public string? PlanHandleSnakeCase { get; set; }

    public string? Plan { get; set; }

    public string? Product { get; set; }

    public string? Handle { get; set; }

    public string? ResolveProductHandle()
    {
        var candidates = new[]
        {
            ProductHandle,
            ProductHandleSnakeCase,
            PlanHandle,
            PlanHandleSnakeCase,
            Plan,
            Product,
            Handle
        };

        return candidates.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();
    }
}

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse()
    {
    }

    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();

    public int Id => Subscription.Id;
    public int SubscriptionId => Subscription.SubscriptionId;
    public int CustomerId => Subscription.CustomerId;
    public string Reference => Subscription.Reference;
    public string State => Subscription.State;
    public string ProductHandle => Subscription.ProductHandle;
    public string PlanHandle => Subscription.PlanHandle;
    public string ProductName => Subscription.ProductName;
    public string PlanName => Subscription.PlanName;
    public long PriceInCents => Subscription.PriceInCents;
    public decimal Price => Subscription.Price;
    public string Currency => Subscription.Currency;
    public DateTimeOffset? NextBillingDate => Subscription.NextBillingDate;
    public DateTimeOffset? NextBillingAt => Subscription.NextBillingAt;
}
