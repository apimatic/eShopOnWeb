using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class SavePaymentMethodRequest : CardDetailsRequest
{
    public CardDetailsRequest? Card { get; set; }

    public CardDetailsRequest ResolveCard()
    {
        return Card ?? this;
    }
}

public class SavedPaymentMethodResponse : BaseResponse
{
    public SavedPaymentMethodResponse()
    {
    }

    public SavedPaymentMethodResponse(Guid correlationId) : base(correlationId)
    {
    }

    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? Last4 { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public string? Alias { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public static SavedPaymentMethodResponse From(SavedCardResult result, Guid? correlationId = null)
    {
        var response = correlationId.HasValue ? new SavedPaymentMethodResponse(correlationId.Value) : new SavedPaymentMethodResponse();
        response.PaymentMethodId = result.PaymentMethodId;
        response.Brand = result.Brand;
        response.Last4 = result.Last4;
        response.Expiry = result.Expiry;
        response.CardholderName = result.CardholderName;
        response.Alias = result.Alias;
        response.CreatedAt = result.CreatedAt;
        return response;
    }
}

public class ListPaymentMethodsResponse : BaseResponse
{
    public ListPaymentMethodsResponse()
    {
    }

    public ListPaymentMethodsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public List<SavedPaymentMethodResponse> PaymentMethods { get; set; } = new();
}

public class DeletePaymentMethodResponse : BaseResponse
{
    public DeletePaymentMethodResponse()
    {
    }

    public DeletePaymentMethodResponse(Guid correlationId) : base(correlationId)
    {
    }

    public int PaymentMethodId { get; set; }
    public bool Deleted { get; set; } = true;
}
