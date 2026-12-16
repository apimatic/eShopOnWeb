using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, PaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public ReconciliationEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, PaymentService paymentService) =>
            {
                var request = new ReconciliationRequest
                {
                    From = httpContext.Request.Query["from"].ToString(),
                    To = httpContext.Request.Query["to"].ToString()
                };
                return await HandleAsync(request, paymentService);
            })
            .Produces<ReconciliationResponse>()
            .WithTags("Reconciliation");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request, PaymentService paymentService)
    {
        if (string.IsNullOrWhiteSpace(request.From) || string.IsNullOrWhiteSpace(request.To))
        {
            throw new PaymentOperationException(400, "VALIDATION_ERROR", "Both 'from' and 'to' ISO-8601 date-time query parameters are required.");
        }

        if (!DateTimeOffset.TryParse(
                request.From,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var from))
        {
            throw new PaymentOperationException(400, "VALIDATION_ERROR", "'from' must be a valid ISO-8601 date-time.");
        }

        if (!DateTimeOffset.TryParse(
                request.To,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var to))
        {
            throw new PaymentOperationException(400, "VALIDATION_ERROR", "'to' must be a valid ISO-8601 date-time.");
        }

        if (to <= from)
        {
            throw new PaymentOperationException(400, "VALIDATION_ERROR", "'to' must be after 'from'.");
        }

        var cancellationToken = _httpContextAccessor.HttpContext?.RequestAborted ?? default;
        var response = await paymentService.GetReconciliationAsync(from, to, cancellationToken);
        return Results.Ok(response);
    }
}

