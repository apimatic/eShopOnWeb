import { Router } from "express";
import type { AppContext } from "../app.js";

export function catalogTypeEndpoints({ catalog }: AppContext): Router {
  const router = Router();

  router.get("/api/catalog-types", (_req, res) => {
    res.json({ catalogTypes: catalog.listTypes().map(({ id, type }) => ({ id, name: type })) });
  });

  return router;
}
