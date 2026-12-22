using AutoMapper;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Maxio;
using Microsoft.eShopWeb.PublicApi.CatalogBrandEndpoints;
using Microsoft.eShopWeb.PublicApi.CatalogItemEndpoints;
using Microsoft.eShopWeb.PublicApi.CatalogTypeEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi;

public class MappingProfile : Profile
{
    public MappingProfile()
    {
        CreateMap<CatalogItem, CatalogItemDto>();
        CreateMap<CatalogType, CatalogTypeDto>()
            .ForMember(dto => dto.Name, options => options.MapFrom(src => src.Type));
        CreateMap<CatalogBrand, CatalogBrandDto>()
            .ForMember(dto => dto.Name, options => options.MapFrom(src => src.Brand));

        CreateMap<MaxioSubscriptionPlan, SubscriptionPlanDto>();
        CreateMap<MaxioSubscription, SubscriptionDto>()
            .ForMember(dto => dto.PlanHandle, options => options.MapFrom(src => src.ProductHandle))
            .ForMember(dto => dto.PlanName, options => options.MapFrom(src => src.ProductName))
            .ForMember(dto => dto.PriceInCents, options => options.MapFrom(src => src.ProductPriceInCents))
            .ForMember(dto => dto.Interval, options => options.MapFrom(src => src.ProductInterval))
            .ForMember(dto => dto.IntervalUnit, options => options.MapFrom(src => src.ProductIntervalUnit));
    }
}
