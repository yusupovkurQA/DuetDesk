param([Parameter(Mandatory=$true)][string]$CurrentExe)
$ErrorActionPreference='Stop'
$file=(Get-Item -LiteralPath $CurrentExe).FullName
$compiler=Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$test=Join-Path ([IO.Path]::GetTempPath()) ('DuetDesk-detail-'+[guid]::NewGuid().ToString('N')+'.exe')
try {
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /r:System.Drawing.dll "/out:$test" "$PSScriptRoot\DisplayDetailChecks.cs"
    if ($LASTEXITCODE) {throw 'Could not compile display fidelity check.'}
    & $test $file
    if ($LASTEXITCODE) {throw 'Desktop pixel fidelity check failed.'}
} finally {
    if(Test-Path -LiteralPath $test) {Remove-Item -LiteralPath $test}
}
