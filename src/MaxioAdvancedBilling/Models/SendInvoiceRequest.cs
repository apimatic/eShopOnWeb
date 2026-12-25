using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record SendInvoiceRequest
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("recipient_emails")]
    [MaxLength(5)]
    public IReadOnlyList<string>? RecipientEmails { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("cc_recipient_emails")]
    [MaxLength(5)]
    public IReadOnlyList<string>? CcRecipientEmails { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("bcc_recipient_emails")]
    [MaxLength(5)]
    public IReadOnlyList<string>? BccRecipientEmails { get; init; }

    /// <summary>
    /// Array of URLs to files to attach to the invoice email. Max 10 files, 10MB each.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("attachment_urls")]
    [MaxLength(10)]
    public IReadOnlyList<string>? AttachmentUrls { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(SendInvoiceRequest? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return RecipientEmails.ValueEquals(other.RecipientEmails)
            && CcRecipientEmails.ValueEquals(other.CcRecipientEmails)
            && BccRecipientEmails.ValueEquals(other.BccRecipientEmails)
            && AttachmentUrls.ValueEquals(other.AttachmentUrls)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(RecipientEmails);
        hash.AddValue(CcRecipientEmails);
        hash.AddValue(BccRecipientEmails);
        hash.AddValue(AttachmentUrls);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
