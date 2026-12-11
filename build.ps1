# Rebuild LightsOut.exe with the .NET Framework compiler included in Windows.
$ErrorActionPreference = 'Stop'

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path $csc)) {
    throw 'Cannot find the .NET Framework csc.exe.'
}

$source = Join-Path $PSScriptRoot 'LightsOut.cs'
$icon = Join-Path $PSScriptRoot 'LightsOut.ico'
$output = Join-Path $PSScriptRoot 'LightsOut.exe'
if (-not (Test-Path $icon)) {
    throw 'Cannot find LightsOut.ico.'
}

$compilerArgs = @(
    '/nologo',
    '/target:winexe',
    '/optimize+',
    '/codepage:65001',
    ('/out:' + $output),
    ('/win32icon:' + $icon),
    '/reference:System.dll',
    '/reference:System.Core.dll',
    '/reference:System.Drawing.dll',
    '/reference:System.Windows.Forms.dll',
    $source
)

& $csc @compilerArgs
if ($LASTEXITCODE -ne 0) {
    throw ('Compilation failed. csc exit code: ' + $LASTEXITCODE)
}
if (-not (Test-Path $output)) {
    throw 'Compilation finished but LightsOut.exe was not found.'
}

$file = Get-Item $output
Write-Host ('Built: ' + $file.FullName)
Write-Host ('Size: ' + [math]::Round($file.Length / 1KB, 1) + ' KB')
