using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreatePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                var ownerId = PaymentRequestParser.RequireUserName(httpContext);
                using var body = await PaymentRequestParser.ReadBodyAsync(httpContext, cancellationToken);
                if (body is null || body.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new PaymentOperationException(400, "A card request body is required.", "CARD_DETAILS_REQUIRED");
                }

                var card = PaymentRequestParser.ParseCard(body.RootElement);
                if (card is null)
                {
                    throw new PaymentOperationException(400, "Card details are required.", "CARD_DETAILS_REQUIRED");
                }

                var saved = await paymentService.SavePaymentMethodAsync(ownerId, card, cancellationToken);
                return Results.Created($"/api/payment-methods/{saved.PaymentMethodId}", new
                {
                    paymentMethodId = saved.PaymentMethodId,
                    cardholderName = saved.CardholderName,
                    brand = saved.Brand,
                    last4 = saved.Last4,
                    expiry = saved.Expiry,
                    displayName = saved.DisplayName,
                    createdAt = saved.CreatedAt,
                    paymentMethod = saved
                });
            })
            .Produces(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }
}
