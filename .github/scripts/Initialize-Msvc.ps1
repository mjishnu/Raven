[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('x64', 'x86', 'arm64')]
    [string] $Architecture
)

$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vsPath = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($vsPath)) {
    throw 'Visual Studio with the C++ build tools was not found.'
}

$originalEnvironment = @{}
Get-ChildItem Env: | ForEach-Object { $originalEnvironment[$_.Name] = $_.Value }

# Use Microsoft's installed developer shell instead of a third-party action.
$targetArch = if ($Architecture -eq 'x64') { 'amd64' } else { $Architecture }
$launchDevShell = Join-Path $vsPath 'Common7\Tools\Launch-VsDevShell.ps1'
& $launchDevShell -Arch $targetArch -HostArch amd64 -SkipAutomaticLocation

if (-not (Get-Command link.exe -ErrorAction SilentlyContinue)) {
    throw "The MSVC linker for $Architecture was not found."
}

# GitHub starts each step in a new process; retain only the shell's env changes.
if ($env:GITHUB_ENV) {
    Get-ChildItem Env: | Where-Object {
        $_.Name -notmatch '^(GITHUB_|RUNNER_|NODE_OPTIONS$)' -and
        $originalEnvironment[$_.Name] -cne $_.Value
    } | ForEach-Object {
        "$($_.Name)=$($_.Value)" | Out-File -FilePath $env:GITHUB_ENV -Encoding utf8 -Append
    }
}
