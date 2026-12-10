# Loads the Mindbody sandbox credentials from the environment into .NET user-secrets for src/PublicApi.
# Only the variable and key NAMES live here; the values stay in the environment and the user-secrets store.
$map = [ordered]@{
    'Mindbody:ApiKey'   = 'MINDBODY_API_KEY'
    'Mindbody:SiteId'   = 'MINDBODY_SITE_ID'
    'Mindbody:Username' = 'MINDBODY_USERNAME'
    'Mindbody:Password' = 'MINDBODY_PASSWORD'
}
foreach ($key in $map.Keys) {
    $value = [Environment]::GetEnvironmentVariable($map[$key])
    if ([string]::IsNullOrWhiteSpace($value)) { throw "$($map[$key]) is not set" }
    dotnet user-secrets set $key $value --project $PSScriptRoot | Out-Null
    "set $key"
}
