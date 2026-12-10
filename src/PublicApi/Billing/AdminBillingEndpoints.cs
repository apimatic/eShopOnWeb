using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Staff: adds a plan with its name, monthly price and catalog brand.</summary>
public class CreatePlanEndpoint : IEndpoint<IResult, Call<CreatePlanRequest>, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Caller.SCHEME)] async (CreatePlanRequest request, CancellationToken ct, MaxioBillingService billing) =>
                await HandleAsync(new Call<CreatePlanRequest>(string.Empty, request, ct), billing))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("BillingAdminEndpoints");
    }

    public async Task<IResult> HandleAsync(Call<CreatePlanRequest> call, MaxioBillingService billing)
    {
        var plan = await billing.CreatePlanAsync(call.Input, call.Ct);
        return Results.Created($"api/plans#{plan.Handle}", plan);
    }
}

public sealed record CurrencyPriceCall(int PlanId, CurrencyPriceRequest Body);

/// <summary>Staff: prices a plan in another currency.</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint<IResult, Call<CurrencyPriceCall>, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Caller.SCHEME)] async (int planId, CurrencyPriceRequest request, CancellationToken ct, MaxioBillingService billing) =>
                await HandleAsync(new Call<CurrencyPriceCall>(string.Empty, new CurrencyPriceCall(planId, request), ct), billing))
            .Produces<CurrencyPriceDto>(StatusCodes.Status201Created)
            .WithTags("BillingAdminEndpoints");
    }

    public async Task<IResult> HandleAsync(Call<CurrencyPriceCall> call, MaxioBillingService billing)
    {
        var price = await billing.AddCurrencyPriceAsync(call.Input.PlanId, call.Input.Body, call.Ct);
        return Results.Created($"api/admin/plans/{price.PlanId}/currency-prices/{price.Currency}", price);
    }
}

public sealed record NextBillingCall(int SubscriptionId, string? Date);

/// <summary>Staff: sets the date a subscriber is next billed.</summary>
public class SetNextBillingDateEndpoint : IEndpoint<IResult, Call<NextBillingCall>, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Caller.SCHEME)] async (int subscriptionId, NextBillingDateRequest request, CancellationToken ct, MaxioBillingService billing) =>
                await HandleAsync(new Call<NextBillingCall>(string.Empty, new NextBillingCall(subscriptionId, request.Date), ct), billing))
            .Produces<NextBillingDateResponse>()
            .WithTags("BillingAdminEndpoints");
    }

    public async Task<IResult> HandleAsync(Call<NextBillingCall> call, MaxioBillingService billing) =>
        Results.Ok(await billing.SetNextBillingDateAsync(call.Input.SubscriptionId, call.Input.Date, call.Ct));
}
