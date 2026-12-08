#!/usr/bin/env bash
# Loads the Maxio sandbox settings from the environment into .NET user-secrets (values never touch the repo).
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet user-secrets set "Maxio:ApiKey" "${MAXIO_API_KEY:?MAXIO_API_KEY is not set}" --project src/PublicApi >/dev/null
dotnet user-secrets set "Maxio:Subdomain" "${MAXIO_SITE_SUBDOMAIN:?MAXIO_SITE_SUBDOMAIN is not set}" --project src/PublicApi >/dev/null
dotnet user-secrets set "Maxio:Environment" "${MAXIO_ENVIRONMENT:?MAXIO_ENVIRONMENT is not set}" --project src/PublicApi >/dev/null
echo "Maxio user-secrets loaded."
