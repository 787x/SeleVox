param([string]$Event, [string]$Base, [string]$Head)
# Unknown ranges (including force-pushed commits missing locally) require full CI.
if ($Event -notin 'push', 'pull_request' -or $Base -notmatch '^[a-f0-9]{40}$' -or
    $Head -notmatch '^[a-f0-9]{40}$' -or $Base -eq ('0' * 40)) { return $false }

$range = if ($Event -eq 'pull_request') { "$Base...$Head" } else { "$Base..$Head" }
$paths = @(git -c core.quotePath=false diff --no-renames --name-only $range --)
if ($LASTEXITCODE -ne 0) {
    $global:LASTEXITCODE = 0
    return $false
}
return $paths.Count -gt 0 -and !($paths -cnotmatch '^(?:[^/]+|(?:docs|verification)/.+)\.[mM][dD]$')
