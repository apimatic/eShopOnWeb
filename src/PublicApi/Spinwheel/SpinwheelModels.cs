using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

// Only the parts of Spinwheel's payloads the debt manager reads are modelled here.
// Shapes follow the Spinwheel API reference (Retrieve a User, Update a <liability>,
// Request Liability Data, Poll Request Status).

public class SpinwheelEnvelope<T>
{
    [JsonPropertyName("status")]
    public SpinwheelStatus? Status { get; set; }

    [JsonPropertyName("data")]
    public T? Data { get; set; }
}

public class SpinwheelStatus
{
    [JsonPropertyName("code")]
    public int? Code { get; set; }

    [JsonPropertyName("desc")]
    public string? Desc { get; set; }

    [JsonPropertyName("messages")]
    public List<SpinwheelMessage>? Messages { get; set; }
}

public class SpinwheelMessage
{
    [JsonPropertyName("desc")]
    public string? Desc { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }
}

public class SpinwheelUser
{
    [JsonPropertyName("userId")]
    public string? UserId { get; set; }

    [JsonPropertyName("creditCards")]
    public List<SpinwheelLiability>? CreditCards { get; set; }

    [JsonPropertyName("studentLoans")]
    public List<SpinwheelLiability>? StudentLoans { get; set; }

    [JsonPropertyName("autoLoans")]
    public List<SpinwheelLiability>? AutoLoans { get; set; }

    [JsonPropertyName("homeLoans")]
    public List<SpinwheelLiability>? HomeLoans { get; set; }

    [JsonPropertyName("personalLoans")]
    public List<SpinwheelLiability>? PersonalLoans { get; set; }

    [JsonPropertyName("miscellaneousLiabilities")]
    public List<SpinwheelLiability>? MiscellaneousLiabilities { get; set; }
}

/// <summary>
/// The fields shared by every Spinwheel liability type. Exactly one of the *Id properties is set,
/// depending on the array the liability came from.
/// </summary>
public class SpinwheelLiability
{
    [JsonPropertyName("creditCardId")]
    public string? CreditCardId { get; set; }

    [JsonPropertyName("studentLoanId")]
    public string? StudentLoanId { get; set; }

    [JsonPropertyName("autoLoanId")]
    public string? AutoLoanId { get; set; }

    [JsonPropertyName("homeLoanId")]
    public string? HomeLoanId { get; set; }

    [JsonPropertyName("personalLoanId")]
    public string? PersonalLoanId { get; set; }

    [JsonPropertyName("miscellaneousLiabilityId")]
    public string? MiscellaneousLiabilityId { get; set; }

    [JsonPropertyName("balanceDetails")]
    public SpinwheelBalanceDetails? BalanceDetails { get; set; }

    [JsonPropertyName("statementSummary")]
    public SpinwheelStatementSummary? StatementSummary { get; set; }

    [JsonPropertyName("capabilities")]
    public SpinwheelCapabilityMatrix? Capabilities { get; set; }
}

public class SpinwheelBalanceDetails
{
    [JsonPropertyName("outstandingBalance")]
    public decimal? OutstandingBalance { get; set; }
}

public class SpinwheelStatementSummary
{
    [JsonPropertyName("statementBalance")]
    public decimal? StatementBalance { get; set; }

    [JsonPropertyName("principalBalance")]
    public decimal? PrincipalBalance { get; set; }
}

public class SpinwheelCapabilityMatrix
{
    [JsonPropertyName("payments")]
    public SpinwheelPaymentsCapability? Payments { get; set; }

    [JsonPropertyName("data")]
    public SpinwheelDataCapability? Data { get; set; }
}

public class SpinwheelPaymentsCapability
{
    [JsonPropertyName("billPayment")]
    public SpinwheelCapability? BillPayment { get; set; }
}

public class SpinwheelDataCapability
{
    [JsonPropertyName("realtimeBalance")]
    public SpinwheelCapability? RealtimeBalance { get; set; }
}

public class SpinwheelCapability
{
    public const string Supported = "SUPPORTED";
    public const string NotSupported = "NOT_SUPPORTED";
    public const string FieldError = "FIELD_ERROR";

    [JsonPropertyName("availability")]
    public string? Availability { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("fieldErrors")]
    public List<SpinwheelFieldError>? FieldErrors { get; set; }
}

public class SpinwheelFieldError
{
    [JsonPropertyName("field")]
    public string? Field { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public class SpinwheelRefreshTransaction
{
    public const string InProgress = "IN_PROGRESS";
    public const string Completed = "COMPLETED";
    public const string Failed = "FAILED";

    [JsonPropertyName("refreshTransactionStatus")]
    public string? RefreshTransactionStatus { get; set; }

    [JsonPropertyName("refreshTransactionId")]
    public string? RefreshTransactionId { get; set; }

    [JsonPropertyName("creditCardId")]
    public string? CreditCardId { get; set; }

    [JsonPropertyName("capability")]
    public string? Capability { get; set; }
}

/// <summary>Spinwheel's liability kinds, by the array and update path each one uses.</summary>
public enum SpinwheelLiabilityKind
{
    CreditCard,
    StudentLoan,
    AutoLoan,
    HomeLoan,
    PersonalLoan,
    MiscellaneousLiability
}
