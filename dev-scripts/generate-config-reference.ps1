#Requires -Version 7.0
# Retired: regenerating the configuration reference and its three sibling projections is `dev-scripts/regen.ps1 config-reference`, which reads the
# row from projections.json. This name still forwards there, past the 0.43.0
# window it was given.
Write-Host "generate-*.ps1 is retired: running dev-scripts/regen.ps1 config-reference" -ForegroundColor Yellow
& "$PSScriptRoot/regen.ps1" config-reference
exit $LASTEXITCODE
