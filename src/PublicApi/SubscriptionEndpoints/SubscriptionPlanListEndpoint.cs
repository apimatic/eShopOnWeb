using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanListEndpoint : IEndpoint<IResult, SubscriptionPlanListRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ISubscriptionBillingService billingService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new SubscriptionPlanListRequest(), billingService, cancellationToken);
            })
            .Produces<SubscriptionPlanListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionPlanListRequest request, ISubscriptionBillingService billingService)
    {
        return HandleAsync(request, billingService, CancellationToken.None);
    }

    private async Task<IResult> HandleAsync(SubscriptionPlanListRequest request, ISubscriptionBillingService billingService, CancellationToken cancellationToken)
    {
        try
        {
            var plans = await billingService.GetAvailablePlansAsync(cancellationToken);
            var response = new SubscriptionPlanListResponse(request.CorrelationId());
            response.Plans.AddRange(plans.Select(plan => new SubscriptionPlanDto
            {
                Id = plan.Id,
                Handle = plan.Handle,
                Name = plan.Name,
                Description = plan.Description,
                PriceInCents = plan.PriceInCents,
                Price = plan.Price,
                Interval = plan.Interval,
                IntervalUnit = plan.IntervalUnit,
                DefaultPricePointId = plan.DefaultPricePointId,
                DefaultPricePointHandle = plan.DefaultPricePointHandle,
                RequireCreditCard = plan.RequireCreditCard,
                Taxable = plan.Taxable,
                ProductFamilyHandle = plan.ProductFamilyHandle,
                ProductFamilyName = plan.ProductFamilyName
            }));
            return Results.Ok(response);
        }
        catch (SubscriptionBillingException exception)
        {
            return Results.Json(new { error = exception.Message, code = exception.Code }, statusCode: exception.StatusCode);
        }
        catch (MaxioApiException exception)
        {
            return Results.Json(new { error = exception.Message, code = "maxio_error" }, statusCode: 502);
        }
    }
}




