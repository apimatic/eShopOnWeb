/** Starts the PublicApi: `pnpm start`, on http://127.0.0.1:5099 unless HOST and PORT say otherwise. */
import { createApp } from "./app.js";

const host = process.env["HOST"] || "127.0.0.1";
const port = Number(process.env["PORT"] || 5099);

const { app, context } = createApp();
const server = app.listen(port, host, (error) => {
  if (error) throw error;
  console.log(`eShopOnWeb PublicApi listening on http://${host}:${port}`);
});

for (const signal of ["SIGINT", "SIGTERM"] as const) {
  process.once(signal, () => server.close(() => context.db.close()));
}
