import { Router } from "express";
import { ApiError as MaxioApiError, MaxioAdvancedBillingError } from "maxio-advanced-billing";
import type { AppContext } from "../app.js";
import { ApiError } from "../errors.js";

const PER_PAGE = 200;
const MAX_PAGES = 50;

export function planEndpoints({ maxio }: AppContext): Router {
  const router = Router();

  /** A Maxio plan is a product; the SDK does not page, so the pages are walked here, bounded. */
  router.get("/api/plans", async (_req, res) => {
    if (!maxio) throw new ApiError(503);
    const plans: { handle: string | null; name: string | undefined }[] = [];
    try {
      for (let page = 1; page <= MAX_PAGES; page++) {
        const products = await maxio.products.listProducts({ page, perPage: PER_PAGE });
        for (const { product } of products) plans.push({ handle: product.handle ?? null, name: product.name });
        if (products.length < PER_PAGE) break;
      }
    } catch (error) {
      throw translate(error);
    }
    res.json({ plans });
  });

  return router;
}

/** Maxio refusing our credentials or quota, or being unreachable, is not the caller's doing: answer 502 or 503. */
function translate(error: unknown): unknown {
  if (!(error instanceof MaxioAdvancedBillingError)) return error;
  console.error(`Maxio call failed (${error.kind}): ${error.message}`, error.cause ?? "");
  if (error instanceof MaxioApiError) {
    if (error.status === 429) return new ApiError(503, "Maxio is temporarily unavailable.");
    if (error.status >= 400 && error.status < 500 && error.status !== 401 && error.status !== 403) {
      return new ApiError(error.status, "Maxio rejected the request.");
    }
  }
  return new ApiError(502, "Maxio is unavailable.");
}
