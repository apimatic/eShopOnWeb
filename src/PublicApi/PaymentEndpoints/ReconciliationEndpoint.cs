using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest>
{
    private readonly PaymentService _paymentService;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public ReconciliationEndpoint(PaymentService paymentService, IHttpContextAccessor httpContextAccessor)
    {
        _paymentService = paymentService;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (string? from, string? to) => await HandleAsync(new ReconciliationRequest { From = from, To = to }))
            .Produces<ReconciliationResult>()
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.From) || string.IsNullOrWhiteSpace(request.To))
        {
            throw new PaymentOperationException(400, "DATE_RANGE_REQUIRED", "Both 'from' and 'to' ISO-8601 date-time query parameters are required.");
        }

        if (!DateTimeOffset.TryParse(request.From, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var from)
            || !DateTimeOffset.TryParse(request.To, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var to))
        {
            throw new PaymentOperationException(400, "INVALID_DATE_FORMAT", "'from' and 'to' must be ISO-8601 date-times (for example 2026-01-01T00:00:00Z).");
        }

        var result = await _paymentService.ReconcileAsync(
            from,
            to,
            PaymentEndpointHelpers.GetCancellationToken(_httpContextAccessor.HttpContext));
        return Results.Ok(result);
    }
}
