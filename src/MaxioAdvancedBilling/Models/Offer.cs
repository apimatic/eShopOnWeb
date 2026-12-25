using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models;

public record Offer
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("id")]
    public int? Id { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("site_id")]
    public int? SiteId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_family_id")]
    public int? ProductFamilyId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_id")]
    public int? ProductId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_price_point_id")]
    public int? ProductPricePointId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_revisable_number")]
    public int? ProductRevisableNumber { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("handle")]
    public string? Handle { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("offer_items")]
    public IReadOnlyList<OfferItem>? OfferItems { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("offer_discounts")]
    public IReadOnlyList<OfferDiscount>? OfferDiscounts { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_family_name")]
    public string? ProductFamilyName { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_name")]
    public string? ProductName { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_price_point_name")]
    public string? ProductPricePointName { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_price_in_cents")]
    public long? ProductPriceInCents { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("offer_signup_pages")]
    public IReadOnlyList<OfferSignupPage>? OfferSignupPages { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(Offer? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Id.ValueEquals(other.Id)
            && SiteId.ValueEquals(other.SiteId)
            && ProductFamilyId.ValueEquals(other.ProductFamilyId)
            && ProductId.ValueEquals(other.ProductId)
            && ProductPricePointId.ValueEquals(other.ProductPricePointId)
            && ProductRevisableNumber.ValueEquals(other.ProductRevisableNumber)
            && Name.ValueEquals(other.Name)
            && Handle.ValueEquals(other.Handle)
            && Description.ValueEquals(other.Description)
            && CreatedAt.ValueEquals(other.CreatedAt)
            && UpdatedAt.ValueEquals(other.UpdatedAt)
            && ArchivedAt.ValueEquals(other.ArchivedAt)
            && OfferItems.ValueEquals(other.OfferItems)
            && OfferDiscounts.ValueEquals(other.OfferDiscounts)
            && ProductFamilyName.ValueEquals(other.ProductFamilyName)
            && ProductName.ValueEquals(other.ProductName)
            && ProductPricePointName.ValueEquals(other.ProductPricePointName)
            && ProductPriceInCents.ValueEquals(other.ProductPriceInCents)
            && OfferSignupPages.ValueEquals(other.OfferSignupPages)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Id);
        hash.AddValue(SiteId);
        hash.AddValue(ProductFamilyId);
        hash.AddValue(ProductId);
        hash.AddValue(ProductPricePointId);
        hash.AddValue(ProductRevisableNumber);
        hash.AddValue(Name);
        hash.AddValue(Handle);
        hash.AddValue(Description);
        hash.AddValue(CreatedAt);
        hash.AddValue(UpdatedAt);
        hash.AddValue(ArchivedAt);
        hash.AddValue(OfferItems);
        hash.AddValue(OfferDiscounts);
        hash.AddValue(ProductFamilyName);
        hash.AddValue(ProductName);
        hash.AddValue(ProductPricePointName);
        hash.AddValue(ProductPriceInCents);
        hash.AddValue(OfferSignupPages);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
