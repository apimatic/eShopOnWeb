import express, { type Express } from "express";
import { CatalogRepository } from "./data/catalog-repository.js";
import { type Database, openDatabase } from "./data/database.js";
import { seedDatabase } from "./data/seed.js";
import { UserRepository } from "./data/user-repository.js";
import { authEndpoints } from "./endpoints/auth.js";
import { catalogBrandEndpoints } from "./endpoints/catalog-brands.js";
import { catalogItemEndpoints } from "./endpoints/catalog-items.js";
import { catalogTypeEndpoints } from "./endpoints/catalog-types.js";
import { errorHandler, notFound } from "./errors.js";
import { loadSettings, type Settings } from "./settings.js";

/** What endpoints are built from: settings, the database and its repositories. */
export interface AppContext {
  settings: Settings;
  db: Database;
  catalog: CatalogRepository;
  users: UserRepository;
}

export function createApp(settings: Settings = loadSettings()): { app: Express; context: AppContext } {
  const db = openDatabase(settings);
  const context: AppContext = { settings, db, catalog: new CatalogRepository(db), users: new UserRepository(db) };
  seedDatabase(db, context.users);

  const app = express();
  app.use((req, res, next) => {
    res.on("finish", () => console.log(`${req.method} ${req.originalUrl} ${res.statusCode}`));
    next();
  });
  app.use(express.json());
  for (const endpoints of [authEndpoints, catalogBrandEndpoints, catalogTypeEndpoints, catalogItemEndpoints]) {
    app.use(endpoints(context));
  }
  app.use(notFound(app));
  app.use(errorHandler);
  return { app, context };
}
