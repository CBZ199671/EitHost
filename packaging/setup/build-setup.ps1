[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$Iscc = 'ISCC.exe'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$compiler = (Get-Command $Iscc -CommandType Application -ErrorAction Stop).Source
$zip = (Get-Item -LiteralPath $Archive -ErrorAction Stop).FullName
$outDir = [IO.Path]::GetFullPath($OutputDirectory)
$target = Join-Path $outDir 'EitHost-2.0.25-PyEIDORS-1.5.0-Windows-x64-Setup.exe'
if (Test-Path -LiteralPath $target) { throw 'Select an empty output path for the new installer.' }
$null = [IO.Directory]::CreateDirectory($outDir)
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$stage = [IO.Path]::Combine($temp, ('eitsetup-' + [guid]::NewGuid().ToString('N').Substring(0,12)))
if (Test-Path -LiteralPath $stage) { throw 'Staging folder exists.' }
$payload = Join-Path $stage 'EitHost-Windows-x64'
$prefix = 'EitHost-Windows-x64/'
$maxRelative = 0
$archiveFile = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    foreach ($entry in $archiveFile.Entries) {
        $key = $entry.FullName.Replace('\','/')
        if (-not $key.StartsWith($prefix, [StringComparison]::Ordinal) -or
            $key -match '(^|/)(\.{1,2}|\.git|\.venv|\.env|__pycache__)(/|$)|:|\.pdb$|\.sqlite|/eithost\.reconstruction\.json$|\.pfx$|\.pem$') {
            throw "Unsafe or non-release ZIP entry: $key"
        }
        $name = $key.Substring($prefix.Length)
        if ($name -match '^(Data|results|outputs|logs|planning|tmp)/') { throw "Unexpected app data: $key" }
        $maxRelative = [Math]::Max($maxRelative, $name.Length)
    }
} finally { $archiveFile.Dispose() }
try {
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $stage)
    foreach ($file in @('EitHost.App.exe', 'VERSION.json', 'LICENSE')) {
        if (-not (Test-Path -LiteralPath (Join-Path $payload $file) -PathType Leaf)) { throw "Incomplete release: $file" }
    }
    $metadata = Get-Content -Raw -LiteralPath (Join-Path $payload 'VERSION.json') | ConvertFrom-Json
    if ($metadata.Version -ne '2.0.25' -or $metadata.Runtime -ne 'win-x64') { throw 'Incorrect GUI release.' }
    $maxRoot = [Math]::Min(150, 238 - $maxRelative)
    if ($maxRoot -lt 65) { throw "Archive needs shorter file names." }
    $argsList = @('/Q', "/DPayload=$payload", "/DSetupOutput=$outDir", "/DMaxRoot=$maxRoot")
    $argsList += "/DSetupIcon=$PSScriptRoot\..\..\src\EitHost.App\Assets\EitHost.ico"
    & $compiler @argsList (Join-Path $PSScriptRoot 'setup.iss')
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $target -PathType Leaf)) { throw 'Setup compilation failed.' }
    Get-Item -LiteralPath $target | Select-Object Name, Length
} finally {
    if (Test-Path -LiteralPath $stage) {
        $real = (Get-Item -LiteralPath $stage -Force).FullName
        if ($real -ne $stage -or (Split-Path -Parent $real) -ne $temp -or
            (Split-Path -Leaf $real) -notmatch '^eitsetup-[0-9a-f]{12}$') { throw 'Unexpected build staging path.' }
        Remove-Item -LiteralPath $real -Force -Recurse
    }
}
