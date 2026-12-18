/** The Maxio client, built once at startup from the MAXIO_* settings. */
import { MaxioAdvancedBillingClient, ServerEnvironment } from "maxio-advanced-billing";
import type { Settings } from "./settings.js";

/** Undefined when none of the Maxio settings is set; a partly set group stops startup rather than failing on a call. */
export function buildMaxioClient(settings: Settings): MaxioAdvancedBillingClient | undefined {
  const { MAXIO_API_KEY: apiKey, MAXIO_SITE_SUBDOMAIN: site, MAXIO_ENVIRONMENT: environment } = settings;
  if (!apiKey && !site && !environment) return undefined;
  if (!apiKey || !site || !environment) {
    throw new Error("MAXIO_API_KEY, MAXIO_SITE_SUBDOMAIN and MAXIO_ENVIRONMENT must all be set, or none of them.");
  }
  const credentials = { basicAuth: { username: apiKey, password: "x" }, serverOptions: { production: { site } } };
  return new MaxioAdvancedBillingClient(
    environment === "EU"
      ? { ...credentials, serverEnvironment: ServerEnvironment.Eu }
      : { ...credentials, serverEnvironment: ServerEnvironment.Us },
  );
}
