using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

public class ReconciliationRequest : BaseRequest
{
    public ReconciliationRequest(string? from, string? to, CancellationToken cancellationToken)
    {
        From = from;
        To = to;
        CancellationToken = cancellationToken;
    }

    public string? From { get; }
    public string? To { get; }
    public CancellationToken CancellationToken { get; }
}

/// <summary>
/// Operator report: PayPal's transaction records for [from, to] (every window, every page) lined up against
/// eShop's payments. <c>unknownToEShop</c> = PayPal has it, eShop does not; <c>missingFromPayPal</c> = the reverse.
/// </summary>
public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, ReconciliationService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, ReconciliationService service, CancellationToken ct) =>
            {
                return await HandleAsync(new ReconciliationRequest(from, to, ct), service);
            })
            .Produces<ReconciliationReport>()
            .WithTags("ReconciliationEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request, ReconciliationService service)
    {
        var from = ParseIso(request.From, "from");
        var to = ParseIso(request.To, "to");
        var report = await service.RunAsync(from, to, request.CancellationToken);
        return Results.Ok(report);
    }

    private static DateTimeOffset ParseIso(string? value, string name)
    {
        // An unencoded '+' offset arrives as a space in a query string.
        if (value is not null && value.Contains('T')) value = value.Trim().Replace(' ', '+');
        if (string.IsNullOrWhiteSpace(value)
            || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            throw new PaymentValidationException($"'{name}' must be an ISO-8601 date-time, e.g. 2026-12-01T00:00:00Z.");
        }
        return parsed;
    }
}
