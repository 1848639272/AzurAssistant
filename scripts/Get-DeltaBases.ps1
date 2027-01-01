#requires -Version 7.2
# Select distinct stable versions from the published release index, never from staging directory names.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$History,
    [Parameter(Mandatory)][string]$TargetVersion,
    [Parameter(Mandatory)][long]$BuildNumber
)
$ErrorActionPreference = 'Stop'
if (!(Test-Path -LiteralPath $History -PathType Container)) { return }
$target = [version]($TargetVersion -replace '[-_]?(?:alpha|beta|rc)\d+(?:[_-]\d{8})?$','')
$versions = foreach ($record in Get-ChildItem -LiteralPath $History -Filter 'v*.json' -File) {
    if ($record.BaseName -cnotmatch '^v(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$') { continue }
    $version = $null
    if ([version]::TryParse($record.BaseName.Substring(1), [ref]$version) -and $version -lt $target) {
        [pscustomobject]@{ Version=$version; File=$record }
    }
}
# Pin the window first. A missing archive for one version must not pull in an eighth version.
foreach ($item in ($versions | Sort-Object Version -Descending | Select-Object -First 7)) {
    try {
        $pin = Get-Content -LiteralPath $item.File.FullName -Raw | ConvertFrom-Json
        $tag = $pin.ReleaseId
        $number = 0L
        if ($tag -cnotmatch '^v\d+\.\d+\.\d+\.([1-9]\d*)$' -or
            ![long]::TryParse($Matches[1],[ref]$number) -or $number -ge $BuildNumber -or
            $tag -cne "v$($item.Version).$number" -or $pin.Sha256 -notmatch '^[a-fA-F0-9]{64}$' -or
            $pin.Bytes -le 0 -or ![IO.Path]::IsPathFullyQualified($pin.ReleaseDirectory)) {
            throw 'Invalid release index entry.'
        }
        $release = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($pin.ReleaseDirectory))
        $program = Join-Path (Split-Path $release -Parent) 'program'
        $manifest = Get-Content -LiteralPath (Join-Path $release 'release-manifest.json') -Raw | ConvertFrom-Json
        $app = Get-Content -LiteralPath (Join-Path $program 'release.json') -Raw | ConvertFrom-Json
        foreach ($info in $manifest,$app) {
            if ($info.SchemaVersion -ne 1 -or $info.Product -cne 'AzurAssistant' -or $info.Architecture -cne 'win-x64' -or
                $info.ProductVersion -cne $item.Version.ToString() -or $info.BuildNumber -ne $number -or $info.ReleaseId -cne $tag) {
                throw 'Release identity mismatch.'
            }
        }
        if ($manifest.InstallerFile -cne $pin.InstallerFile -or $manifest.InstallerSha256 -ne $pin.Sha256 -or
            $manifest.InstallerSize -ne $pin.Bytes -or !(Test-Path -LiteralPath (Join-Path $program 'payload-files.txt') -PathType Leaf)) {
            throw 'Release metadata or file inventory mismatch.'
        }
        $program
    } catch {
        Write-Warning "Skipping $($item.File.BaseName) for delta updates. $($_.Exception.Message)"
    }
}
