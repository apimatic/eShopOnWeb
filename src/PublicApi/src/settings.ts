/** The app's settings, read from environment variables, each under its own name. */
import { z } from "zod";

const SettingsSchema = z.object({
  HOST: z.string().default("127.0.0.1"),
  PORT: z.coerce.number().int().default(5099),
  DATABASE_PATH: z.string().default("data/eshop.db"),
  CATALOG_BASE_URL: z.string().default(""),
  MAXIO_API_KEY: z.string().default(""),
  MAXIO_SITE_SUBDOMAIN: z.string().default(""),
  MAXIO_ENVIRONMENT: z
    .string()
    .default("")
    .transform((value) => value.trim().toUpperCase())
    .pipe(z.enum(["", "US", "EU"])),
});

export type Settings = z.infer<typeof SettingsSchema>;

export function loadSettings(env: NodeJS.ProcessEnv = process.env): Settings {
  return SettingsSchema.parse(env);
}
