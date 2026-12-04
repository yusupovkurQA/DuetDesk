param(
    [Parameter(Mandatory=$true)][string]$PreviousMsi,
    [Parameter(Mandatory=$true)][string]$NewMsi,
    [string]$PreviousVersion = '1.0.0',
    [string]$NewVersion = '1.1.0'
)
$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows') {
    throw 'This machine-wide upgrade check requires a disposable Windows runner.'
}
function InstalledProduct {
    @(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
        Where-Object { $_.DisplayName -eq 'DuetDesk' })
}
function RunInstaller([string]$action, [string]$package) {
    $log = Join-Path $env:RUNNER_TEMP ("duet-upgrade-" + [Guid]::NewGuid().ToString('N') + '.log')
    $argText = "$action `"$package`" /qn /norestart /l*v `"$log`""
    $p = Start-Process msiexec.exe -ArgumentList $argText -WindowStyle Hidden -PassThru -Wait
    try { if ($p.ExitCode -notin 0,3010) { throw "Windows Installer returned $($p.ExitCode)." } }
    finally { $p.Dispose() }
}
$previousPath=(Get-Item -LiteralPath $PreviousMsi).FullName
$newPath=(Get-Item -LiteralPath $NewMsi).FullName
$exe=Join-Path $env:ProgramFiles 'DuetDesk\DuetDesk.exe'
if (@(InstalledProduct).Count -ne 0) { throw 'Upgrade test needs a clean installation state.' }
try {
    RunInstaller '/i' $previousPath
    $old=@(InstalledProduct)
    if ($old.Count -ne 1 -or $old[0].DisplayVersion -ne $PreviousVersion) { throw "Could not establish $PreviousVersion baseline." }
    RunInstaller '/i' $newPath
    $new=@(InstalledProduct)
    if ($new.Count -ne 1 -or $new[0].DisplayVersion -ne $NewVersion -or $new[0].PSChildName -eq $old[0].PSChildName) {
        throw 'Major upgrade did not replace the previous product.'
    }
    if ((Get-Item -LiteralPath $exe).VersionInfo.FileVersion -ne "$NewVersion.0") { throw 'Executable was not upgraded.' }
    $nativeDll = Join-Path (Split-Path -Parent $exe) 'DuetCapture.dll'
    $codec = Join-Path (Split-Path -Parent $exe) 'turbojpeg.dll'
    if ([version]$NewVersion -ge [version]'1.4.0' -and (Get-FileHash -LiteralPath $codec).Hash -ne '3DD7A8A99DD744B4F53D8C8108CCA703ABE25C99CC526FC6BFC49CE681F975FD') {
        throw 'Upgraded application does not include the expected x64 JPEG codec.'
    }
    if ([version]$NewVersion -ge [version]'1.2.0' -and !(Test-Path -LiteralPath $nativeDll)) { throw 'Native capture library missing.' }
    if ([version]$NewVersion -ge [version]'1.3.0' -and (Get-Item -LiteralPath $nativeDll).VersionInfo.FileVersion -ne "$NewVersion.0") {
        throw 'Previous desktop capture library remains after upgrade.'
    }
    $rules=@(Get-NetFirewallRule -DisplayName 'DuetDesk*' -PolicyStore PersistentStore)
    if ($rules.Count -ne 1 -or $rules[0].Profile -ne 'Private') { throw 'Upgrade left incorrect firewall registration.' }
    Write-Output "UPGRADE PASS: $PreviousVersion replaced by $NewVersion; one product, current executable, one private firewall rule."
} finally {
    foreach ($product in @(InstalledProduct)) { RunInstaller '/x' $product.PSChildName }
}
if (@(InstalledProduct).Count -or (Test-Path -LiteralPath $exe) -or (Test-Path -LiteralPath $nativeDll) -or (Test-Path -LiteralPath $codec)) { throw 'Upgrade uninstall left product files.' }
Write-Output 'UPGRADE CLEANUP PASS'
