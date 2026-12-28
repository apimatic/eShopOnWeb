using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.OrderEndpoints;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public record SaveCardBody(CardInput? Card, string? IdempotencyKey);

public class SavePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (SaveCardBody body, ClaimsPrincipal user, PaymentService svc) =>
                ApiResults.Run(async () =>
                {
                    var card = await svc.SaveCardAsync(ApiResults.UserName(user)!, body.Card, body.IdempotencyKey, default);
                    return new { paymentMethodId = card.Id, brand = card.Brand, lastDigits = card.LastDigits, expiry = card.Expiry };
                }))
            .WithTags("PaymentMethodEndpoints");
    }
}

public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ClaimsPrincipal user, PaymentService svc) =>
                ApiResults.Run(async () =>
                {
                    var list = await svc.ListCardsAsync(ApiResults.UserName(user)!, default);
                    return new
                    {
                        paymentMethods = list.Cards.Select(c => new { paymentMethodId = c.Id, brand = c.Brand, lastDigits = c.LastDigits, expiry = c.Expiry }),
                        truncated = list.Truncated,
                        totalItems = list.TotalItems
                    };
                }))
            .WithTags("PaymentMethodEndpoints");
    }
}

public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (string paymentMethodId, ClaimsPrincipal user, PaymentService svc) =>
                ApiResults.Run(async () =>
                {
                    await svc.DeleteCardAsync(ApiResults.UserName(user)!, paymentMethodId, default);
                    return new { paymentMethodId, deleted = true };
                }))
            .WithTags("PaymentMethodEndpoints");
    }
}
