using System;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// The kinds of debt the debt manager understands. These mirror Spinwheel's
/// liability collections; <see cref="Other"/> maps to Spinwheel's
/// "miscellaneousLiability".
/// </summary>
public enum DebtType
{
    CreditCard,
    StudentLoan,
    AutoLoan,
    HomeLoan,
    PersonalLoan,
    Other
}

public static class DebtTypeExtensions
{
    /// <summary>The name used in this API's request/response payloads.</summary>
    public static string ToApiName(this DebtType type) => type switch
    {
        DebtType.CreditCard => "creditCard",
        DebtType.StudentLoan => "studentLoan",
        DebtType.AutoLoan => "autoLoan",
        DebtType.HomeLoan => "homeLoan",
        DebtType.PersonalLoan => "personalLoan",
        DebtType.Other => "other",
        _ => "other"
    };

    /// <summary>The Spinwheel liability array name in the GET /v1/users payload.</summary>
    public static string SpinwheelCollectionName(this DebtType type) => type switch
    {
        DebtType.CreditCard => "creditCards",
        DebtType.StudentLoan => "studentLoans",
        DebtType.AutoLoan => "autoLoans",
        DebtType.HomeLoan => "homeLoans",
        DebtType.PersonalLoan => "personalLoans",
        DebtType.Other => "miscellaneousLiabilities",
        _ => "miscellaneousLiabilities"
    };

    /// <summary>The per-element id field name inside a Spinwheel liability object.</summary>
    public static string SpinwheelIdField(this DebtType type) => type switch
    {
        DebtType.CreditCard => "creditCardId",
        DebtType.StudentLoan => "studentLoanId",
        DebtType.AutoLoan => "autoLoanId",
        DebtType.HomeLoan => "homeLoanId",
        DebtType.PersonalLoan => "personalLoanId",
        DebtType.Other => "miscellaneousLiabilityId",
        _ => "miscellaneousLiabilityId"
    };

    /// <summary>The field used to list this liability type in the paymentRails request.</summary>
    public static string PaymentRailsIdField(this DebtType type) => type switch
    {
        DebtType.CreditCard => "creditCardIds",
        DebtType.StudentLoan => "studentLoanIds",
        DebtType.AutoLoan => "autoLoanIds",
        DebtType.HomeLoan => "homeLoanIds",
        DebtType.PersonalLoan => "personalLoanIds",
        DebtType.Other => "miscellaneousLiabilityIds",
        _ => "miscellaneousLiabilityIds"
    };

    /// <summary>The path segment used by the Spinwheel liability update endpoints.</summary>
    public static string UpdatePathSegment(this DebtType type) => type switch
    {
        DebtType.CreditCard => "creditCards",
        DebtType.StudentLoan => "studentLoans",
        DebtType.AutoLoan => "autoLoans",
        DebtType.HomeLoan => "homeLoans",
        DebtType.PersonalLoan => "personalLoans",
        DebtType.Other => "miscellaneousLiabilities",
        _ => "miscellaneousLiabilities"
    };

    /// <summary>
    /// Credit-card detail updates live on Spinwheel's secure host; every other
    /// liability update is on the standard host.
    /// </summary>
    public static bool UpdateUsesSecureHost(this DebtType type) => type == DebtType.CreditCard;

    public static bool TryParseApiName(string? value, out DebtType type)
    {
        switch (value)
        {
            case "creditCard": type = DebtType.CreditCard; return true;
            case "studentLoan": type = DebtType.StudentLoan; return true;
            case "autoLoan": type = DebtType.AutoLoan; return true;
            case "homeLoan": type = DebtType.HomeLoan; return true;
            case "personalLoan": type = DebtType.PersonalLoan; return true;
            case "other": type = DebtType.Other; return true;
            default: type = DebtType.Other; return false;
        }
    }
}
