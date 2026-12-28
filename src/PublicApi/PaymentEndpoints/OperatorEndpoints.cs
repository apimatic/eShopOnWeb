using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.PaymentEndpoints.EndpointHelpers;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Operator actions (administrators only): fulfil (capture), cancel (void) and reconciliation.</summary>
public class OperatorEndpoints : IEndpoint
{
    private const string Admins = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;
    private const string Jwt = JwtBearerDefaults.AuthenticationScheme;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/orders/{orderId:int}/fulfil", [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (int orderId, PaymentService svc, CancellationToken ct) =>
        {
            try { return Results.Ok(await svc.FulfilAsync(orderId, ct)); }
            catch (PaymentException ex) { return Problem(ex); }
        }).WithTags("OperatorEndpoints");

        app.MapPost("api/orders/{orderId:int}/cancel", [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (int orderId, PaymentService svc, CancellationToken ct) =>
        {
            try { return Results.Ok(await svc.CancelAsync(orderId, ct)); }
            catch (PaymentException ex) { return Problem(ex); }
        }).WithTags("OperatorEndpoints");

        app.MapGet("api/reconciliation", [Authorize(Roles = Admins, AuthenticationSchemes = Jwt)] async (string? from, string? to, ReconciliationService svc, CancellationToken ct) =>
        {
            var f = ParseInstant(from);
            var t = ParseInstant(to);
            if (f is null || t is null)
                return Problem(new PaymentException(400, "invalid_range", "'from' and 'to' are required ISO-8601 date-times."));
            try { return Results.Ok(await svc.ReconcileAsync(f.Value, t.Value, ct)); }
            catch (PaymentException ex) { return Problem(ex); }
        }).WithTags("OperatorEndpoints");
    }
}
