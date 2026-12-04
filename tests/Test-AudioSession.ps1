param([Parameter(Mandatory=$true)][string]$CurrentExe,[switch]$Cable,[string]$Loopback,[switch]$EndpointToggle)
$ErrorActionPreference='Stop'
$file=(Get-Item -LiteralPath $CurrentExe).FullName
$compiler=Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$test=Join-Path ([IO.Path]::GetTempPath()) ('DuetDeskSound-'+[guid]::NewGuid().ToString('N')+'.exe')
$manifest=Join-Path $PSScriptRoot 'app.manifest'
if (!(Test-Path -LiteralPath $manifest)) { $manifest=Join-Path (Split-Path -Parent $PSScriptRoot) 'src\app.manifest' }
try {
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /r:System.Windows.Forms.dll /r:System.Drawing.dll /main:AudioSessionChecks "/win32manifest:$manifest" "/out:$test" "$PSScriptRoot\AudioSessionChecks.cs" "$PSScriptRoot\AudioEndpointChecks.cs" "$PSScriptRoot\InstalledViewerChecks.cs"
    if($LASTEXITCODE){throw 'Audio session fixture failed to compile.'}
    if ($EndpointToggle) { & $test $file endpoint-toggle }
    elseif ($Loopback) { & $test $file loopback $Loopback }
    elseif ($Cable) { & $test $file cable } else { & $test $file }
    if($LASTEXITCODE){throw 'Audio session fixture failed.'}
} finally {
    if(Test-Path -LiteralPath $test){Remove-Item -LiteralPath $test}
}
