param(
    [Parameter(Mandatory=$true)][string]$PreviousMsi,
    [Parameter(Mandatory=$true)][string]$CurrentExe
)
$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'The two-display benchmark requires a disposable Windows runner.'
}
$benchDir = Join-Path $env:RUNNER_TEMP ('duet-latency-' + [Guid]::NewGuid().ToString('N'))
[void][System.IO.Directory]::CreateDirectory($benchDir)
$install = Start-Process msiexec.exe -ArgumentList "/a `"$PreviousMsi`" /qn TARGETDIR=`"$benchDir`"" -WindowStyle Hidden -Wait -PassThru
if ($install.ExitCode) { throw "Previous MSI extraction failed with $($install.ExitCode)." }
$oldExe = Get-ChildItem -LiteralPath $benchDir -Filter 'DuetDesk.exe' -Recurse | Select-Object -First 1
if (-not $oldExe) { throw 'Previous application missing from the MSI.' }
$compiler = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$test = Join-Path $benchDir 'DisplayLatency.exe'
$manifest = Join-Path $PSScriptRoot 'app.manifest'
if (!(Test-Path -LiteralPath $manifest)) { $manifest = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\app.manifest' }
& $compiler /nologo /target:exe /platform:x64 /optimize+ /r:System.Windows.Forms.dll /r:System.Drawing.dll "/win32manifest:$manifest" "/out:$test" "$PSScriptRoot\DisplayLatency.cs"
if ($LASTEXITCODE) { throw 'Could not compile pixel observation benchmark.' }
foreach ($app in @($oldExe.FullName,$CurrentExe)) {
    & $test $app
    if ($LASTEXITCODE) { throw 'Screen-to-screen latency benchmark failed.' }
}
