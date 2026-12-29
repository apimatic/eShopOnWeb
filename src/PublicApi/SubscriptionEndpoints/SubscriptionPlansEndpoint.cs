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
/// Lists the subscription plans on offer
/// </summary>
public class SubscriptionPlansEndpoint : IEndpoint<IResult, BaseRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) =>
            {
                return await HandleAsync(new PlansRequest(), service, ct);
            })
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(BaseRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, CancellationToken.None);

    public async Task<IResult> HandleAsync(BaseRequest request, ISubscriptionService service, CancellationToken ct)
    {
        try
        {
            var catalog = await service.GetPlansAsync(ct);
            var response = new SubscriptionPlansResponse(request.CorrelationId())
            {
                IsComplete = catalog.IsComplete,
            };
            response.Plans.AddRange(catalog.Plans);
            return Results.Ok(response);
        }
        catch (BillingException ex)
        {
            return SubscriptionEndpointSupport.ToResult(ex);
        }
    }

    private sealed class PlansRequest : BaseRequest { }
}
