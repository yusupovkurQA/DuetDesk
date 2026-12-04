# Install the manufacturer's unmodified test endpoint on a disposable GitHub runner.
# The cable package is downloaded directly for the test and is never part of the MSI.
param([string]$CurrentExe)
$ErrorActionPreference='Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows' -or $env:GITHUB_ACTIONS -ne 'true') {
    throw 'Audio endpoint fixtures require a disposable hosted Windows machine.'
}
$work=Join-Path $env:RUNNER_TEMP ('duet-audio-'+[guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
$compiler=Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$test=Join-Path $work 'AudioEndpointChecks.exe'
& $compiler /nologo /target:exe /platform:x64 /optimize+ /r:System.Windows.Forms.dll "/out:$test" "$PSScriptRoot\AudioEndpointChecks.cs"
if($LASTEXITCODE){throw 'Audio endpoint fixture failed to compile.'}
foreach($service in 'AudioEndpointBuilder','Audiosrv') {
    Set-Service $service -StartupType Manual
    Start-Service $service
}
$zip=Join-Path $work 'VBCABLE_Driver_Pack46.zip'
$uri='https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip'
Invoke-WebRequest -UseBasicParsing $uri -OutFile $zip
if ((Get-FileHash $zip).Hash -ne 'BC44E8974191A5A2427D6C979E2DAB08DBB09925F3F435DFA2F0BA3E45B6EB90') {
    throw 'Unexpected official cable package.'
}
$driver=Join-Path $work 'manufacturer'
Expand-Archive -LiteralPath $zip -DestinationPath $driver
$setup=Get-ChildItem $driver -Recurse -Filter 'VBCABLE_Setup_x64.exe' | Select-Object -First 1
$signature=Get-AuthenticodeSignature -LiteralPath $setup.FullName
if ($signature.Status -ne 'Valid') {throw "Invalid manufacturer setup signature: $($signature.Status)"}
& $test setup $setup.FullName
if($LASTEXITCODE){throw 'The vendor setup did not create an audio endpoint on the disposable VM.'}
if ($CurrentExe) { & $test devices (Get-Item $CurrentExe).FullName }
else { & $test devices }
if($LASTEXITCODE){throw 'Audio endpoint signal verification failed.'}
