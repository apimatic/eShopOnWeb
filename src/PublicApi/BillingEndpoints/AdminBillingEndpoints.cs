using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Staff: adds a plan with a name, monthly price and catalog brand</summary>
public class AddPlanEndpoint : IEndpoint<IResult, AddPlanRequestBody, BillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (AddPlanRequestBody body, BillingService billing, CancellationToken ct) =>
                await HandleAsync(body, billing, ct))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(AddPlanRequestBody request, BillingService billing) => HandleAsync(request, billing, default);

    public async Task<IResult> HandleAsync(AddPlanRequestBody request, BillingService billing, CancellationToken ct)
    {
        var plan = await billing.AddPlanAsync(request ?? new AddPlanRequestBody(null, null, null, null), ct);
        return Results.Created($"api/plans/{plan.Id}", plan);
    }
}

public record CurrencyPriceCall(int PlanId, CurrencyPriceRequestBody Body);

/// <summary>Staff: prices a plan in another currency</summary>
public class AddCurrencyPriceEndpoint : IEndpoint<IResult, CurrencyPriceCall, BillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CurrencyPriceRequestBody body, BillingService billing, CancellationToken ct) =>
                await HandleAsync(new CurrencyPriceCall(planId, body), billing, ct))
            .Produces<CurrencyPriceDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(CurrencyPriceCall request, BillingService billing) => HandleAsync(request, billing, default);

    public async Task<IResult> HandleAsync(CurrencyPriceCall request, BillingService billing, CancellationToken ct)
        => Results.Ok(await billing.AddCurrencyPriceAsync(request.PlanId, request.Body ?? new CurrencyPriceRequestBody(null, null), ct));
}

public record NextBillingCall(int SubscriptionId, string? Date);

/// <summary>Staff: sets the date a subscriber is next billed</summary>
public class SetNextBillingDateEndpoint : IEndpoint<IResult, NextBillingCall, BillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequestBody body, BillingService billing, CancellationToken ct) =>
                await HandleAsync(new NextBillingCall(subscriptionId, body?.Date), billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }

    public Task<IResult> HandleAsync(NextBillingCall request, BillingService billing) => HandleAsync(request, billing, default);

    public async Task<IResult> HandleAsync(NextBillingCall request, BillingService billing, CancellationToken ct)
        => Results.Ok(await billing.SetNextBillingDateAsync(request.SubscriptionId, request.Date, ct));
}
