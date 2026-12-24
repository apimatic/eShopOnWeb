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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans available in the configured Maxio product family.
/// </summary>
public class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionPlansRequest, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (IMaxioBillingService billingService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new SubscriptionPlansRequest(), billingService, cancellationToken);
            })
            .Produces<SubscriptionPlansResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionPlansRequest request, IMaxioBillingService billingService) =>
        HandleAsync(request, billingService, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        SubscriptionPlansRequest request,
        IMaxioBillingService billingService,
        CancellationToken cancellationToken)
    {
        var response = new SubscriptionPlansResponse(request.CorrelationId());
        var plans = await billingService.ListPlansAsync(cancellationToken);
        response.Plans.AddRange(plans.Select(SubscriptionDtoMapper.ToDto));

        return Results.Ok(response);
    }
}