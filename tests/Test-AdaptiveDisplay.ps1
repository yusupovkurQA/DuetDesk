param(
    [Parameter(Mandatory=$true)][string]$CurrentExe,
    [ValidateSet(0,1,2)][int]$HostScreens=0
)
$ErrorActionPreference = 'Stop'
$exe=(Get-Item -LiteralPath $CurrentExe).FullName
$manifest=Join-Path $PSScriptRoot 'app.manifest'
if (!(Test-Path -LiteralPath $manifest)) { $manifest=Join-Path (Split-Path -Parent $PSScriptRoot) 'src\app.manifest' }
$bin=Join-Path ([IO.Path]::GetTempPath()) ('DuetDesk-Geometry-'+[guid]::NewGuid().ToString('N')+'.exe')
$compiler=Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
try {
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /r:System.Windows.Forms.dll /r:System.Drawing.dll "/win32manifest:$manifest" "/out:$bin" "$PSScriptRoot\AdaptiveDisplayChecks.cs" "$PSScriptRoot\InstalledViewerChecks.cs"
    if ($LASTEXITCODE) { throw 'Adaptive geometry fixture did not compile.' }
    if ($HostScreens) { & $bin $exe $HostScreens } else { & $bin $exe }
    if ($LASTEXITCODE) { throw 'Adaptive geometry fixture failed.' }
} finally {
    if (Test-Path -LiteralPath $bin) { Remove-Item -LiteralPath $bin }
}
