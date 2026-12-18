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

public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                HttpContext httpContext,
                SubscribeRequest request,
                IMaxioBillingService service) =>
            {
                request.Username = httpContext.User.Identity?.Name ?? string.Empty;
                return await HandleAsync(request, service);
            })
            .Produces<SubscribeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, IMaxioBillingService service)
    {
        var response = new SubscribeResponse(request.CorrelationId());
        var result = await service.SubscribeAsync(
            request.Username,
            new SubscribeCommand
            {
                ProductHandle = request.ProductHandle ?? request.ProductHandleSnake,
                PlanHandle = request.PlanHandle ?? request.PlanHandleSnake,
                PricePointHandle = request.PricePointHandle
            });

        response.Subscription = MapSubscription(result.Subscription);
        response.AlreadySubscribed = result.AlreadySubscribed;

        return result.AlreadySubscribed
            ? Results.Ok(response)
            : Results.Created($"api/subscriptions/{response.Subscription.SubscriptionId}", response);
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

public class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; set; }
    public string? PlanHandle { get; set; }
    public string? PricePointHandle { get; set; }

    [JsonPropertyName("product_handle")]
    public string? ProductHandleSnake { get; set; }

    [JsonPropertyName("plan_handle")]
    public string? PlanHandleSnake { get; set; }

    [JsonIgnore]
    public string Username { get; set; } = string.Empty;
}
