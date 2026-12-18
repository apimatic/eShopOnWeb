import { readUserSecrets, writeUserSecrets } from "./user-secrets.js";

const USAGE = `Manages the user-secrets store, kept outside the repository (see src/user-secrets.ts).

Usage: pnpm user-secrets <command>
  set <key> --from-env <VARIABLE>   set a secret to an environment variable's value
  set <key> <value>                 set a secret (pnpm prints the command, value included)
  list                              list the secrets' keys; values are not printed
  remove <key>                      remove a secret
  clear                             remove every secret

Example: pnpm user-secrets set Maxio:ApiKey --from-env MAXIO_API_KEY`;

const [command, key, ...rest] = process.argv.slice(2);
const secrets = readUserSecrets();

function valueToSet(): string {
  if (rest[0] !== "--from-env") return rest[0] ?? fail("set needs a value, or --from-env <VARIABLE>.");
  const variable = rest[1] ?? fail("--from-env needs the name of an environment variable.");
  return process.env[variable] || fail(`The environment variable ${variable} is not set.`);
}

function fail(message: string): never {
  console.error(`${message}\n\n${USAGE}`);
  process.exit(1);
}

if (command === "list") {
  for (const name of Object.keys(secrets)) console.log(`${name} = ******`);
} else if (command === "set" && key) {
  secrets[key] = valueToSet();
  console.log(`Saved to ${writeUserSecrets(secrets)}`);
} else if (command === "remove" && key) {
  delete secrets[key];
  console.log(`Saved to ${writeUserSecrets(secrets)}`);
} else if (command === "clear") {
  console.log(`Saved to ${writeUserSecrets({})}`);
} else if (command === undefined || command === "--help") {
  console.log(USAGE);
} else {
  fail(`Unknown command: ${command}`);
}
