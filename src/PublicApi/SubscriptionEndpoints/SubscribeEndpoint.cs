using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to an available Maxio plan.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionBillingService>
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscribeEndpoint(
        UserManager<ApplicationUser> userManager,
        IHttpContextAccessor httpContextAccessor)
    {
        _userManager = userManager;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ISubscriptionBillingService billingService) =>
            {
                return await HandleAsync(request, billingService);
            })
            .Produces<SubscribeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        SubscribeRequest request,
        ISubscriptionBillingService billingService)
    {
        var user = await BillingEndpointIdentity.ResolveAsync(
            _httpContextAccessor.HttpContext?.User,
            _userManager);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var result = await billingService.SubscribeAsync(
            user,
            request.PlanHandle,
            _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None);
        var response = new SubscribeResponse(request.CorrelationId())
        {
            Status = StatusText(result.Status),
            SubscriptionId = result.SubscriptionId,
            Reference = result.Reference,
            PlanHandle = result.PlanHandle,
            PlanName = result.PlanName,
            PriceInCents = result.PriceInCents,
            State = result.State,
            NextBillingDate = result.NextBillingDate,
            NextAssessmentAt = result.NextAssessmentAt,
            Message = result.Message
        };

        return result.Status switch
        {
            SubscriptionEnrollmentStatus.Created => Results.Created("api/my-subscriptions", response),
            SubscriptionEnrollmentStatus.Existing => Results.Ok(response),
            SubscriptionEnrollmentStatus.Pending => Results.Accepted("api/my-subscriptions", response),
            SubscriptionEnrollmentStatus.InFlight => Results.Conflict(response),
            _ => Results.Ok(response)
        };
    }

    private static string StatusText(SubscriptionEnrollmentStatus status) => status switch
    {
        SubscriptionEnrollmentStatus.Created => "created",
        SubscriptionEnrollmentStatus.Existing => "existing",
        SubscriptionEnrollmentStatus.Pending => "pending",
        SubscriptionEnrollmentStatus.InFlight => "in_progress",
        _ => "unknown"
    };
}
