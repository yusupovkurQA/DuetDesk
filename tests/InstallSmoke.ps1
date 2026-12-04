# Run on a clean disposable Windows x64 VM from an elevated 64-bit PowerShell.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Msi,
    [switch]$TryVirtualDisplay,
    [string]$PreviousMsi
)
$ErrorActionPreference = 'Stop'
$package = (Get-Item -LiteralPath $Msi).FullName
$exe = Join-Path $env:ProgramFiles 'DuetDesk\DuetDesk.exe'
$link = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'DuetDesk.lnk'
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not [Environment]::Is64BitProcess -or -not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'The smoke test requires an elevated 64-bit PowerShell on a disposable VM.'
}
function Get-DuetRule {
    Get-NetFirewallRule -PolicyStore PersistentStore -DisplayName 'DuetDesk*' -ErrorAction SilentlyContinue
}
function Get-DuetRegistration {
    Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue |
        Where-Object { $_.DisplayName -eq 'DuetDesk' }
}
if ((Test-Path -LiteralPath $exe) -or (Test-Path -LiteralPath $link) -or (Get-DuetRegistration) -or (Get-DuetRule)) {
    throw 'A prior DuetDesk install, shortcut or firewall rule already exists. Use a fresh VM.'
}
$logs = Join-Path ([IO.Path]::GetTempPath()) ('DuetDesk-msi-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($logs)
Write-Host "MSI diagnostics: $logs"

function Invoke-Package([string]$operation, [string]$logName) {
    $argsText = "$operation ""$package"" /qn /norestart /l*v ""$(Join-Path $logs $logName)"""
    $process = Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" -ArgumentList $argsText -WindowStyle Hidden -PassThru -Wait
    try {
        if ($process.ExitCode -notin 0,3010) {
            Get-Content -LiteralPath (Join-Path $logs $logName) -Tail 35 | Out-Host
            throw "msiexec $operation exited $($process.ExitCode)"
        }
    } finally { $process.Dispose() }
}

function Test-NetworkRule {
    $rules = @(Get-DuetRule)
    if ($rules.Count -ne 1) { throw "Expected one firewall rule, got $($rules.Count)" }
    $r = $rules[0]
    $port = $r | Get-NetFirewallPortFilter
    $address = $r | Get-NetFirewallAddressFilter
    $program = [Environment]::ExpandEnvironmentVariables(($r | Get-NetFirewallApplicationFilter).Program)
    if ($r.Enabled -ne 'True' -or $r.Direction -ne 'Inbound' -or $r.Action -ne 'Allow' -or
        $r.Profile -ne 'Private' -or $port.Protocol -notin 'TCP','6' -or @($port.LocalPort) -join ',' -ne '45732' -or
        @($address.RemoteAddress) -join ',' -ne 'LocalSubnet' -or $program -ne $exe) {
        throw "Unexpected firewall rule: enabled=$($r.Enabled), direction=$($r.Direction), action=$($r.Action), profile=$($r.Profile), program=$program, protocol=$($port.Protocol), port=$($port.LocalPort), remote=$($address.RemoteAddress)"
    }
}

function Measure-Desktops {
    # EnumDisplayMonitors is fresh on each call even without a WinForms message pump.
    if (-not ('DuetSmoke.Displays' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
namespace DuetSmoke {
    public static class Displays {
        [StructLayout(LayoutKind.Sequential)] struct Area { public int Left,Top,Right,Bottom; }
        delegate bool Monitor(IntPtr m, IntPtr dc, ref Area r, IntPtr data);
        [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr rect, Monitor cb, IntPtr data);
        public static string[] Capture() {
            var areas = new List<Area>();
            Monitor add = delegate(IntPtr m,IntPtr dc,ref Area r,IntPtr data) {
                if (r.Right <= r.Left || r.Bottom <= r.Top) return true;
                foreach (Area a in areas) if (a.Left < r.Right && r.Left < a.Right && a.Top < r.Bottom && r.Top < a.Bottom) return true;
                areas.Add(r); return true;
            };
            if (!EnumDisplayMonitors(IntPtr.Zero,IntPtr.Zero,add,IntPtr.Zero)) throw new InvalidOperationException("EnumDisplayMonitors failed");
            return areas.ConvertAll(a => a.Left+","+a.Top+".."+a.Right+","+a.Bottom).ToArray();
        }
    }
}
'@
    }
    [DuetSmoke.Displays]::Capture()
}

function Invoke-DisplayCommand([string]$mode) {
    $proc = Start-Process -FilePath $exe -ArgumentList $mode -WindowStyle Hidden -PassThru
    try {
        # A first preparation can include bounded download retries plus two PnP operations.
        # Report the helper's modal error as soon as it appears, without guessing its cause.
        $timeout = if ($mode -eq '--prepare-display') { 300 } else { 110 }
        $elapsed = [Diagnostics.Stopwatch]::StartNew()
        while (!$proc.WaitForExit(500)) {
            $proc.Refresh()
            $dialog = $proc.MainWindowTitle
            if ($proc.MainWindowHandle -ne [IntPtr]::Zero -and $dialog -like 'DuetDesk*') {
                try {
                    Add-Type -AssemblyName UIAutomationClient
                    $root=[System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
                    $children=$root.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition)
                    $dialog += ' ' + (($children | ForEach-Object {$_.Current.Name}) -join ' ')
                } catch {
                    $dialog += " (UI Automation: $($_.Exception.Message))"
                } finally {
                    if (!$proc.HasExited) { $proc.Kill(); [void]$proc.WaitForExit(5000) }
                }
                throw "$mode failed in the installed helper: $dialog"
            }
            if ($elapsed.Elapsed.TotalSeconds -ge $timeout) {
                $proc.Kill()
                [void]$proc.WaitForExit(5000)
                throw "$mode exceeded $timeout seconds; window title: $dialog"
            }
        }
        if ($proc.ExitCode -ne 0) { throw "$mode returned $($proc.ExitCode)" }
    } finally { $proc.Dispose() }
}

function Test-InstalledInput([int]$expectedScreens) {
    if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
        Write-Host 'INPUT SKIP: real input checks run only on a disposable GitHub-hosted desktop.'
        return
    }
    $manifest = Join-Path $PSScriptRoot 'app.manifest'
    if (!(Test-Path -LiteralPath $manifest)) { $manifest = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\app.manifest' }
    $bin = Join-Path $logs 'InstalledInputChecks.exe'
    $csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    if (!(Test-Path -LiteralPath $bin)) {
        $sources = @('InstalledInputChecks.cs','InstalledViewerChecks.cs') | ForEach-Object {Join-Path $PSScriptRoot $_}
        & $csc /nologo /target:exe /platform:x64 /codepage:65001 /r:System.Windows.Forms.dll /r:System.Drawing.dll "/win32manifest:$manifest" "/out:$bin" $sources
        if ($LASTEXITCODE) {throw 'Could not compile installed input checks.'}
    }
    $out = Join-Path $logs "input-$expectedScreens.txt"
    $err = Join-Path $logs "input-$expectedScreens-errors.txt"
    $child = Start-Process -FilePath $bin -ArgumentList ('"' + $exe + '" ' + $expectedScreens) -PassThru -WindowStyle Hidden -RedirectStandardOutput $out -RedirectStandardError $err
    try {
        if (!$child.WaitForExit(100000)) { $child.Kill(); throw 'Input check timed out.' }
        Get-Content -LiteralPath $out,$err | Out-Host
        if ($child.ExitCode -ne 0) {throw "Input checks failed (exit $($child.ExitCode))."}
        Write-Host 'INPUT PASS: installed application sends real input to the test windows on the disposable desktop.'
    } finally { $child.Dispose() }
}
function Get-AmyuniAdapters {
    $idFilter = "SELECT PNPDeviceID, HardwareID FROM Win32_PnPEntity WHERE Present=True AND ClassGuid='{4d36e968-e325-11ce-bfc1-08002be10318}'"
    Get-CimInstance -Query $idFilter | Where-Object { $_.HardwareID -contains 'usbmmidd' }
}
function Assert-SingleWithoutDriver {
    if (@(Measure-Desktops).Count -ne 1 -or @(Get-AmyuniAdapters).Count -ne 0 -or (Test-Path -LiteralPath $driverCache)) {
        throw 'Expected one active OS screen without the optional Amyuni device or driver download.'
    }
}
function Test-VirtualDisplay {
    $before = @(Measure-Desktops)
    $sid = (Get-Process -Id $PID).SessionId
    $existing = @(Get-AmyuniAdapters)
    if ($before.Count -ne 1 -or $sid -eq 0 -or $env:SESSIONNAME -like 'RDP-*' -or
        $existing.Count -gt 0 -or (Test-Path -LiteralPath $driverCache)) {
        if ($hosted -and $version -ge [version]'1.1') { throw 'CI does not provide the required clean, single-screen console.' }
        Write-Host "DISPLAY SKIP: needs a fresh single-screen console; session=$sid, name=$env:SESSIONNAME, desktops=$($before -join ';'), existing adapters=$($existing.Count)"
        return
    }
    try {
        if ($hosted -and $env:DUET_TEST_DRIVER_ZIP) {
            # One-screen tests above have already run without the optional driver. Preload
            # only the original archive. The installed helper still verifies and installs it.
            if ((Get-FileHash -LiteralPath $env:DUET_TEST_DRIVER_ZIP).Hash -ne '629B51E9944762BAE73948171C65D09A79595CF4C771A82EBC003FBBA5B24F51') {
                throw 'Unexpected optional driver archive.'
            }
            [void][IO.Directory]::CreateDirectory($driverCache)
            Copy-Item -LiteralPath $env:DUET_TEST_DRIVER_ZIP -Destination (Join-Path $driverCache 'usbmmidd_v2.zip')
        }
        Invoke-DisplayCommand '--prepare-display'
        $after = @(Measure-Desktops)
        if ($after.Count -ne 2) { throw "Expected 2 separate desktops, got $($after -join ';')" }
        Invoke-DisplayCommand '--prepare-display'
        if (@(Measure-Desktops).Count -ne 2) { throw 'Repeated prepare changed the number of displays.' }
        try { Test-InstalledInput 2 } catch { $script:inputFailure = $_.Exception.Message; throw }
        if ($hosted -and $version -ge [version]'1.5') {
            & (Join-Path $PSScriptRoot 'Test-AdaptiveDisplay.ps1') -CurrentExe $exe -HostScreens 2
        }
        if ($version -ge [version]'1.7') {
            & (Join-Path $PSScriptRoot 'Test-DisplayDetail.ps1') -CurrentExe $exe
            & (Join-Path $PSScriptRoot 'Test-DesktopPixelCodec.ps1') -CurrentExe $exe
        }
        if ($PreviousMsi) { & (Join-Path $PSScriptRoot 'Test-DisplayLatency.ps1') -PreviousMsi $PreviousMsi -CurrentExe $exe }
    } finally {
        if (Test-Path -LiteralPath (Join-Path $driverCache 'owned-device.txt')) {
            Invoke-DisplayCommand '--remove-display'
        }
    }
    $deadline = [DateTime]::UtcNow.AddSeconds(12)
    do {
        $end = @(Measure-Desktops)
        $devices = @(Get-AmyuniAdapters)
        if ($end.Count -eq 1 -and $devices.Count -eq 0) { break }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)
    if ($end.Count -ne 1 -or $devices.Count -gt 0) { throw 'Owned virtual adapter or second desktop remained after removal.' }
    Write-Host "DISPLAY PASS: $($before -join ';') -> $($after -join ';') -> $($end -join ';')"
}

$installed = $false
$ui = $null
$displayFailure = $null
$script:inputFailure = $null
$driverCache = Join-Path $env:ProgramFiles 'DuetDesk-Drivers\Amyuni-v2'
$hosted = $env:GITHUB_ACTIONS -eq 'true' -and $env:RUNNER_ENVIRONMENT -eq 'github-hosted'
try {
    Invoke-Package '/i' 'install.log'
    $installed = $true
    if (!(Test-Path -LiteralPath $exe) -or !(Test-Path -LiteralPath $link)) { throw 'Missing executable or all-users Start Menu shortcut.' }
    $registration = @(Get-DuetRegistration)
    if ($registration.Count -ne 1) { throw 'Unexpected Add/Remove Programs registration.' }
    $version = [Version](Get-Item -LiteralPath $exe).VersionInfo.FileVersion
    if ($version.Major -lt 1 -or $version.ToString(3) -ne $registration[0].DisplayVersion) {
        throw "Installed executable version $version does not match product $($registration[0].DisplayVersion)"
    }
    Test-NetworkRule
    $ui = Start-Process -FilePath $exe -WindowStyle Hidden -PassThru
    if (!$ui.WaitForInputIdle(15000)) { throw 'Application did not reach the Windows message loop.' }
    Start-Sleep -Seconds 1
    if ($ui.HasExited) { throw "Application exited early: $($ui.ExitCode)" }
    $listeners = @(Get-NetTCPConnection -State Listen -OwningProcess $ui.Id -ErrorAction SilentlyContinue)
    if ($listeners.Count) { throw "Application opened a listener before hosting was requested: $($listeners.LocalPort)" }
    if ($version -ge [version]'1.1' -and $hosted) {
        Assert-SingleWithoutDriver
        Test-InstalledInput 1
        if ($version -ge [version]'1.5') {
            & (Join-Path $PSScriptRoot 'Test-AdaptiveDisplay.ps1') -CurrentExe $exe -HostScreens 1
        }
        Assert-SingleWithoutDriver
        Write-Host 'SINGLE PASS: GUI host, viewer, JPEG capture, mouse and keyboard on the sole OS screen without an optional driver.'
    }
    if ($TryVirtualDisplay) {
        try { Test-VirtualDisplay }
        catch {
            $displayFailure = $_.Exception.Message
            Write-Host "DISPLAY UNVERIFIED: $displayFailure"
            Get-Content "$env:SystemRoot\INF\setupapi.dev.log" -Tail 180 -ErrorAction SilentlyContinue |
                Select-String -Pattern 'usbmm|!!!' | Select-Object -Last 12 | Out-Host
        }
    } else { Write-Host 'DISPLAY SKIP: opt in with -TryVirtualDisplay on a clean single-screen VM.' }
} finally {
    if ($ui) {
        if (!$ui.HasExited) {
            [void]$ui.CloseMainWindow()
            if (!$ui.WaitForExit(3000)) { $ui.Kill(); $ui.WaitForExit() }
        }
        $ui.Dispose()
    }
    if ($installed -or (Get-DuetRegistration)) {
        Invoke-Package '/x' 'uninstall.log'
        if ((Test-Path -LiteralPath $exe) -or (Test-Path -LiteralPath $link) -or (Get-DuetRegistration) -or (Get-DuetRule)) {
            throw 'Uninstall left the executable, shortcut, firewall rule or product registration.'
        }
    }
}
Write-Host 'BASIC PASS: machine-wide install, shortcut, version, private local-subnet firewall rule, idle GUI, uninstall and cleanup.'
if ($script:inputFailure) { throw $script:inputFailure }
if ($displayFailure) {
    if (($hosted -and $version -ge [version]'1.1') -or (Get-CimInstance Win32_OperatingSystem).ProductType -eq 1) { throw "Virtual display test failed: $displayFailure" }
    Write-Host 'DISPLAY RESULT: unavailable on this Windows Server runner; check separately on Windows 11.'
}
