using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderPaymentEndpoints;

public class ReconciliationEndpoint : IEndpoint<IResult, string, string, HttpContext>
{
    private readonly IPaymentService _paymentService;

    public ReconciliationEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (string? from, string? to, HttpContext httpContext) =>
                await HandleAsync(from ?? string.Empty, to ?? string.Empty, httpContext))
            .Produces<ReconciliationReport>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(string from, string to, HttpContext httpContext)
    {
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
        {
            throw new PaymentOperationException("Query parameters 'from' and 'to' are required ISO-8601 date-times.", 400, "INVALID_DATE_RANGE");
        }

        if (!DateTimeOffset.TryParse(from, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var fromDate) ||
            !DateTimeOffset.TryParse(to, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var toDate))
        {
            throw new PaymentOperationException("Query parameters 'from' and 'to' must be ISO-8601 date-times.", 400, "INVALID_DATE_RANGE");
        }

        if (toDate <= fromDate)
        {
            throw new PaymentOperationException("The 'to' date-time must be after the 'from' date-time.", 400, "INVALID_DATE_RANGE");
        }

        var report = await _paymentService.ReconcileAsync(fromDate, toDate, httpContext.RequestAborted);
        return Results.Ok(report);
    }
}
