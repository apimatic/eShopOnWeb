using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public record ReconciliationRequest(string? From, string? To);

/// <summary>Operator: PayPal's own transaction record for a date range, lined up against eShop's orders.</summary>
public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, ReconciliationService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, ReconciliationService service) =>
                await HandleAsync(new ReconciliationRequest(from, to), service))
            .Produces<ReconciliationReport>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request, ReconciliationService service)
    {
        var from = Parse(request.From, "from");
        var to = Parse(request.To, "to");
        var report = await service.ReconcileAsync(from, to, default);
        return Results.Ok(report);
    }

    private static DateTimeOffset Parse(string? value, string name)
    {
        // an unescaped '+' in a query string arrives as a space
        var text = (value ?? string.Empty).Trim().Replace(' ', '+');
        if (text.Length == 0 || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            throw PaymentException.Invalid($"'{name}' must be an ISO-8601 date-time.");
        return parsed;
    }
}
