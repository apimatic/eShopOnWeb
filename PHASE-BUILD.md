# Smoke test: list Maxio plans from eShopOnWeb

Add one endpoint to `src/PublicApi`: `GET /api/plans`, which answers with the plans on the Maxio site as JSON, each with its handle and name. Call Maxio through the TypeScript SDK that comes with the **maxio** plugin, already installed in this session.

Read the Maxio settings from exactly these environment variables, and hard-code none of their values: `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` and `MAXIO_ENVIRONMENT`. They are already set to the sandbox's values. Run the app and call the endpoint to check that it lists the sandbox's plans.

---

## Constraints

- **Secrets never enter the repository.** The app reads the API credentials from the
  environment variables above. Never write their **values** into any file inside this
  repository — not into a `.env` file, not into a launch configuration, a script, a test
  fixture, a comment, or a commit message. Referencing the variable **names** is fine, the
  values are not.
- **You are running headless — there is no one to answer you.** Work until the integration
  is fully complete. Never hand back, never end with a question, and never defer remaining
  work to the user: decide and proceed.

