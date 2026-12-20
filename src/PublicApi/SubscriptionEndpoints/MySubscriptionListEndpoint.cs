using System;
using System.Security.Claims;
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
/// Lists the current user's subscriptions as reported by Maxio.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, MaxioBillingService>
{
    private readonly IHttpContextAccessor _accessor;

    public MySubscriptionListEndpoint(IHttpContextAccessor accessor)
    {
        _accessor = accessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioBillingService billing) => await HandleAsync(billing))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(new SwaggerOperationAttribute
            {
                Summary = "Lists the current user's subscriptions",
                Description = "Reads subscriptions from Maxio using the identity in the bearer token.",
                OperationId = "subscriptions.listMine"
            });
    }

    public async Task<IResult> HandleAsync(MaxioBillingService billing)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            _accessor.HttpContext?.RequestAborted ?? CancellationToken.None);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        var cancellationToken = timeout.Token;

        var response = new ListMySubscriptionsResponse();
        var user = _accessor.HttpContext?.User ?? new ClaimsPrincipal();
        var userKey = user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userKey))
        {
            return Results.Unauthorized();
        }

        var subscriptions = await billing.ListMySubscriptionsAsync(userKey, cancellationToken);
        response.Subscriptions.AddRange(subscriptions);
        return Results.Ok(response);
    }
}
