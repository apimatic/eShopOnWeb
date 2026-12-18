/**
 * Every error answers with the same JSON body: {"statusCode": 409, "message": "..."}.
 *
 * Throw `new ApiError(<4xx>, "<reason>")` for a request the app cannot carry out, or `new DuplicateError(...)` (409).
 */
import type { ErrorRequestHandler, RequestHandler, Response } from "express";
import { ZodError } from "zod";

export class ApiError extends Error {
  readonly statusCode: number;
  readonly headers: Record<string, string>;

  constructor(statusCode: number, message: string, headers: Record<string, string> = {}) {
    super(message);
    this.statusCode = statusCode;
    this.headers = headers;
  }
}

export class DuplicateError extends ApiError {
  constructor(message: string) {
    super(409, message);
  }
}

export function sendError(res: Response, statusCode: number, message: string, headers: Record<string, string> = {}): void {
  res.status(statusCode).set(headers).json({ statusCode, message });
}

export const notFound: RequestHandler = (req) => {
  throw new ApiError(404, `No route answers ${req.method} ${req.path}.`);
};

export const errorHandler: ErrorRequestHandler = (error, req, res, _next) => {
  if (error instanceof ApiError) return sendError(res, error.statusCode, error.message, error.headers);
  if (error instanceof ZodError) return sendError(res, 400, describe(error));
  const rejectedBody = describeRejectedBody(error);
  if (rejectedBody) return sendError(res, rejectedBody.statusCode, rejectedBody.message);
  console.error(`Unhandled error on ${req.method} ${req.path}`, error);
  sendError(res, 500, "An unexpected error occurred.");
};

function describe(error: ZodError): string {
  return error.issues.map((issue) => (issue.path.length ? `${issue.path.join(".")}: ${issue.message}` : issue.message)).join("; ");
}

/** express.json() rejects a body with an error that carries a 4xx status and says whether its message is safe to show. */
function describeRejectedBody(error: unknown): { statusCode: number; message: string } | undefined {
  if (typeof error !== "object" || error === null) return undefined;
  const { type, status, expose, message } = error as { type?: unknown; status?: unknown; expose?: unknown; message?: unknown };
  if (type === "entity.parse.failed") return { statusCode: 400, message: "The body is not valid JSON." };
  if (typeof status === "number" && status >= 400 && status < 500 && expose === true) {
    return { statusCode: status, message: String(message) };
  }
  return undefined;
}
