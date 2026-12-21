using System;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

/// <summary>
/// The debt types the debt manager understands, mapped onto Spinwheel's liability types.
/// </summary>
public enum DebtKind
{
    CreditCard,
    StudentLoan,
    AutoLoan,
    HomeLoan,
    PersonalLoan,
    Other
}

public static class DebtKindExtensions
{
    /// <summary>The name exposed through the debt manager API (e.g. "creditCard").</summary>
    public static string ToApiName(this DebtKind kind) => kind switch
    {
        DebtKind.CreditCard => "creditCard",
        DebtKind.StudentLoan => "studentLoan",
        DebtKind.AutoLoan => "autoLoan",
        DebtKind.HomeLoan => "homeLoan",
        DebtKind.PersonalLoan => "personalLoan",
        DebtKind.Other => "other",
        _ => "other"
    };

    /// <summary>The Spinwheel path segment used by the per-liability update endpoint.</summary>
    public static string ToLiabilityPathSegment(this DebtKind kind) => kind switch
    {
        DebtKind.CreditCard => "creditCards",
        DebtKind.StudentLoan => "studentLoans",
        DebtKind.AutoLoan => "autoLoans",
        DebtKind.HomeLoan => "homeLoans",
        DebtKind.PersonalLoan => "personalLoans",
        DebtKind.Other => "miscellaneousLiabilities",
        _ => "miscellaneousLiabilities"
    };
}
