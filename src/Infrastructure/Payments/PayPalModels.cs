using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalApiException : Exception
{
    public PayPalApiException(
        int statusCode,
        string name,
        string message,
        string? debugId,
        IReadOnlyList<string>? issues = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Name = name;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
    }

    public int StatusCode { get; }
    public string Name { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }
}

public class PayPalCardInput
{
    public string Name { get; set; } = string.Empty;
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string SecurityCode { get; set; } = string.Empty;
    public PayPalAddressInput? BillingAddress { get; set; }
}

public class PayPalAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? PostalCode { get; set; }
    public string CountryCode { get; set; } = string.Empty;
}

public class PayPalOrderResult
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
}

public class PayPalAuthorizationResult
{
    public string? AuthorizationId { get; set; }
    public string? AuthorizationStatus { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public string? OrderStatus { get; set; }
    public bool RequiresPayerAction { get; set; }
    public string? CardBrand { get; set; }
    public string? CardLast4 { get; set; }
    public string? CardholderName { get; set; }
}

public class PayPalAuthorizationDetails
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset? ExpiresAt { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
}

public class PayPalCaptureResult
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal CapturedAmount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal? PayPalFee { get; set; }
    public decimal? NetAmount { get; set; }
}

public class PayPalVoidResult
{
    public string? Id { get; set; }
    public string Status { get; set; } = "VOIDED";
}

public class PayPalRefundResult
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
}

public class PayPalVaultTokenResult
{
    public string Id { get; set; } = string.Empty;
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public string? CardType { get; set; }
}

public class PayPalTransaction
{
    public string? TransactionId { get; set; }
    public string? PayPalReferenceId { get; set; }
    public string? PayPalReferenceIdType { get; set; }
    public string? TransactionEventCode { get; set; }
    public DateTimeOffset? InitiationDate { get; set; }
    public DateTimeOffset? UpdatedDate { get; set; }
    public string? Status { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? InstrumentType { get; set; }
    public string? InstrumentSubType { get; set; }
    public string? TransactionSubject { get; set; }
}

public class PayPalTransactionPage
{
    public int Page { get; set; }
    public int TotalPages { get; set; }
    public int TotalItems { get; set; }
    public List<PayPalTransaction> Transactions { get; set; } = new();
}
