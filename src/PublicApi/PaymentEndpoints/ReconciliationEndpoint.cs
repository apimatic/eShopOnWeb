using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.PaymentEndpoints.PaymentEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ReconciliationRequest : BaseRequest { public DateTimeOffset From { get; init; } public DateTimeOffset To { get; init; } }

/// <summary>Operator: PayPal's transaction record for a date range, lined up against eShop orders (whole range, every page).</summary>
public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = Jwt)] async (string? from, string? to, PaymentService svc, CancellationToken ct) =>
                await Run(async () =>
                {
                    if (!TryParse(from, out var f) || !TryParse(to, out var t))
                        throw new PaymentApiException(400, "'from' and 'to' are required ISO-8601 date-times, e.g. 2026-01-01T00:00:00Z.");
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    budget.CancelAfter(TimeSpan.FromMinutes(3));
                    return Results.Ok(await svc.ReconcileAsync(f, t, budget.Token));
                }))
            .Produces<ReconciliationReport>()
            .WithTags("PaymentEndpoints");
    }

    // A date-time without an offset is read as UTC.
    private static bool TryParse(string? s, out DateTimeOffset v) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out v);

    public async Task<IResult> HandleAsync(ReconciliationRequest request, PaymentService svc) =>
        Results.Ok(await svc.ReconcileAsync(request.From, request.To, CancellationToken.None));
}
