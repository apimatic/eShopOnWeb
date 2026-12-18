/** The demo catalog and the two demo accounts, added to an empty database at startup. */
import { ADMINISTRATORS, DEFAULT_PASSWORD, hashPassword } from "../security.js";
import { type Database, inTransaction } from "./database.js";
import type { UserRepository } from "./user-repository.js";

const BRANDS = ["Azure", ".NET", "Visual Studio", "SQL Server", "Other"];
const TYPES = ["Mug", "T-Shirt", "Sheet", "USB Memory Stick"];
const ITEMS: [typeId: number, brandId: number, name: string, price: number][] = [
  [2, 2, ".NET Bot Black Sweatshirt", 19.5],
  [1, 2, ".NET Black & White Mug", 8.5],
  [2, 5, "Prism White T-Shirt", 12],
  [2, 2, ".NET Foundation Sweatshirt", 12],
  [3, 5, "Roslyn Red Sheet", 8.5],
  [2, 2, ".NET Blue Sweatshirt", 12],
  [2, 5, "Roslyn Red T-Shirt", 12],
  [2, 5, "Kudu Purple Sweatshirt", 8.5],
  [1, 5, "Cup<T> White Mug", 12],
  [3, 2, ".NET Foundation Sheet", 12],
  [3, 2, "Cup<T> Sheet", 8.5],
  [2, 5, "Prism White TShirt", 12],
];

export function seedDatabase(db: Database, users: UserRepository): void {
  inTransaction(db, () => {
    if (isEmpty(db, "catalog_brands")) {
      const insert = db.prepare("INSERT INTO catalog_brands (id, brand) VALUES (?, ?)");
      BRANDS.forEach((brand, index) => insert.run(index + 1, brand));
    }
    if (isEmpty(db, "catalog_types")) {
      const insert = db.prepare("INSERT INTO catalog_types (id, type) VALUES (?, ?)");
      TYPES.forEach((type, index) => insert.run(index + 1, type));
    }
    if (isEmpty(db, "catalog_items")) {
      const insert = db.prepare(
        `INSERT INTO catalog_items (name, description, price, picture_uri, catalog_type_id, catalog_brand_id)
         VALUES (?, ?, ?, ?, ?, ?)`,
      );
      ITEMS.forEach(([typeId, brandId, name, price], index) => {
        const picture = `http://catalogbaseurltobereplaced/images/products/${index + 1}.png`;
        insert.run(name, name, price, picture, typeId, brandId);
      });
    }
  });
  addUser(users, "demouser@microsoft.com", []);
  addUser(users, "admin@microsoft.com", [ADMINISTRATORS]);
}

function isEmpty(db: Database, table: string): boolean {
  return db.prepare(`SELECT 1 FROM ${table} LIMIT 1`).get() === undefined;
}

function addUser(users: UserRepository, userName: string, roles: string[]): void {
  if (users.findByUserName(userName)) return;
  users.add({ userName, email: userName, passwordHash: hashPassword(DEFAULT_PASSWORD), roles });
}
