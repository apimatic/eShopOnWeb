using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

// Internal models used to deserialize Spinwheel responses. Only the fields the debt manager
// needs are modelled; every response also carries a lot of other data that is ignored.

internal class UserEnvelope
{
    [JsonPropertyName("data")] public UserData? Data { get; set; }
}

internal class UserData
{
    [JsonPropertyName("userId")] public string? UserId { get; set; }
    [JsonPropertyName("creditCards")] public List<LiabilityNode>? CreditCards { get; set; }
    [JsonPropertyName("autoLoans")] public List<LiabilityNode>? AutoLoans { get; set; }
    [JsonPropertyName("homeLoans")] public List<LiabilityNode>? HomeLoans { get; set; }
    [JsonPropertyName("personalLoans")] public List<LiabilityNode>? PersonalLoans { get; set; }
    [JsonPropertyName("studentLoans")] public List<LiabilityNode>? StudentLoans { get; set; }
    [JsonPropertyName("miscellaneousLiabilities")] public List<LiabilityNode>? MiscellaneousLiabilities { get; set; }
}

/// <summary>
/// A single liability as returned under one of the typed arrays. Only one of the id properties
/// is populated, depending on which array the node came from.
/// </summary>
internal class LiabilityNode
{
    [JsonPropertyName("creditCardId")] public string? CreditCardId { get; set; }
    [JsonPropertyName("autoLoanId")] public string? AutoLoanId { get; set; }
    [JsonPropertyName("homeLoanId")] public string? HomeLoanId { get; set; }
    [JsonPropertyName("personalLoanId")] public string? PersonalLoanId { get; set; }
    [JsonPropertyName("studentLoanId")] public string? StudentLoanId { get; set; }
    [JsonPropertyName("miscellaneousLiabilityId")] public string? MiscellaneousLiabilityId { get; set; }

    [JsonPropertyName("balanceDetails")] public BalanceNode? BalanceDetails { get; set; }
    [JsonPropertyName("capabilities")] public CapabilityMatrixNode? Capabilities { get; set; }
}

internal class BalanceNode
{
    [JsonPropertyName("outstandingBalance")] public decimal? OutstandingBalance { get; set; }
}

internal class CapabilityMatrixNode
{
    [JsonPropertyName("payments")] public PaymentsCapabilityNode? Payments { get; set; }
    [JsonPropertyName("data")] public DataCapabilityNode? Data { get; set; }
}

internal class PaymentsCapabilityNode
{
    [JsonPropertyName("billPayment")] public CapabilityNode? BillPayment { get; set; }
}

internal class DataCapabilityNode
{
    [JsonPropertyName("realtimeBalance")] public CapabilityNode? RealtimeBalance { get; set; }
}

internal class CapabilityNode
{
    [JsonPropertyName("availability")] public string? Availability { get; set; }
    [JsonPropertyName("fieldErrors")] public List<FieldErrorNode>? FieldErrors { get; set; }
}

internal class FieldErrorNode
{
    [JsonPropertyName("field")] public string? Field { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
}

// --- Payment rails ---

internal class PaymentRailResult
{
    [JsonPropertyName("creditCardId")] public string? CreditCardId { get; set; }
    [JsonPropertyName("autoLoanId")] public string? AutoLoanId { get; set; }
    [JsonPropertyName("homeLoanId")] public string? HomeLoanId { get; set; }
    [JsonPropertyName("personalLoanId")] public string? PersonalLoanId { get; set; }
    [JsonPropertyName("studentLoanId")] public string? StudentLoanId { get; set; }
    [JsonPropertyName("miscellaneousLiabilityId")] public string? MiscellaneousLiabilityId { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }

    public string? AnyId =>
        CreditCardId ?? AutoLoanId ?? HomeLoanId ?? PersonalLoanId ?? StudentLoanId ?? MiscellaneousLiabilityId;
}

// --- Refresh ---

internal class RefreshEnvelope
{
    [JsonPropertyName("data")] public List<RefreshTransaction>? Data { get; set; }
}

internal class RefreshTransaction
{
    [JsonPropertyName("refreshTransactionStatus")] public string? RefreshTransactionStatus { get; set; }
    [JsonPropertyName("creditCardId")] public string? CreditCardId { get; set; }
}
