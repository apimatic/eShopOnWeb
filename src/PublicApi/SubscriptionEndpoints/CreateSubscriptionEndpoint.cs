using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.eShopWeb.PublicApi.Billing.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the caller to a plan. Idempotent: a repeated request answers with the live subscription
/// the caller already holds on that plan (200) instead of creating another (201).
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, HttpContext>
{
    private readonly ISubscriptionBillingService _billing;
    private readonly IOptions<MaxioSettings> _settings;

    public CreateSubscriptionEndpoint(ISubscriptionBillingService billing, IOptions<MaxioSettings> settings)
    {
        _billing = billing;
        _settings = settings;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest? request, HttpContext httpContext) =>
            {
                return await HandleAsync(request ?? new CreateSubscriptionRequest(), httpContext);
            })
            .Accepts<CreateSubscriptionRequest>(isOptional: true, "application/json")
            .Produces<SubscriptionChangeResponse>(StatusCodes.Status201Created)
            .Produces<SubscriptionChangeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, HttpContext httpContext)
    {
        var response = new SubscriptionChangeResponse(request.CorrelationId());

        var customer = await httpContext.RequestServices.GetRequiredService<BillingCustomerResolver>().ResolveAsync(httpContext.User);
        if (customer is null)
        {
            return Results.Unauthorized();
        }

        var planHandle = string.IsNullOrWhiteSpace(request.PlanHandle) ? _settings.Value.DefaultPlanHandle : request.PlanHandle;
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingFailureKind.InvalidRequest, "planHandle is required.");
        }

        var change = await _billing.SubscribeAsync(customer, planHandle, httpContext.RequestAborted);

        response.Subscription = SubscriptionDto.From(change.Subscription);
        response.Changed = change.Changed;
        return change.Changed
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }
}
