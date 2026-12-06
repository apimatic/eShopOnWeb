using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, int? BrandId, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);

/// <summary>Staff add a plan</summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, MaxioBilling billing, CancellationToken ct) => await HandleAsync(request, billing, ct))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePlanRequest request, MaxioBilling billing, CancellationToken ct)
    {
        var plan = await billing.CreatePlan(request.Name, request.MonthlyPrice, request.BrandId, request.Brand, ct);
        return Results.Created($"api/admin/plans/{plan.Id}", plan);
    }
}

/// <summary>Staff price a plan in another currency</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequest request, MaxioBilling billing, CancellationToken ct) => await HandleAsync(planId, request, billing, ct))
            .Produces<CurrencyPriceDto>(StatusCodes.Status201Created)
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(int planId, CurrencyPriceRequest request, MaxioBilling billing, CancellationToken ct)
    {
        var (price, created) = await billing.SetCurrencyPrice(planId, request.Currency, request.Price, ct);
        return created ? Results.Created($"api/admin/plans/{planId}/currency-prices", price) : Results.Ok(price);
    }
}

/// <summary>Staff set the date a subscriber is next billed</summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequest request, MaxioBilling billing, CancellationToken ct) => await HandleAsync(subscriptionId, request, billing, ct))
            .Produces<NextBillingDto>()
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, NextBillingDateRequest request, MaxioBilling billing, CancellationToken ct) =>
        Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Date, ct));
}
