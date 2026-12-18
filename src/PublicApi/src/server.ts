/** Starts the PublicApi: `pnpm start`, on http://127.0.0.1:5099 unless HOST and PORT say otherwise. */
import { createApp } from "./app.js";
import { loadSettings } from "./settings.js";

const settings = loadSettings();
const { app, context } = createApp(settings);
const server = app.listen(settings.PORT, settings.HOST, (error) => {
  if (error) throw error;
  console.log(`eShopOnWeb PublicApi listening on http://${settings.HOST}:${settings.PORT}`);
});

for (const signal of ["SIGINT", "SIGTERM"] as const) {
  process.once(signal, () => server.close(() => context.db.close()));
}
