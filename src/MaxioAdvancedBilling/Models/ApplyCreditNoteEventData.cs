using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

/// <summary>
/// Example schema for an <c>apply_credit_note</c> event
/// </summary>
public record ApplyCreditNoteEventData
{
    /// <summary>
    /// Unique identifier for the credit note application. It is generated automatically by Chargify and has the prefix "cdt_" followed by alphanumeric characters.
    /// </summary>
    [JsonPropertyName("uid")]
    public required string Uid
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// A unique, identifying string that appears on the credit note and in places it is referenced.
    /// </summary>
    [JsonPropertyName("credit_note_number")]
    public required string CreditNoteNumber
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// Unique identifier for the credit note. It is generated automatically by Chargify and has the prefix "cn_" followed by alphanumeric characters.
    /// </summary>
    [JsonPropertyName("credit_note_uid")]
    public required string CreditNoteUid
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// The full, original amount of the credit note.
    /// </summary>
    [JsonPropertyName("original_amount")]
    public required string OriginalAmount
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// The amount of the credit note applied to invoice.
    /// </summary>
    [JsonPropertyName("applied_amount")]
    public required string AppliedAmount
    {
        get;
        init => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    /// The time the credit note was applied, in ISO 8601 format, i.e. "2019-06-07T17:20:06Z"
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("transaction_time")]
    public DateTimeOffset? TransactionTime { get; init; }

    /// <summary>
    /// The credit note memo.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("memo")]
    public string? Memo { get; init; }

    /// <summary>
    /// The role of the credit note (e.g. 'general')
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("role")]
    public string? Role { get; init; }

    /// <summary>
    /// Shows whether it was applied to consolidated invoice or not.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("consolidated_invoice")]
    public bool? ConsolidatedInvoice { get; init; }

    /// <summary>
    /// List of credit notes applied to children invoices (if consolidated invoice)
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("applied_credit_notes")]
    public IReadOnlyList<AppliedCreditNoteData>? AppliedCreditNotes { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(ApplyCreditNoteEventData? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Uid.ValueEquals(other.Uid)
            && CreditNoteNumber.ValueEquals(other.CreditNoteNumber)
            && CreditNoteUid.ValueEquals(other.CreditNoteUid)
            && OriginalAmount.ValueEquals(other.OriginalAmount)
            && AppliedAmount.ValueEquals(other.AppliedAmount)
            && TransactionTime.ValueEquals(other.TransactionTime)
            && Memo.ValueEquals(other.Memo)
            && Role.ValueEquals(other.Role)
            && ConsolidatedInvoice.ValueEquals(other.ConsolidatedInvoice)
            && AppliedCreditNotes.ValueEquals(other.AppliedCreditNotes)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Uid);
        hash.AddValue(CreditNoteNumber);
        hash.AddValue(CreditNoteUid);
        hash.AddValue(OriginalAmount);
        hash.AddValue(AppliedAmount);
        hash.AddValue(TransactionTime);
        hash.AddValue(Memo);
        hash.AddValue(Role);
        hash.AddValue(ConsolidatedInvoice);
        hash.AddValue(AppliedCreditNotes);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
