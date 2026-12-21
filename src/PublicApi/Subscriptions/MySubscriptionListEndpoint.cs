using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Lists the subscriptions attached to the JWT-authenticated shopper's billing customer.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, MySubscriptionListRequest>
{
    private readonly ISubscriptionBillingService _billing;

    public MySubscriptionListEndpoint(ISubscriptionBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new MySubscriptionListRequest(cancellationToken)
                {
                    User = context.User
                });
            })
            .Produces<MySubscriptionListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MySubscriptionListRequest request)
    {
        var response = new MySubscriptionListResponse(request.CorrelationId());
        try
        {
            var identity = SubscriptionIdentity.FromPrincipal(request.User);
            var subscriptions = await _billing.GetSubscriptionsAsync(identity.Reference, request.CancellationToken);
            response.Subscriptions.AddRange(subscriptions.Select(s => new SubscriptionDto
            {
                SubscriptionId = s.SubscriptionId,
                Reference = s.Reference,
                State = s.State,
                PlanHandle = s.PlanHandle,
                PlanName = s.PlanName,
                PriceInCents = s.PriceInCents,
                Price = s.PriceInCents.HasValue ? s.PriceInCents.Value / 100m : null,
                PricePointId = s.PricePointId,
                NextBillingDate = s.NextBillingDate,
                CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
                PaymentCollectionMethod = s.PaymentCollectionMethod,
                IsExisting = s.IsExisting
            }));
            return Results.Ok(response);
        }
        catch (Exception ex)
        {
            return SubscriptionErrorResult.From(ex);
        }
    }
}

public class MySubscriptionListRequest : BaseRequest
{
    public System.Security.Claims.ClaimsPrincipal User { get; set; } = new();
    public CancellationToken CancellationToken { get; }

    public MySubscriptionListRequest(CancellationToken cancellationToken = default)
    {
        CancellationToken = cancellationToken;
    }
}
