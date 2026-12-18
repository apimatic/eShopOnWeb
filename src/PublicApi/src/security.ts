/**
 * Passwords, the JWT that POST /api/authenticate issues, and the caller's identity and roles from that token.
 *
 * A route that needs a signed-in caller adds the `authenticate` middleware, and one for staff adds
 * `requireRole(ADMINISTRATORS)`; the handler then reads the caller from `currentUser(req).userName`.
 */
import { pbkdf2Sync, randomBytes, timingSafeEqual } from "node:crypto";
import type { Request, RequestHandler } from "express";
import { decodeJwt, errors, jwtVerify, SignJWT } from "jose";
import { ApiError } from "./errors.js";

export const ADMINISTRATORS = "Administrators";
export const DEFAULT_PASSWORD = "Pass@word1";
export const JWT_SECRET_KEY = "SecretKeyOfDoomThatMustBeAMinimumNumberOfBytes";

const JWT_ALGORITHM = "HS256";
const TOKEN_LIFETIME = "7d";
const SIGNING_KEY = new TextEncoder().encode(JWT_SECRET_KEY);
const PASSWORD_HASH = "pbkdf2_sha512";
const PASSWORD_ITERATIONS = 100_000;

export interface CurrentUser {
  userName: string;
  roles: string[];
}

declare global {
  namespace Express {
    interface Request {
      user?: CurrentUser;
    }
  }
}

export function hashPassword(password: string): string {
  const salt = randomBytes(16);
  const digest = derive(password, salt, PASSWORD_ITERATIONS);
  return [PASSWORD_HASH, PASSWORD_ITERATIONS, salt.toString("base64"), digest.toString("base64")].join("$");
}

export function verifyPassword(password: string, passwordHash: string): boolean {
  const [, iterations, salt, expected] = passwordHash.split("$");
  const digest = derive(password, Buffer.from(salt ?? "", "base64"), Number(iterations));
  const wanted = Buffer.from(expected ?? "", "base64");
  return digest.length === wanted.length && timingSafeEqual(digest, wanted);
}

/** The claims the C# app's token carries: `unique_name`, and `role` once per role (a string for one). */
export function createToken(userName: string, roles: string[]): Promise<string> {
  const roleNames = [...roles].sort();
  const role = roleNames.length === 0 ? {} : { role: roleNames.length === 1 ? roleNames[0] : roleNames };
  return new SignJWT({ unique_name: userName, ...role })
    .setProtectedHeader({ alg: JWT_ALGORITHM, typ: "JWT" })
    .setNotBefore("0s")
    .setExpirationTime(TOKEN_LIFETIME)
    .setIssuedAt()
    .sign(SIGNING_KEY);
}

export const authenticate: RequestHandler = async (req, _res, next) => {
  await authenticateRequest(req);
  next();
};

export function requireRole(role: string): RequestHandler {
  return async (req, _res, next) => {
    const user = await authenticateRequest(req);
    if (!user.roles.includes(role)) throw new ApiError(403);
    next();
  };
}

export function currentUser(req: Request): CurrentUser {
  if (!req.user) throw unauthorized("Bearer");
  return req.user;
}

async function authenticateRequest(req: Request): Promise<CurrentUser> {
  const token = /^Bearer\s+(\S+)$/i.exec(req.get("authorization") ?? "")?.[1];
  if (!token) throw unauthorized("Bearer");
  let payload;
  try {
    ({ payload } = await jwtVerify(token, SIGNING_KEY, { algorithms: [JWT_ALGORITHM], requiredClaims: ["exp"] }));
  } catch (error) {
    throw unauthorized(invalidTokenChallenge(error, token));
  }
  const { unique_name: userName, role } = payload;
  if (typeof userName !== "string") throw unauthorized('Bearer error="invalid_token"');
  req.user = { userName, roles: role === undefined ? [] : [role].flat().map(String) };
  return req.user;
}

/** The WWW-Authenticate challenge ASP.NET Core's JWT bearer handler sends for these two failures. */
function invalidTokenChallenge(error: unknown, token: string): string {
  if (error instanceof errors.JWSSignatureVerificationFailed) {
    return 'Bearer error="invalid_token", error_description="The signature key was not found"';
  }
  if (error instanceof errors.JWTExpired) {
    const expired = new Date(Number(decodeJwt(token).exp) * 1000);
    const pad = (n: number) => String(n).padStart(2, "0");
    const at = `${pad(expired.getUTCMonth() + 1)}/${pad(expired.getUTCDate())}/${expired.getUTCFullYear()} ${pad(expired.getUTCHours())}:${pad(expired.getUTCMinutes())}:${pad(expired.getUTCSeconds())}`;
    return `Bearer error="invalid_token", error_description="The token expired at '${at}'"`;
  }
  return 'Bearer error="invalid_token"';
}

function derive(password: string, salt: Buffer, iterations: number): Buffer {
  return pbkdf2Sync(password, salt, iterations, 32, "sha512");
}

function unauthorized(challenge: string): ApiError {
  return new ApiError(401, "", { "WWW-Authenticate": challenge });
}
