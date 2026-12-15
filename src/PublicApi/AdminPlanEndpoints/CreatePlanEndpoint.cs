using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminPlanEndpoints;

/// <summary>
/// Staff add a plan with its name, monthly price and brand.
/// </summary>
public class CreatePlanEndpoint : IEndpoint<IResult, CreatePlanRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, MaxioBillingService billing) =>
            {
                return await HandleAsync(request, billing);
            })
            .Produces<CreatePlanResponse>()
            .WithTags("AdminPlanEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePlanRequest request, MaxioBillingService billing)
    {
        var priceInCents = request.MonthlyPrice.HasValue
            ? (long)decimal.Round(request.MonthlyPrice.Value * 100m, 0, MidpointRounding.AwayFromZero)
            : request.MonthlyPriceInCents;

        var plan = await billing.CreatePlanAsync(
            request.Name, priceInCents, request.BrandId, billing.RequestAborted);
        var response = new CreatePlanResponse(request.CorrelationId())
        {
            Plan = plan
        };
        return Results.Created($"api/plans/{plan.Id}", response);
    }
}

public class CreatePlanRequest : BaseRequest
{
    public string Name { get; set; }
    public long MonthlyPriceInCents { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public int BrandId { get; set; }
}

public class CreatePlanResponse : BaseResponse
{
    public CreatePlanResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreatePlanResponse()
    {
    }

    public PlanDto Plan { get; set; }
}
