using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans on offer
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionBilling, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionBilling billing, CancellationToken ct) => await HandleAsync(billing, ct))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionBilling billing, CancellationToken ct)
    {
        var response = new ListSubscriptionPlansResponse(System.Guid.NewGuid());
        try
        {
            var catalog = await billing.ListPlansAsync(ct);
            response.Plans.AddRange(catalog.Plans);
            response.Truncated = catalog.Truncated;
            return Results.Ok(response);
        }
        catch (BillingException ex)
        {
            return SubscriptionEndpointSupport.Failure(ex, response.CorrelationId());
        }
    }
}
