import { Router } from "express";
import type { AppContext } from "../app.js";

export function catalogBrandEndpoints({ catalog }: AppContext): Router {
  const router = Router();

  router.get("/api/catalog-brands", (_req, res) => {
    res.json({ catalogBrands: catalog.listBrands().map(({ id, brand }) => ({ id, name: brand })) });
  });

  return router;
}
