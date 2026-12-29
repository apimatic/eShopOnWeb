using System;
using System.Globalization;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

/// <summary>Operator: PayPal's own transactions for a date range lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (string? from, string? to, ReconciliationService service, CancellationToken ct) =>
                Results.Ok(await service.RunAsync(Parse(from, "from"), Parse(to, "to"), ct)))
            .Produces<ReconciliationReport>()
            .WithTags("ReconciliationEndpoints");
    }

    private static DateTimeOffset Parse(string? value, string name)
    {
        // an unescaped '+' in a query string arrives as a space
        var text = value?.Trim().Replace(' ', '+');
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            throw new PaymentException(400, $"'{name}' must be an ISO-8601 date-time.");
        return parsed;
    }
}
