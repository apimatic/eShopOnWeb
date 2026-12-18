using System.Linq;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using CorePlan = Microsoft.eShopWeb.ApplicationCore.Billing.SubscriptionPlanDto;
using CoreSubscription = Microsoft.eShopWeb.ApplicationCore.Billing.BillingSubscriptionDto;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class GetMySubscriptionsEndpoint : IEndpoint<IResult, GetMySubscriptionsRequest, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                HttpContext httpContext,
                IMaxioBillingService service) =>
            {
                var request = new GetMySubscriptionsRequest
                {
                    Username = httpContext.User.Identity?.Name ?? string.Empty
                };
                return await HandleAsync(request, service);
            })
            .Produces<GetMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(GetMySubscriptionsRequest request, IMaxioBillingService service)
    {
        var response = new GetMySubscriptionsResponse(request.CorrelationId());
        var subscriptions = await service.GetMySubscriptionsAsync(request.Username);
        response.Subscriptions = subscriptions.Select(MapSubscription).ToList();
        return Results.Ok(response);
    }

    private static BillingSubscriptionDto MapSubscription(CoreSubscription subscription)
    {
        return new BillingSubscriptionDto
        {
            SubscriptionId = subscription.SubscriptionId,
            CustomerId = subscription.CustomerId,
            PlanHandle = subscription.PlanHandle,
            PlanName = subscription.PlanName,
            PlanDescription = subscription.PlanDescription,
            PriceInCents = subscription.PriceInCents,
            Price = subscription.Price,
            Currency = subscription.Currency,
            State = subscription.State,
            NextBillingDate = subscription.NextBillingDate,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            ActivatedAt = subscription.ActivatedAt,
            CanceledAt = subscription.CanceledAt,
            Reference = subscription.Reference
        };
    }
}

public class GetMySubscriptionsRequest : BaseRequest
{
    [JsonIgnore]
    public string Username { get; set; } = string.Empty;
}
