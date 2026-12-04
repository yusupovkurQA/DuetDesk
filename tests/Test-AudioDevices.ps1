# Install the manufacturer's unmodified test endpoint on a disposable GitHub runner.
# The cable package is downloaded directly for the test and is never part of the MSI.
param([string]$CurrentExe,[switch]$ExistingCable,[switch]$ReferenceOnly)
$ErrorActionPreference='Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows' -or $env:GITHUB_ACTIONS -ne 'true') {
    throw 'Audio endpoint fixtures require a disposable hosted Windows machine.'
}
$work=Join-Path $env:RUNNER_TEMP ('duet-audio-'+[guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
$compiler=Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$reference=Join-Path $env:RUNNER_TEMP 'DuetAudioReference'
[void][IO.Directory]::CreateDirectory($reference)
$nupkg=Join-Path $work 'naudio.zip'
Invoke-WebRequest -UseBasicParsing 'https://api.nuget.org/v3-flatcontainer/naudio/1.10.0/naudio.1.10.0.nupkg' -OutFile $nupkg
if ((Get-FileHash $nupkg).Hash -ne 'E4A80EED41DAD794695F9C114432DE4667D20BDFA80825AA94D159708CF29217') {
    throw 'Unexpected reference audio library.'
}
Expand-Archive -LiteralPath $nupkg -DestinationPath (Join-Path $work 'naudio')
$library=Join-Path $reference 'NAudio.dll'
Copy-Item -LiteralPath (Join-Path $work 'naudio\lib\net35\NAudio.dll') -Destination $library -Force
& $compiler /nologo /target:library /platform:x64 /optimize+ "/r:$library" ("/out:"+(Join-Path $reference 'AudioReference.dll')) "$PSScriptRoot\AudioReference.cs"
if($LASTEXITCODE){throw 'Independent WASAPI client did not compile.'}
if ($ReferenceOnly) {return}
$test=Join-Path $work 'AudioEndpointChecks.exe'
& $compiler /nologo /target:exe /platform:x64 /optimize+ /r:System.Windows.Forms.dll "/out:$test" "$PSScriptRoot\AudioEndpointChecks.cs"
if($LASTEXITCODE){throw 'Audio endpoint fixture failed to compile.'}
foreach($service in 'AudioEndpointBuilder','Audiosrv') {
    Set-Service $service -StartupType Manual
    Start-Service $service
}
if (!$ExistingCable) {
    if ($CurrentExe) {
        & $test no-cable (Get-Item $CurrentExe).FullName
        if ($LASTEXITCODE) {throw 'Missing cable was not handled correctly.'}
    }
    $zip=Join-Path $work 'VBCABLE_Driver_Pack46.zip'
    $uri='https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip'
    Invoke-WebRequest -UseBasicParsing $uri -OutFile $zip
    if ((Get-FileHash $zip).Hash -ne 'BC44E8974191A5A2427D6C979E2DAB08DBB09925F3F435DFA2F0BA3E45B6EB90') {
        throw 'Unexpected official cable package.'
    }
    $driver=Join-Path $work 'manufacturer'
    Expand-Archive -LiteralPath $zip -DestinationPath $driver
    $inf=Get-ChildItem $driver -Recurse -Filter 'vbMmeCable64_win10.inf' | Select-Object -First 1
    $signature=Get-AuthenticodeSignature -LiteralPath (Join-Path $inf.DirectoryName 'vbaudio_cable64_win10.cat')
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notlike '*Microsoft Windows Hardware Compatibility Publisher*') {
        throw "Invalid manufacturer driver catalog: $($signature.Status)"
    }
    # The signed vendor GUI paints its own buttons. Register this exact root-enumerated
    # test device on the disposable machine using the same PnP utility as display QA.
    $devZip=Join-Path $work 'usbmmidd_v2.zip'
    Invoke-WebRequest -UseBasicParsing 'https://www.amyuni.com/downloads/usbmmidd_v2.zip' -OutFile $devZip
    if ((Get-FileHash $devZip).Hash -ne '629B51E9944762BAE73948171C65D09A79595CF4C771A82EBC003FBBA5B24F51') {
        throw 'Unexpected PnP tool package.'
    }
    $devExtract=Join-Path $work 'pnputil-fixture'
    Expand-Archive -LiteralPath $devZip -DestinationPath $devExtract
    $tool=Get-ChildItem $devExtract -Recurse -Filter deviceinstaller64.exe | Select-Object -First 1
    Push-Location -LiteralPath $inf.DirectoryName
    try { & $tool.FullName install $inf.Name VBAudioVACWDM; if($LASTEXITCODE -notin 0,1){throw "PnP registration returned $LASTEXITCODE"} }
    finally { Pop-Location }
}
Write-Host "Hosted audio test session id=$((Get-Process -Id $PID).SessionId) name=$env:SESSIONNAME"
foreach ($key in @('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone',
                    'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone',
                    'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone\NonPackaged')) {
    $previous=(Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue).Value
    Write-Host "Disposable VM recording permission: $key previously '$previous'"
    [void](New-Item -Path $key -Force)
    [void](New-ItemProperty -LiteralPath $key -Name Value -PropertyType String -Value Allow -Force)
}
$consent=Get-Service -Name camsvc -ErrorAction SilentlyContinue
if ($consent) {
    if ($consent.StartType -eq 'Disabled') {Set-Service camsvc -StartupType Manual}
    Start-Service camsvc
}
Restart-Service Audiosrv -Force
Get-Service AudioEndpointBuilder,Audiosrv,camsvc -ErrorAction SilentlyContinue | Select-Object Name,Status | Format-Table | Out-Host
Get-PnpDevice -Class Media,AudioEndpoint -PresentOnly | Select-Object Class,FriendlyName,Status,Problem | Format-Table | Out-Host
if ($CurrentExe) { & $test devices (Get-Item $CurrentExe).FullName }
else { & $test devices }
if($LASTEXITCODE){throw 'Audio endpoint signal verification failed.'}
if ($CurrentExe) {
    & (Join-Path $PSScriptRoot 'Test-AudioSession.ps1') -CurrentExe $CurrentExe
    & (Join-Path $PSScriptRoot 'Test-AudioSession.ps1') -CurrentExe $CurrentExe -Cable
    $cable=@(Get-PnpDevice -Class Media -PresentOnly | Where-Object {
        $_.FriendlyName -eq 'VB-Audio Virtual Cable' -and $_.InstanceId -like 'ROOT\MEDIA\*' -and
        @( (Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName 'DEVPKEY_Device_HardwareIds').Data ) -contains 'VBAudioVACWDM'
    })
    if ($cable.Count -ne 1){throw 'Expected one positively identified test cable.'}
    $prefix='SWD\MMDEVAPI\'
    $recording=@(Get-PnpDevice -Class AudioEndpoint -PresentOnly | Where-Object {
        $_.InstanceId.StartsWith($prefix+'{0.0.1.',[StringComparison]::OrdinalIgnoreCase) -and
        (Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName 'DEVPKEY_Device_Parent').Data -eq $cable[0].InstanceId
    })
    if($recording.Count -ne 1){throw 'Expected one capture endpoint attached to the signed cable.'}
    $env:DUET_TEST_RECORDING_ID=$recording[0].InstanceId.Substring($prefix.Length)
    try { & (Join-Path $PSScriptRoot 'Test-AudioSession.ps1') -CurrentExe $CurrentExe -EndpointToggle }
    finally { Remove-Item Env:\DUET_TEST_RECORDING_ID }
}
