param(
    [Parameter(Mandatory=$true)][string]$PreviousMsi,
    [Parameter(Mandatory=$true)][string]$CurrentExe,
    [switch]$DuplexComparison,
    [switch]$ClicksOnly,
    [switch]$PrepareDisplays,
    [ValidateSet('motion','input','source','quick','quickinput','scroll60','integrity','trace','atomic','idleclick','hint')][string]$Workload,
    [string]$MiddleMsi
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
if ($MiddleMsi) {
    $middleRoot = Join-Path $benchDir 'middle'
    $extract = Start-Process msiexec.exe -ArgumentList "/a `"$MiddleMsi`" /qn TARGETDIR=`"$middleRoot`"" -WindowStyle Hidden -Wait -PassThru
    if ($extract.ExitCode) { throw 'Middle release extraction failed.' }
    $middleExe = Get-ChildItem -LiteralPath $middleRoot -Filter 'DuetDesk.exe' -Recurse | Select-Object -First 1
}
if ($Workload) {
    $env:DUET_QA_SCENES = $Workload
    $env:DUET_QA_HIGH_RESOLUTION = '1'
    $env:DUET_QA_SCREENSHOTS = Join-Path $env:RUNNER_TEMP 'DuetDesk-presented-static'
    $vsLocator = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    $devBat = & $vsLocator -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find 'VC\Auxiliary\Build\vcvars64.bat' | Select-Object -First 1
    if (!$devBat) { throw 'MSVC not available for the independent observer.' }
    Push-Location -LiteralPath $benchDir
    try {
        $build = '"'+$devBat+'" >nul && cl /nologo /std:c++20 /EHsc /O2 /LD "'+(Join-Path $PSScriptRoot 'DisplayObserver.cpp')+'" /link /OUT:DisplayObserver.dll windowsapp.lib d3d11.lib dxgi.lib user32.lib'
        & cmd.exe /d /c $build
        if ($LASTEXITCODE) { throw 'Could not compile independent GPU observer.' }
    } finally { Pop-Location }
}
$compiler = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$test = Join-Path $benchDir 'DisplayLatency.exe'
$manifest = Join-Path $PSScriptRoot 'app.manifest'
if (!(Test-Path -LiteralPath $manifest)) { $manifest = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\app.manifest' }
& $compiler /nologo /target:exe /platform:x64 /optimize+ /r:System.Windows.Forms.dll /r:System.Drawing.dll "/win32manifest:$manifest" "/out:$test" "$PSScriptRoot\DisplayLatency.cs"
if ($LASTEXITCODE) { throw 'Could not compile pixel observation benchmark.' }
$current = Get-Item -LiteralPath $CurrentExe
if ($PrepareDisplays) {
    & $test $current.FullName --prepare-fixture
    if ($LASTEXITCODE) { throw 'Could not provide two extended Windows surfaces.' }
}
if ($Workload -eq 'hint') {
    & $test $current.FullName Hint-E --duplex | Tee-Object -FilePath (Join-Path $env:RUNNER_TEMP 'DuetDesk-hint.txt')
    if ($LASTEXITCODE) {throw 'GPU hint comparison failed.'}
    return
}
if ($Workload -eq 'idleclick') {
    & $test $current.FullName --idle-clicks | Tee-Object -FilePath (Join-Path $env:RUNNER_TEMP 'DuetDesk-idle-clicks.txt')
    if ($LASTEXITCODE) {throw 'Isolated source click comparison failed.'}
    return
}
if ($Workload -eq 'source') {
    & $test $current.FullName --source-capacity | Tee-Object -FilePath (Join-Path $env:RUNNER_TEMP 'DuetDesk-source-capacity.txt')
    if ($LASTEXITCODE) {throw 'Unsuccessful source capacity measurement.'}
    return
}
$previousVersion = [version]$oldExe.VersionInfo.FileVersion
$currentVersion = [version]$current.VersionInfo.FileVersion
if ($previousVersion -ge $currentVersion) { throw "Expected an older baseline, found $previousVersion and $currentVersion." }
$cases = @()
$samples = [Collections.Generic.List[object]]::new()
# Counterbalance first-run effects. Each slot starts a fresh process, with each release's
# managed and optional native payload loaded from its own application directory.
$orders = if ($DuplexComparison) { @('ABC','BCA','CAB') } else { @('AB','BA') }
if ($Workload) {
    $env:DUET_QA_LOAD_EXE = if ($MiddleMsi) {$middleExe.FullName} else {$current.FullName}
    if ($currentVersion -ge [version]'1.8') { $env:DUET_QA_SERIES = '1.8' }
    $orders = if ($Workload -in 'quick','quickinput','integrity','trace','atomic') { @('CE') } elseif ($MiddleMsi) { @('ABCDEF','DCFEBA','EFABCD') } else { @('ABCF','CFAB','FCBA') }
}
$csv = Join-Path $env:RUNNER_TEMP 'DuetDesk-display-latency.csv'
$raw = Join-Path $env:RUNNER_TEMP 'DuetDesk-pixel-samples.csv'
foreach ($order in $orders) {
    foreach ($slot in $order.ToCharArray()) {
        $app = if ($slot -in 'A','F') { $oldExe.FullName }
            elseif ($MiddleMsi -and $slot -in 'B','C') { $middleExe.FullName } else { $current.FullName }
        $pass = "$order-$slot"
        $arguments = @($app,$pass)
        if ($ClicksOnly) { $arguments += $(if ($slot -eq 'C') {'--duplex-click'} else {'--click'}) }
        elseif ($slot -in 'C','E','F') { $arguments += '--duplex' }
        $before = $samples.Count
        & $test @arguments | ForEach-Object {
            if ($_ -match '^(PIXEL|READPIXEL|CADENCE|AGE|PAINT|PAINTGAP|HANDLER|SOURCEPAINT|REMOTEVIEW|COMPOSITE) SAMPLE ') {
                $metric = $matches[1]
                if ($_ -notmatch 'version=(\S+) pass=(\S+) mode=(\S+) elapsed_ms=(-?[0-9.]+)$') { throw 'Malformed pixel sample.' }
                $samples.Add([pscustomobject]@{Metric=$metric; Version=$matches[1]; Pass=$matches[2]; Configuration=$slot; Mode=$matches[3];
                    Ms=[double]::Parse($matches[4],[Globalization.CultureInfo]::InvariantCulture)})
            } elseif ($_.StartsWith('INTEGRITY ')) {
                Add-Content -LiteralPath (Join-Path $env:RUNNER_TEMP 'DuetDesk-scroll-integrity.txt') -Value $_
                if ($_.StartsWith('INTEGRITY SUMMARY')) { Write-Host $_ }
            } else { Write-Host $_ }
            if ($_.StartsWith('DISPLAY LATENCY ')) {
                $fields = [ordered]@{}
                foreach ($match in [regex]::Matches($_, '(\w+)=([^ ]+)')) { $fields[$match.Groups[1].Value] = $match.Groups[2].Value }
                $cases += [pscustomobject]$fields
            }
        }
        $exitCode = $LASTEXITCODE
        $cases | Export-Csv -LiteralPath $csv -NoTypeInformation -Encoding utf8
        if ($samples.Count -gt $before) {
            $samples.GetRange($before, $samples.Count-$before) | Export-Csv -LiteralPath $raw -NoTypeInformation -Append:($before -gt 0) -Encoding utf8
        }
        if ($exitCode) {
            $events = Get-WinEvent -FilterHashtable @{LogName='Application';StartTime=(Get-Date).AddMinutes(-4);
                Id=1000,1001,1026} -ErrorAction SilentlyContinue
            $events | Where-Object Message -Match 'DisplayLatency|DuetDesk' | Select-Object -First 4 TimeCreated,Id,Message | Out-Host
            throw "Screen-to-screen benchmark exit $exitCode in pass $pass for $app."
        }
    }
}
$nModes = if ($Workload -eq 'quick') {3} elseif ($Workload -eq 'scroll60') {1} elseif ($Workload -eq 'motion' -and $env:DUET_QA_SERIES -eq '1.8') {4} elseif ($Workload -eq 'motion') {3} elseif ($Workload) {2} elseif ($ClicksOnly) {1} else {4}
$expected = $nModes * $(if ($Workload -in 'quick','quickinput','integrity','trace','atomic') {2} elseif ($MiddleMsi) {18} elseif ($Workload) {12} elseif ($DuplexComparison) {9} else {4})
if ($cases.Count -ne $expected) { throw "Expected $expected latency observations, found $($cases.Count)." }
if ($Workload -in 'integrity','trace','atomic') {
    $audit = Get-Content -LiteralPath (Join-Path $env:RUNNER_TEMP 'DuetDesk-scroll-integrity.txt') | Where-Object { $_ -match '^INTEGRITY SUMMARY' }
    if (@($audit).Count -ne 4) { throw 'Incomplete full-screen integrity trial.' }
    $violations = @($audit | Where-Object { $_ -match 'pass=CE-E' -and $_ -notmatch 'frames_with_wrong_grid=0 .*serial_regressions=0$' })
    if ($violations.Count) { throw "Candidate produced an inconsistent full-screen scroll. $($violations -join ' | ')" }
}
foreach ($case in $cases) {
    if ($case.mode -in 'typing','editing','click' -and [version]$case.version -ge [version]'1.2' -and
        ($case.changes -ne $case.window_paint_samples -or $case.changes -ne $case.observed)) {
        throw "Missing window/screen samples for $($case.version) $($case.pass) $($case.mode)."
    }
}
Write-Host "Per-pass measurements in $csv; raw samples in $raw"
foreach ($group in ($samples | Group-Object Metric,Configuration,Mode)) {
    $sorted = @($group.Group.Ms | Sort-Object)
    $first = $group.Group[0]
    $p50 = $sorted[[math]::Ceiling($sorted.Length*0.50)-1]
    $p95 = $sorted[[math]::Ceiling($sorted.Length*0.95)-1]
    Write-Host "POOLED $($first.Metric) configuration=$($first.Configuration) version=$($first.Version) mode=$($first.Mode) n=$($sorted.Length) p50_ms=$p50 p95_ms=$p95"
}
if (!$DuplexComparison -and $previousVersion -ge [version]'1.3') {
    & $test $oldExe.FullName mixed_old_host $current.FullName
    if ($LASTEXITCODE) { throw 'Previous host with current viewer failed.' }
    & $test $current.FullName mixed_new_host $oldExe.FullName
    if ($LASTEXITCODE) { throw 'Current host with previous viewer failed.' }
}
