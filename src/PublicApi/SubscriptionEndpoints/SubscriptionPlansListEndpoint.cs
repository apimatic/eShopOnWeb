using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans offered by the billing system
/// </summary>
public class SubscriptionPlansListEndpoint : IEndpoint<IResult, MaxioBillingService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (MaxioBillingService billing, CancellationToken ct) => await HandleAsync(billing, ct))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioBillingService billing, CancellationToken ct)
    {
        var response = new ListSubscriptionPlansResponse(System.Guid.NewGuid());
        var catalog = await billing.GetPlansAsync(ct);
        response.Plans.AddRange(catalog.Plans);
        response.Truncated = catalog.Truncated;
        return Results.Ok(response);
    }
}
