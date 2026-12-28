using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class SavePaymentMethodRequest : BaseRequest
{
    public string Shopper { get; init; } = string.Empty;
    public SaveCardInput Body { get; init; } = default!;
}

/// <summary>Saves a card (vaulted at PayPal) for the signed-in shopper.</summary>
public class SavePaymentMethodEndpoint : IEndpoint<IResult, SavePaymentMethodRequest, ISavedCardService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SaveCardInput body, ClaimsPrincipal user, ISavedCardService service) =>
            {
                return await HandleAsync(new SavePaymentMethodRequest { Shopper = PaymentResults.Shopper(user), Body = body }, service);
            })
            .Produces<SavedCardView>()
            .WithTags("PaymentEndpoints");
    }

    public Task<IResult> HandleAsync(SavePaymentMethodRequest request, ISavedCardService service) =>
        PaymentResults.RunAsync(async () =>
        {
            var card = await service.SaveAsync(request.Shopper, request.Body);
            return Results.Json(new { paymentMethodId = card.PaymentMethodId, card.Brand, card.LastDigits, card.Expiry, card.CardholderName, card.Description }, statusCode: 201);
        });
}
