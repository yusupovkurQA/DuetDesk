# The test-only VAIO is a second, independent render adapter on an ephemeral
# hosted machine. It is not downloaded by DuetDesk or included in its package.
param([Parameter(Mandatory=$true)][string]$CurrentExe)
$ErrorActionPreference='Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows' -or $env:GITHUB_ACTIONS -ne 'true') {
    throw 'The playback and capture test requires a disposable hosted Windows machine.'
}
$release=(Get-Item -LiteralPath $CurrentExe).FullName
$work=[IO.Directory]::CreateDirectory((Join-Path $env:RUNNER_TEMP ('duet-loopback-'+[guid]::NewGuid().ToString('N')))).FullName
$compiler=Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$test=Join-Path $work 'LoopbackEndpointChecks.exe'
$reference=Join-Path $work 'NAudio.dll'
if (!(Test-Path -LiteralPath (Join-Path $env:RUNNER_TEMP 'DuetAudioReference\AudioReference.dll')) -or
    !(Test-Path -LiteralPath (Join-Path $env:RUNNER_TEMP 'DuetAudioReference\NAudio.dll'))) {
    & (Join-Path $PSScriptRoot 'Test-AudioDevices.ps1') -ReferenceOnly
}
Copy-Item -LiteralPath (Join-Path $env:RUNNER_TEMP 'DuetAudioReference\NAudio.dll') -Destination $reference
& $compiler /nologo /target:exe /platform:x64 /optimize+ "/r:$reference" "/out:$test" "$PSScriptRoot\LoopbackEndpointChecks.cs"
if($LASTEXITCODE){throw 'Windows loopback fixture failed to compile.'}
foreach ($service in 'AudioEndpointBuilder','Audiosrv') {
    Set-Service $service -StartupType Manual
    Start-Service $service
}
$zip=Join-Path $work 'VoicemeeterSetup_v1130.zip'
Invoke-WebRequest -UseBasicParsing 'https://download.vb-audio.com/Download_CABLE/VoicemeeterSetup_v1130.zip' -OutFile $zip
if ((Get-FileHash $zip).Hash -ne '75E797B24DD851F487C733F83CDAB49F26AAA3D828DA054B7AB31B56A1165ACF') {
    throw 'Unexpected Voicemeeter manufacturer archive.'
}
$unpacked=Join-Path $work 'vendor'
Expand-Archive -LiteralPath $zip -DestinationPath $unpacked
$setup=Get-ChildItem -LiteralPath $unpacked -Filter voicemeetersetup.exe -Recurse | Select-Object -First 1
$signature=Get-AuthenticodeSignature -LiteralPath $setup.FullName
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'BUREL VINCENT') {
    throw 'Voicemeeter setup publisher validation failed.'
}
# The manufacturer documents -i (install) and -h (hidden) for the standalone VAIO setup.
$install=Start-Process -FilePath $setup.FullName -ArgumentList '-i -h' -WindowStyle Hidden -PassThru
$limit=[DateTime]::UtcNow.AddSeconds(100)
$prefix='SWD\MMDEVAPI\'
do {
    $render=Get-PnpDevice -Class AudioEndpoint -PresentOnly -ErrorAction SilentlyContinue | Where-Object {
        $_.Status -eq 'OK' -and $_.InstanceId.StartsWith($prefix+'{0.0.0.',[StringComparison]::OrdinalIgnoreCase) -and $_.FriendlyName -match 'Voicemeeter'
    } | Sort-Object @{Expression={if ($_.FriendlyName -match '^Voicemeeter Input\b') {0} else {1}}},FriendlyName | Select-Object -First 1
    if (!$render) {Start-Sleep -Seconds 2}
} while (!$render -and [DateTime]::UtcNow -lt $limit)
if (!$render) {
    Get-PnpDevice -PresentOnly -Class Media,AudioEndpoint -ErrorAction SilentlyContinue | Format-Table Status,FriendlyName
    throw "Manufacturer setup did not provide an active VAIO output. Installer exited=$($install.HasExited)."
}
$driver=Get-CimInstance Win32_PnPSignedDriver | Where-Object {$_.DeviceName -match 'Voicemeeter' -and $_.IsSigned} | Select-Object -First 1
if (!$driver) {throw 'Expected a Windows-verified signed VAIO driver.'}
Write-Host "Loopback test output $($render.FriendlyName) driver $($driver.DriverVersion) signed by $($driver.Signer)."
& $test $release $render.InstanceId.Substring($prefix.Length) (Join-Path $PSScriptRoot 'Test-AudioSession.ps1') $render.FriendlyName
if ($LASTEXITCODE){throw 'Actual Windows loopback signal verification failed.'}
