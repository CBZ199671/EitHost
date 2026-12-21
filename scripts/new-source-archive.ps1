# Build a source snapshot using explicit public inputs, including the test project.
[CmdletBinding()]
param([string]$OutputDirectory = '')
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$source = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $source 'dist' }
[void][IO.Directory]::CreateDirectory($OutputDirectory)
$stem = 'EitHost-2.0.25-PyEIDORS-1.5.0'
$path = [IO.Path]::GetFullPath((Join-Path $OutputDirectory ($stem + '-Source.zip')))
$seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$items = @()
foreach ($f in Get-Content -Encoding UTF8 -LiteralPath (Join-Path $source 'packaging\public-files.txt')) {
    if (-not $f -or $f.StartsWith('#')) { continue }
    if ($f -match '(^|/)(\.{1,2}|\.git|\.vs|obj|bin|Data|release|dist|\.env)(/|$)|[:\\]|\.(exe|user|sqlite|pfx|h5|pdb)$|/eithost\.reconstruction\.json$' -or -not $seen.Add($f)) {
        throw "Invalid or duplicate source path: $f"
    }
    $file = Get-Item -LiteralPath (Join-Path $source $f) -Force
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        -not $file.FullName.StartsWith($source + '\',[StringComparison]::OrdinalIgnoreCase)) { throw $f }
    $parent = $file.Directory
    while ($parent.FullName -ne $source) {
        if ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw $f }
        $parent = $parent.Parent
    }
    $items += [pscustomobject]@{ File = $file.FullName; ZipPath = "$stem/$f" }
}
if (-not $seen.Contains('src/EitHost.App/EitHost.App.csproj') -or -not $seen.Contains('src/EitHost.Core/EitHost.Core.csproj')) {
    throw 'The public manifest must include both project files.'
}
$zip = [IO.Compression.ZipFile]::Open($path, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($entry in $items) {
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zip, $entry.File, $entry.ZipPath, [IO.Compression.CompressionLevel]::Optimal)
    }
} finally { $zip.Dispose() }
Get-Item -LiteralPath $path | Select-Object Name,Length
