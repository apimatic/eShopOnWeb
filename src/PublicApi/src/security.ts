/**
 * Passwords, the JWT that POST /api/authenticate issues, and the caller's identity and roles from that token.
 *
 * A route that needs a signed-in caller adds the `authenticate` middleware, and one for staff adds
 * `requireRole(ADMINISTRATORS)`; the handler then reads the caller from `currentUser(req).userName`.
 */
import { pbkdf2Sync, randomBytes, timingSafeEqual } from "node:crypto";
import type { Request, RequestHandler } from "express";
import { jwtVerify, SignJWT } from "jose";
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

export function createToken(userName: string, roles: string[]): Promise<string> {
  return new SignJWT({ role: [...roles].sort() })
    .setProtectedHeader({ alg: JWT_ALGORITHM })
    .setSubject(userName)
    .setIssuedAt()
    .setExpirationTime(TOKEN_LIFETIME)
    .sign(SIGNING_KEY);
}

export const authenticate: RequestHandler = async (req, _res, next) => {
  await authenticateRequest(req);
  next();
};

export function requireRole(role: string): RequestHandler {
  return async (req, _res, next) => {
    const user = await authenticateRequest(req);
    if (!user.roles.includes(role)) throw new ApiError(403, `This needs the ${role} role.`);
    next();
  };
}

export function currentUser(req: Request): CurrentUser {
  if (!req.user) throw unauthorized("Sign in first, and send the token from POST /api/authenticate as a Bearer token.");
  return req.user;
}

async function authenticateRequest(req: Request): Promise<CurrentUser> {
  const token = /^Bearer\s+(\S+)$/i.exec(req.get("authorization") ?? "")?.[1];
  if (!token) throw unauthorized("Sign in first, and send the token from POST /api/authenticate as a Bearer token.");
  try {
    const { payload } = await jwtVerify(token, SIGNING_KEY, {
      algorithms: [JWT_ALGORITHM],
      requiredClaims: ["sub", "exp"],
    });
    req.user = { userName: payload.sub!, roles: Array.isArray(payload["role"]) ? payload["role"].map(String) : [] };
    return req.user;
  } catch {
    throw unauthorized("The bearer token is not valid, or it has expired.");
  }
}

function derive(password: string, salt: Buffer, iterations: number): Buffer {
  return pbkdf2Sync(password, salt, iterations, 32, "sha512");
}

function unauthorized(message: string): ApiError {
  return new ApiError(401, message, { "WWW-Authenticate": "Bearer" });
}
