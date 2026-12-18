import { Router } from "express";
import { z } from "zod";
import type { AppContext } from "../app.js";
import { bind } from "../binding.js";
import type { Configuration } from "../configuration.js";
import type { CatalogItem, CatalogRepository } from "../data/catalog-repository.js";
import { ApiError, DuplicateError } from "../errors.js";
import { ADMINISTRATORS, requireRole } from "../security.js";

const PICTURE_BASE_URL_PLACEHOLDER = "http://catalogbaseurltobereplaced";
const DEFAULT_PICTURE_URI = "images\\products\\eCatalog-item-default.png";

const ListPagedCatalogItemRequest = z.object({
  pageSize: z.coerce.number().int().min(0).default(0),
  pageIndex: z.coerce.number().int().min(0).default(0),
  catalogBrandId: z.coerce.number().int().optional(),
  catalogTypeId: z.coerce.number().int().optional(),
});

const CreateCatalogItemRequest = z.object({
  catalogBrandId: z.number().int(),
  catalogTypeId: z.number().int(),
  description: z.string(),
  name: z.string(),
  price: z.number(),
  pictureUri: z.string().nullish(),
});

const UpdateCatalogItemRequest = CreateCatalogItemRequest.extend({ id: z.number().int() });

const CatalogItemId = z.object({ catalogItemId: z.coerce.number().int() });

export function catalogItemEndpoints({ catalog, configuration }: AppContext): Router {
  const router = Router();
  const toDto = (item: CatalogItem) => withPictureBaseUrl(item, configuration);

  router.get("/api/catalog-items", (req, res) => {
    const { pageSize, pageIndex, ...filter } = bind(ListPagedCatalogItemRequest, req.query);
    const total = catalog.countItems(filter);
    const items = pageSize > 0 ? catalog.listItems(filter, pageIndex * pageSize, pageSize) : catalog.listItems(filter);
    const pageCount = pageSize > 0 ? Math.ceil(total / pageSize) : total > 0 ? 1 : 0;
    res.json({ catalogItems: items.map(toDto), pageCount });
  });

  router.get("/api/catalog-items/:catalogItemId", (req, res) => {
    const { catalogItemId } = bind(CatalogItemId, req.params);
    res.json({ catalogItem: toDto(find(catalog, catalogItemId)) });
  });

  router.post("/api/catalog-items", requireRole(ADMINISTRATORS), (req, res) => {
    const request = bind(CreateCatalogItemRequest, req.body);
    if (catalog.findItemByName(request.name)) {
      throw new DuplicateError(`A catalogItem with name ${request.name} already exists`);
    }
    requireBrandAndType(catalog, request.catalogBrandId, request.catalogTypeId);
    const item = catalog.addItem({ ...request, pictureUri: DEFAULT_PICTURE_URI });
    res.status(201).location(`api/catalog-items/${item.id}`).json({ catalogItem: toDto(item) });
  });

  router.put("/api/catalog-items", requireRole(ADMINISTRATORS), (req, res) => {
    const request = bind(UpdateCatalogItemRequest, req.body);
    const existing = find(catalog, request.id);
    requireBrandAndType(catalog, request.catalogBrandId, request.catalogTypeId);
    const item = { ...existing, ...request, pictureUri: existing.pictureUri };
    catalog.updateItem(item);
    res.json({ catalogItem: toDto(item) });
  });

  router.delete("/api/catalog-items/:catalogItemId", requireRole(ADMINISTRATORS), (req, res) => {
    const { catalogItemId } = bind(CatalogItemId, req.params);
    catalog.deleteItem(find(catalog, catalogItemId).id);
    res.json({ status: "Deleted" });
  });

  return router;
}

function find(catalog: CatalogRepository, id: number): CatalogItem {
  const item = catalog.getItem(id);
  if (!item) throw new ApiError(404, `Catalog item ${id} does not exist.`);
  return item;
}

function requireBrandAndType(catalog: CatalogRepository, brandId: number, typeId: number): void {
  if (!catalog.getBrand(brandId)) throw new ApiError(400, `Catalog brand ${brandId} does not exist.`);
  if (!catalog.getType(typeId)) throw new ApiError(400, `Catalog type ${typeId} does not exist.`);
}

function withPictureBaseUrl(item: CatalogItem, configuration: Configuration): CatalogItem {
  const pictureUri = item.pictureUri?.replace(PICTURE_BASE_URL_PLACEHOLDER, configuration.get("CatalogBaseUrl") ?? "");
  return { ...item, pictureUri: pictureUri ?? null };
}
