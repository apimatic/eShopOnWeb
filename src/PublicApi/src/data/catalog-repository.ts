import type { Database } from "./database.js";

export interface CatalogBrand {
  id: number;
  brand: string;
}

export interface CatalogType {
  id: number;
  type: string;
}

export interface CatalogItem {
  id: number;
  name: string;
  description: string;
  price: number;
  pictureUri: string | null;
  catalogTypeId: number;
  catalogBrandId: number;
}

export type NewCatalogItem = Omit<CatalogItem, "id">;

export interface CatalogItemFilter {
  catalogBrandId?: number | undefined;
  catalogTypeId?: number | undefined;
}

const ITEM_COLUMNS = `id, name, description, price, picture_uri AS pictureUri,
  catalog_type_id AS catalogTypeId, catalog_brand_id AS catalogBrandId`;
const ITEM_FILTER = `(:brandId IS NULL OR catalog_brand_id = :brandId) AND (:typeId IS NULL OR catalog_type_id = :typeId)`;

export class CatalogRepository {
  readonly #db: Database;

  constructor(db: Database) {
    this.#db = db;
  }

  listBrands(): CatalogBrand[] {
    return this.#db.prepare("SELECT id, brand FROM catalog_brands ORDER BY id").all() as unknown as CatalogBrand[];
  }

  getBrand(id: number): CatalogBrand | undefined {
    return this.#db.prepare("SELECT id, brand FROM catalog_brands WHERE id = ?").get(id) as CatalogBrand | undefined;
  }

  listTypes(): CatalogType[] {
    return this.#db.prepare("SELECT id, type FROM catalog_types ORDER BY id").all() as unknown as CatalogType[];
  }

  getType(id: number): CatalogType | undefined {
    return this.#db.prepare("SELECT id, type FROM catalog_types WHERE id = ?").get(id) as CatalogType | undefined;
  }

  countItems(filter: CatalogItemFilter): number {
    const row = this.#db.prepare(`SELECT COUNT(*) AS total FROM catalog_items WHERE ${ITEM_FILTER}`).get(toParameters(filter));
    return Number(row?.["total"] ?? 0);
  }

  listItems(filter: CatalogItemFilter, skip = 0, take = -1): CatalogItem[] {
    const sql = `SELECT ${ITEM_COLUMNS} FROM catalog_items WHERE ${ITEM_FILTER} ORDER BY id LIMIT :take OFFSET :skip`;
    return this.#db.prepare(sql).all({ ...toParameters(filter), take, skip }) as unknown as CatalogItem[];
  }

  getItem(id: number): CatalogItem | undefined {
    return this.#db.prepare(`SELECT ${ITEM_COLUMNS} FROM catalog_items WHERE id = ?`).get(id) as CatalogItem | undefined;
  }

  findItemByName(name: string): CatalogItem | undefined {
    const sql = `SELECT ${ITEM_COLUMNS} FROM catalog_items WHERE name = ?`;
    return this.#db.prepare(sql).get(name) as CatalogItem | undefined;
  }

  addItem(item: NewCatalogItem): CatalogItem {
    const { lastInsertRowid } = this.#db
      .prepare(
        `INSERT INTO catalog_items (name, description, price, picture_uri, catalog_type_id, catalog_brand_id)
         VALUES (:name, :description, :price, :pictureUri, :catalogTypeId, :catalogBrandId)`,
      )
      .run({ ...item });
    return { id: Number(lastInsertRowid), ...item };
  }

  updateItem(item: CatalogItem): void {
    this.#db
      .prepare(
        `UPDATE catalog_items SET name = :name, description = :description, price = :price,
           picture_uri = :pictureUri, catalog_type_id = :catalogTypeId, catalog_brand_id = :catalogBrandId
         WHERE id = :id`,
      )
      .run({ ...item });
  }

  deleteItem(id: number): void {
    this.#db.prepare("DELETE FROM catalog_items WHERE id = ?").run(id);
  }
}

function toParameters(filter: CatalogItemFilter) {
  return { brandId: filter.catalogBrandId ?? null, typeId: filter.catalogTypeId ?? null };
}
