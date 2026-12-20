using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans offered by the configured Maxio product family.
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, MaxioBillingService>
{
    // The accessor is a singleton; scoped billing services are resolved per
    // request as route parameters, never captured by the endpoint instance.
    private readonly IHttpContextAccessor _accessor;

    public SubscriptionPlanListEndpoint(IHttpContextAccessor accessor)
    {
        _accessor = accessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioBillingService billing) => await HandleAsync(billing))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Lists available subscription plans",
                Description = "Reads the plans from the configured Maxio product family.",
                OperationId = "subscriptions.listPlans"
            });
    }

    public async Task<IResult> HandleAsync(MaxioBillingService billing)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            _accessor.HttpContext?.RequestAborted ?? CancellationToken.None);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        var cancellationToken = timeout.Token;

        var response = new ListSubscriptionPlansResponse();
        var plans = await billing.ListPlansAsync(cancellationToken);
        response.Plans.AddRange(plans.Plans);
        response.IsPartial = plans.IsPartial;
        return Results.Ok(response);
    }
}
