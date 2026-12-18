/**
 * Errors answer as the C# PublicApi's do.
 *
 * - `new ApiError(status)` with no reason, as for 401, 403 and 404, and an unknown route, has an empty body, as
 *   ASP.NET Core leaves them; a known route called with another method answers 405.
 * - `new ApiError(<4xx>, "<reason>")` answers `{"detail": "<reason>"}`.
 * - A request that does not bind answers 400 with ASP.NET Core's problem details.
 * - `new DuplicateError(...)` answers 409, and any other error 500, with `{"StatusCode": ..., "Message": ...}`, as the
 *   C# app's ExceptionMiddleware writes them.
 */
import { randomBytes } from "node:crypto";
import type { ErrorRequestHandler, Express, RequestHandler, Response } from "express";
import { ZodError } from "zod";

export class ApiError extends Error {
  readonly statusCode: number;
  readonly headers: Record<string, string>;

  constructor(statusCode: number, reason = "", headers: Record<string, string> = {}) {
    super(reason);
    this.statusCode = statusCode;
    this.headers = headers;
  }
}

export class DuplicateError extends Error {}

/** A request that does not bind: each field's name, PascalCase as ASP.NET Core reports it, and what is wrong with it. */
export class InvalidRequestError extends Error {
  constructor(readonly errors: Record<string, string[]>) {
    super("One or more validation errors occurred.");
  }
}

export function notFound(app: Express): RequestHandler {
  return (req, res) => {
    const allowed = allowedMethods(app.router, req.path);
    if (allowed.size > 0) res.status(405).set("Allow", [...allowed].join(", ")).end();
    else res.status(404).end();
  };
}

export const errorHandler: ErrorRequestHandler = (error, req, res, _next) => {
  if (error instanceof ApiError) {
    res.status(error.statusCode).set(error.headers);
    if (error.message) res.json({ detail: error.message });
    else res.end();
    return;
  }
  if (error instanceof InvalidRequestError) return sendProblem(res, error.errors);
  if (error instanceof ZodError) return sendProblem(res, describeIssues(error, undefined));
  if (error instanceof DuplicateError) return sendErrorDetails(res, 409, error.message);
  const rejected = rejectedBodyStatus(error);
  if (rejected === 400) return sendProblem(res, { $: ["The body is not valid JSON."], request: ["The request field is required."] });
  if (rejected) return void res.status(rejected).end();
  console.error(`Unhandled error on ${req.method} ${req.path}`, error);
  sendErrorDetails(res, 500, error instanceof Error && error.message ? error.message : String(error));
};

export function describeIssues(error: ZodError, source: unknown): Record<string, string[]> {
  const errors: Record<string, string[]> = {};
  for (const issue of error.issues) {
    const key = String(issue.path.at(-1) ?? "request");
    const name = key.charAt(0).toUpperCase() + key.slice(1);
    const value = issue.path.reduce<unknown>((parent, segment) => (parent as Record<PropertyKey, unknown> | undefined)?.[segment], source);
    const message = value === undefined ? `The ${name} field is required.` : `The value '${String(value)}' is not valid for ${name}.`;
    (errors[name] ??= []).push(message);
  }
  return errors;
}

function sendProblem(res: Response, errors: Record<string, string[]>): void {
  res
    .status(400)
    .type("application/problem+json")
    .json({
      type: "https://tools.ietf.org/html/rfc9110#section-15.5.1",
      title: "One or more validation errors occurred.",
      status: 400,
      errors,
      traceId: `00-${randomBytes(16).toString("hex")}-${randomBytes(8).toString("hex")}-00`,
    });
}

/** Written with setHeader and end, because res.set and res.json add a charset the C# middleware's Content-Type lacks. */
function sendErrorDetails(res: Response, statusCode: number, message: string): void {
  res.status(statusCode).setHeader("Content-Type", "application/json");
  res.end(JSON.stringify({ StatusCode: statusCode, Message: message }));
}

/** express.json() rejects a body with an error that carries a 4xx status; a body that is not JSON has type entity.parse.failed. */
function rejectedBodyStatus(error: unknown): number | undefined {
  if (typeof error !== "object" || error === null) return undefined;
  const { type, status, expose } = error as { type?: unknown; status?: unknown; expose?: unknown };
  if (type === "entity.parse.failed") return 400;
  return typeof status === "number" && status >= 400 && status < 500 && expose === true ? status : undefined;
}

interface RouterLayer {
  match(path: string): boolean;
  route?: { methods: Record<string, boolean> };
  handle?: { stack?: RouterLayer[] };
}

/** The methods of the routes that answer this path, read from Express's router: every router here is mounted at "/". */
function allowedMethods(router: unknown, path: string): Set<string> {
  const allowed = new Set<string>();
  for (const layer of (router as { stack?: RouterLayer[] } | undefined)?.stack ?? []) {
    if (!layer.match(path)) continue;
    if (layer.route) for (const method of Object.keys(layer.route.methods)) allowed.add(method.toUpperCase());
    else for (const method of allowedMethods(layer.handle, path)) allowed.add(method);
  }
  return allowed;
}
