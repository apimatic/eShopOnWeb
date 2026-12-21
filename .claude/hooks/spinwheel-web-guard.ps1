# PreToolUse hook: deny WebSearch/WebFetch calls whose query/URL touches Spinwheel or the
# host its docs are served from. All other lookups (ASP.NET, EF Core, ...) pass through.
#
# SPINWHEEL VARIANT (2026-12-21, branch br/spinwheel-calibration). Both arms of the Spinwheel
# experiment get this same file, so tool policy is identical between them: the docs-MCP arm's
# only Spinwheel documentation is its MCP server, and the plugin arm's is the plugin. Without
# the guard either arm could WebFetch docs.spinwheel.io directly and the comparison would no
# longer be "docs MCP against Context Plugin". Keyword filtering is best-effort; the
# transcript audit is the backstop.
#
# Deliberately NOT blocked: calls to the Spinwheel sandbox API through Bash/curl or the app.
# Testing against the sandbox is part of the task for every arm; this guard closes only the
# WebFetch/WebSearch documentation channel.

$raw = [Console]::In.ReadToEnd()
try { $evt = $raw | ConvertFrom-Json } catch { exit 0 }

if ($evt.tool_name -ne 'WebSearch' -and $evt.tool_name -ne 'WebFetch') { exit 0 }

$parts = @()
if ($evt.tool_input.query)  { $parts += [string]$evt.tool_input.query }
if ($evt.tool_input.url)    { $parts += [string]$evt.tool_input.url }
if ($evt.tool_input.prompt) { $parts += [string]$evt.tool_input.prompt }
$text = $parts -join ' '

$blocklist = 'spinwheel|mintlify|readme\.io|readme\.com'

if ($text -match $blocklist) {
    $decision = @{
        hookSpecificOutput = @{
            hookEventName            = 'PreToolUse'
            permissionDecision       = 'deny'
            permissionDecisionReason = 'Spinwheel-related web lookups are not permitted in this workspace. Use only the knowledge sources provided inside the workspace.'
        }
    }
    Write-Output ($decision | ConvertTo-Json -Depth 5 -Compress)
}
exit 0
