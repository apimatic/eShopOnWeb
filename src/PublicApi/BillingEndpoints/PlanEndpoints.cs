using System;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Lists the plans a shopper can subscribe to
/// </summary>
public class ListPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = BillingEndpointSupport.SCHEME)] (BillingService billing, CancellationToken ct) =>
                BillingEndpointSupport.RunAsync(billing.ListPlansAsync, ct))
            .Produces<ListPlansResponse>()
            .WithTags("BillingEndpoints");
    }
}

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    /// <summary>Alias of MonthlyPrice.</summary>
    public decimal? Price { get; set; }
    /// <summary>The brand's name, or its id.</summary>
    public JsonElement? Brand { get; set; }
    /// <summary>Alias of Brand.</summary>
    public JsonElement? BrandId { get; set; }
}

/// <summary>
/// Staff add a plan
/// </summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingEndpointSupport.SCHEME)]
            async (CreatePlanRequest request, AdminBillingService admin, CancellationToken ct) =>
            {
                if (request.MonthlyPrice is decimal a && request.Price is decimal b && a != b)
                    return BillingEndpointSupport.Refuse(400, "monthlyPrice and price disagree.");
                if (request.Brand is JsonElement x && request.BrandId is JsonElement y && x.ToString() != y.ToString())
                    return BillingEndpointSupport.Refuse(400, "brand and brandId disagree.");
                var brand = request.Brand ?? request.BrandId;
                return await BillingEndpointSupport.RunAsync(
                    token => admin.CreatePlanAsync(request.Name, request.MonthlyPrice ?? request.Price, brand, token), ct, 201);
            })
            .Produces<PlanDto>(201)
            .WithTags("AdminBillingEndpoints");
    }
}

public class SetCurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

/// <summary>
/// Staff price a plan in another currency
/// </summary>
public class SetCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingEndpointSupport.SCHEME)]
            (string planId, SetCurrencyPriceRequest request, AdminBillingService admin, CancellationToken ct) =>
                !int.TryParse(planId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
                    ? Task.FromResult(BillingEndpointSupport.Refuse(404, "Plan not found."))
                    : BillingEndpointSupport.RunAsync(token => admin.SetCurrencyPriceAsync(id, request.Currency, request.Price, token), ct, 201))
            .Produces<CurrencyPriceDto>(201)
            .WithTags("AdminBillingEndpoints");
    }
}

public class SetNextBillingDateRequest
{
    public string? Date { get; set; }
}

/// <summary>
/// Staff set the date a subscriber is next billed
/// </summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = BillingEndpointSupport.SCHEME)]
            (string subscriptionId, SetNextBillingDateRequest request, AdminBillingService admin, CancellationToken ct) =>
            {
                if (!int.TryParse(subscriptionId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                    return Task.FromResult(BillingEndpointSupport.Refuse(404, "Subscription not found."));
                if (!BillingDates.TryParse(request.Date, out var date))
                    return Task.FromResult(BillingEndpointSupport.Refuse(400, "date must be YYYY-MM-DD."));
                return BillingEndpointSupport.RunAsync(token => admin.SetNextBillingDateAsync(id, date, token), ct);
            })
            .Produces<NextBillingDateDto>()
            .WithTags("AdminBillingEndpoints");
    }
}

public static class BillingDates
{
    /// <summary>YYYY-MM-DD; a full ISO timestamp is accepted for the admin date and its date part used.</summary>
    public static bool TryParse(string? value, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value.Trim();
        if (text.Length > 10 && text[10] is not ('T' or ' ')) return false;
        return DateOnly.TryParseExact(text.Length > 10 ? text[..10] : text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }
}
