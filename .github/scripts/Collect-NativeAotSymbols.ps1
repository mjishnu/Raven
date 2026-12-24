[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $PublishPath,

    [Parameter(Mandatory)]
    [string] $OutputPath
)

$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Path $OutputPath -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $PublishPath 'Raven.pdb') -Destination $OutputPath

# PublishNativeAotUpdater deliberately copies only its EXE into the app publish.
$updaterSymbols = @(Get-ChildItem -Path './Raven/obj' -Filter 'Raven.Updater.pdb' -Recurse -File |
    Where-Object { $_.Directory.Name -eq 'updater-aot' })
if ($updaterSymbols.Count -ne 1) {
    throw "Expected one native updater PDB, found $($updaterSymbols.Count)."
}
Copy-Item -LiteralPath $updaterSymbols[0].FullName -Destination $OutputPath
