using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest>
{
    private readonly PaymentService _payments;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public ReconciliationEndpoint(PaymentService payments, IHttpContextAccessor httpContextAccessor)
    {
        _payments = payments;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (string? from, string? to) =>
            {
                return await HandleAsync(new ReconciliationRequest { From = from, To = to });
            })
            .Produces<ReconciliationReport>()
            .WithTags("Reconciliation");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.From) || string.IsNullOrWhiteSpace(request.To))
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "Both 'from' and 'to' ISO-8601 date-time query parameters are required.");
        }

        if (!DateTimeOffset.TryParse(request.From, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var from) ||
            !DateTimeOffset.TryParse(request.To, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var to))
        {
            throw new PaymentOperationException(400, "INVALID_DATE_RANGE", "'from' and 'to' must be ISO-8601 date-times.");
        }

        var report = await _payments.GetReconciliationAsync(
            from,
            to,
            _httpContextAccessor.HttpContext?.RequestAborted ?? default);

        return Results.Ok(report);
    }
}
