import type { z } from "zod";

/**
 * Parses a request body or query string with a zod object schema, matching names ignoring case, as ASP.NET Core
 * binds them: clients of the C# app send `{"Username": ...}`. An invalid request throws a ZodError, which answers 400.
 */
export function bind<Schema extends z.ZodObject>(schema: Schema, source: unknown): z.infer<Schema> {
  const names = new Map(Object.keys(schema.shape).map((name) => [name.toLowerCase(), name]));
  const values = typeof source === "object" && source !== null ? Object.entries(source) : [];
  const bound = Object.fromEntries(values.map(([key, value]) => [names.get(key.toLowerCase()) ?? key, value]));
  return schema.parse(bound);
}
