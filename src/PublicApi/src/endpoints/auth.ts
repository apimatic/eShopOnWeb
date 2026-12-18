import { Router } from "express";
import { z } from "zod";
import type { AppContext } from "../app.js";
import { bind } from "../binding.js";
import { createToken, verifyPassword } from "../security.js";

const AuthenticateRequest = z.object({
  username: z.string(),
  password: z.string(),
});

export function authEndpoints({ users }: AppContext): Router {
  const router = Router();

  router.post("/api/authenticate", async (req, res) => {
    const request = bind(AuthenticateRequest, req.body);
    const response = {
      result: false,
      token: "",
      username: request.username,
      isLockedOut: false,
      isNotAllowed: false,
      requiresTwoFactor: false,
    };
    const user = users.findByUserName(request.username);
    if (user && verifyPassword(request.password, user.passwordHash)) {
      response.result = true;
      response.token = await createToken(user.userName, user.roles);
    }
    res.json(response);
  });

  return router;
}
