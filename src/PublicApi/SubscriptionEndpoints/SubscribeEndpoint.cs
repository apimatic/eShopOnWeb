using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. The operation is idempotent:
/// repeated submissions return the existing subscription instead of creating a duplicate.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, IMaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ICurrentUserService _currentUser;

    public SubscribeEndpoint(IHttpContextAccessor httpContextAccessor, ICurrentUserService currentUser)
    {
        _httpContextAccessor = httpContextAccessor;
        _currentUser = currentUser;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest? request, string? planHandle, IMaxioBillingService billingService) =>
            {
                var effectiveRequest = request ?? new SubscribeRequest();
                effectiveRequest.PlanHandle = FirstNonEmpty(
                    effectiveRequest.PlanHandle,
                    effectiveRequest.ProductHandle,
                    effectiveRequest.Handle,
                    planHandle);

                return await HandleAsync(effectiveRequest, billingService);
            })
            .Accepts<SubscribeRequest>("application/json")
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, IMaxioBillingService billingService)
    {
        var user = await _currentUser.GetCurrentUserAsync();
        if (user == null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.BadRequest(new { error = "The authenticated user does not have an email address." });
        }

        var cancellationToken = _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
        var customer = new BillingCustomerInfo(
            user.Id,
            user.Email,
            FirstName(user),
            "Customer");

        try
        {
            var result = await billingService.SubscribeAsync(customer, request.PlanHandle, cancellationToken);
            var response = new SubscribeResponse(request.CorrelationId())
            {
                AlreadySubscribed = result.AlreadySubscribed,
                Message = result.AlreadySubscribed
                    ? "You are already subscribed to this plan."
                    : "Subscription created successfully.",
                Subscription = SubscriptionDto.FromSubscription(result.Subscription)
            };

            return result.AlreadySubscribed
                ? Results.Ok(response)
                : Results.Created("/api/my-subscriptions", response);
        }
        catch (MaxioPlanNotFoundException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (MaxioPlanRequiresPaymentMethodException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static string FirstName(CurrentUserInfo user)
    {
        var source = string.IsNullOrWhiteSpace(user.Email) ? user.UserName : user.Email;
        var atIndex = source.IndexOf('@');
        var localPart = atIndex > 0 ? source.Substring(0, atIndex) : source;
        return string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart;
    }
}

public class SubscribeRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan to subscribe to. When omitted, the plan marked as the
    /// default by GET /api/subscription-plans is used.
    /// </summary>
    public string? PlanHandle { get; set; }

    /// <summary>Alias for <see cref="PlanHandle"/>.</summary>
    public string? ProductHandle { get; set; }

    /// <summary>Alias for <see cref="PlanHandle"/>.</summary>
    public string? Handle { get; set; }
}

public class SubscribeResponse : BaseResponse
{
    public SubscribeResponse()
    {
    }

    public SubscribeResponse(Guid correlationId) : base(correlationId)
    {
    }

    public bool AlreadySubscribed { get; set; }
    public string Message { get; set; } = string.Empty;
    public SubscriptionDto Subscription { get; set; } = new SubscriptionDto();
}