#requires -Version 7.2
# Build one direct upgrade for all supplied program directories. Never include bytes from an old installation.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Program,
    [Parameter(Mandatory)][string[]]$Base,
    [Parameter(Mandatory)][string]$Image,
    [Parameter(Mandatory)][string]$ReleaseDirectory,
    [Parameter(Mandatory)][System.Collections.IDictionary]$Full
)
$ErrorActionPreference = 'Stop'
if ($Base.Count -gt 16) { throw 'Supply at most 16 source releases.' }
$from = foreach ($root in $Base) {
    $release = Get-Content -Raw -LiteralPath (Join-Path $root 'release.json') | ConvertFrom-Json
    if ($release.SchemaVersion -ne 1 -or $release.Product -cne 'AzurAssistant' -or
        $release.Architecture -cne 'win-x64' -or $release.BuildNumber -le 0 -or
        $release.BuildNumber -ge $Full.BuildNumber -or $release.ProductVersion -notmatch '^\d+\.\d+\.\d+(?:[-_]?(?:alpha|beta|rc)\d+(?:[_-]\d{8})?)?$' -or
        $release.ReleaseId -cne "v$($release.ProductVersion).$($release.BuildNumber)") { throw 'Invalid delta source release.' }
    $release.ReleaseId
}
if (@($from | Sort-Object -Unique).Count -ne $Base.Count) { throw 'Duplicate delta source.' }

# The marker is only a search hint for the store-mode compiler. Reuse a range only after matching
# its complete bytes. If the compiler layout changes, unmatched data goes into the ZIP verbatim.
if (-not ('AzurDeltaRanges' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
public sealed class AzurDeltaRanges
{
    private readonly byte[] image;
    private readonly Dictionary<string,List<int>> offsets = new Dictionary<string,List<int>>();
    public AzurDeltaRanges(byte[] image)
    {
        this.image = image;
        var marker = new byte[] { 0x7a, 0x6c, 0x62, 0x1a };
        for (int pos = 0; pos < image.Length - 4096;)
        {
            int skip = image.AsSpan(pos).IndexOf(marker);
            if (skip < 0) break;
            pos += skip + marker.Length;
            if (pos > image.Length - 4096) break;
            string key = Convert.ToHexString(SHA256.HashData(image.AsSpan(pos,4096)));
            if (!offsets.TryGetValue(key, out var list)) offsets[key] = list = new List<int>();
            list.Add(pos);
        }
    }
    public int[] Find(byte[] bytes)
    {
        var found = new List<int>();
        var key = Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0,4096)));
        if (offsets.TryGetValue(key, out var list))
            foreach (var pos in list)
                if (bytes.Length <= image.Length - pos && image.AsSpan(pos,bytes.Length).SequenceEqual(bytes))
                    found.Add(pos);
        return found.ToArray();
    }
}
'@
}
$bytes = [IO.File]::ReadAllBytes($Image)
$ranges = [AzurDeltaRanges]::new($bytes)
$available = @{}
foreach ($relative in [IO.File]::ReadAllLines((Join-Path $Program 'payload-files.txt'))) {
    $path = Join-Path $Program $relative
    $file = Get-Item -LiteralPath $path
    if ($file.Length -lt 4096) { continue }
    $blob = [IO.File]::ReadAllBytes($path)
    $positions = $ranges.Find($blob)
    if (!$positions.Length) { continue }
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($blob))
    $same = $true
    foreach ($root in $Base) {
        $old = Join-Path $root $relative
        if (!(Test-Path -LiteralPath $old -PathType Leaf) -or (Get-FileHash -LiteralPath $old).Hash -ne $hash) {
            $same = $false
            break
        }
    }
    if (!$same) { continue }
    foreach ($pos in $positions) {
        $available[$pos] = [ordered]@{ Offset=$pos; Path=$relative.Replace('\','/'); Length=$blob.Length; Sha256=$hash }
    }
}
$end = 0
$blocks = @(foreach ($pos in ($available.Keys | Sort-Object)) {
    if ($pos -lt $end) { continue }
    $available[$pos]
    $end = $pos + $available[$pos].Length
})
if (!$blocks.Count -or $blocks.Count -gt 8192) { Write-Warning 'No suitable file ranges. Publishing full installer only.'; return }
$name = $Full.InstallerFile.Replace('-setup.exe','-delta.zip')
$recipe = [ordered]@{
    Format=1; Target=$Full.ReleaseId; FullSha256=$Full.InstallerSha256; From=@($from)
    ImageSize=$bytes.Length; ImageSha256=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
    Blocks=$blocks
}
$destination = Join-Path $ReleaseDirectory $name
$zip = [IO.Compression.ZipFile]::Open($destination,[IO.Compression.ZipArchiveMode]::Create)
try {
    $json = [Text.Encoding]::UTF8.GetBytes(($recipe | ConvertTo-Json -Depth 6 -Compress))
    if ($json.Length -gt 4000000) { throw 'Recipe too large.' }
    $stream = $zip.CreateEntry('recipe.json').Open()
    try { $stream.Write($json,0,$json.Length) } finally { $stream.Dispose() }
    $stream = $zip.CreateEntry('data.bin').Open()
    try {
        $start = 0
        foreach ($block in $blocks) {
            $stream.Write($bytes,$start,($block.Offset - $start))
            $start = $block.Offset + $block.Length
        }
        $stream.Write($bytes,$start,($bytes.Length - $start))
    } finally { $stream.Dispose() }
} finally { $zip.Dispose() }
$size = (Get-Item -LiteralPath $destination).Length
if ($size -ge $Full.InstallerSize) {
    [IO.File]::Delete($destination)
    Write-Warning 'Delta does not reduce download size. Publishing full installer only.'
    return
}
[ordered]@{ Format=1; From=@($from); File=$name; Size=$size; Sha256=(Get-FileHash -LiteralPath $destination).Hash.ToLowerInvariant() }
