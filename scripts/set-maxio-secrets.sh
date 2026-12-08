#!/usr/bin/env bash
# Loads the Maxio sandbox settings from the environment into .NET user-secrets for src/PublicApi.
# Reads MAXIO_API_KEY, MAXIO_SITE_SUBDOMAIN, MAXIO_ENVIRONMENT (and optionally MAXIO_BASE_URL); stores no value in the repo.
set -euo pipefail
cd "$(dirname "$0")/../src/PublicApi"
dotnet user-secrets set "Maxio:ApiKey" "${MAXIO_API_KEY:?MAXIO_API_KEY is not set}" > /dev/null
dotnet user-secrets set "Maxio:Subdomain" "${MAXIO_SITE_SUBDOMAIN:?MAXIO_SITE_SUBDOMAIN is not set}" > /dev/null
dotnet user-secrets set "Maxio:Environment" "${MAXIO_ENVIRONMENT:?MAXIO_ENVIRONMENT is not set}" > /dev/null
if [ -n "${MAXIO_BASE_URL:-}" ]; then dotnet user-secrets set "Maxio:BaseUrl" "$MAXIO_BASE_URL" > /dev/null; fi
echo "Maxio user-secrets set."
