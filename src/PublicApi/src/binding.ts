import type { z } from "zod";
import { ApiError, describeIssues, InvalidRequestError } from "./errors.js";

/**
 * Parses a request body or query string with a zod object schema, matching names ignoring case, as ASP.NET Core
 * binds them: clients of the C# app send `{"Username": ...}`. An invalid request answers 400 with problem details.
 */
export function bind<Schema extends z.ZodObject>(schema: Schema, source: unknown): z.infer<Schema> {
  const names = new Map(Object.keys(schema.shape).map((name) => [name.toLowerCase(), name]));
  const values = typeof source === "object" && source !== null ? Object.entries(source) : [];
  const bound = Object.fromEntries(values.map(([key, value]) => [names.get(key.toLowerCase()) ?? key, value]));
  const parsed = schema.safeParse(bound);
  if (!parsed.success) throw new InvalidRequestError(describeIssues(parsed.error, bound));
  return parsed.data;
}

/** Parses route parameters: one that does not parse answers 400 with an empty body, as minimal API binding does. */
export function bindPath<Schema extends z.ZodObject>(schema: Schema, params: unknown): z.infer<Schema> {
  const parsed = schema.safeParse(params);
  if (!parsed.success) throw new ApiError(400);
  return parsed.data;
}
