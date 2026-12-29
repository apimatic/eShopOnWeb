using System;
using System.Globalization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Operator: PayPal's transaction record for a range, lined up against eShop's payments.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (string? from, string? to, HttpContext http, ReconciliationService reconciliation) =>
                PaymentApi.RunAsync(http, false, async ct =>
                {
                    if (!TryParse(from, out var f) || !TryParse(to, out var t))
                        throw PaymentException.Invalid("'from' and 'to' are required ISO-8601 date-times.");
                    return Results.Ok(await reconciliation.ReportAsync(f, t, ct));
                }, ReportBudget))
            .WithTags("PaymentEndpoints");
    }

    // A report may walk many 30-day windows and pages, so it gets a longer budget than a payment call.
    private static readonly TimeSpan ReportBudget = TimeSpan.FromMinutes(10);

    private static bool TryParse(string? s, out DateTimeOffset value) =>
        DateTimeOffset.TryParse(s?.Replace(' ', '+'), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value);
}
