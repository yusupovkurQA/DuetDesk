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
$current = Get-Item -LiteralPath $CurrentExe
$previousVersion = [version]$oldExe.VersionInfo.FileVersion
$currentVersion = [version]$current.VersionInfo.FileVersion
if ($previousVersion -ge $currentVersion) { throw "Expected an older baseline, found $previousVersion and $currentVersion." }
$cases = @()
# Counterbalance first-run effects. Each slot starts a fresh process, with each release's
# managed and optional native payload loaded from its own application directory.
foreach ($order in @('AB','BA')) {
    foreach ($slot in $order.ToCharArray()) {
        $app = if ($slot -eq 'A') { $oldExe.FullName } else { $current.FullName }
        & $test $app $order | ForEach-Object {
            Write-Host $_
            if ($_.StartsWith('DISPLAY LATENCY ')) {
                $fields = [ordered]@{}
                foreach ($match in [regex]::Matches($_, '(\w+)=([^ ]+)')) { $fields[$match.Groups[1].Value] = $match.Groups[2].Value }
                $cases += [pscustomobject]$fields
            }
        }
        if ($LASTEXITCODE) { throw "Screen-to-screen latency benchmark failed in pass $order for $app." }
    }
}
if ($cases.Count -ne 16) { throw "Expected all 16 latency observations, found $($cases.Count)." }
foreach ($case in $cases) {
    if ($case.mode -in 'typing','editing' -and [version]$case.version -ge [version]'1.2' -and
        ($case.changes -ne $case.window_paint_samples -or $case.changes -ne $case.observed)) {
        throw "Missing window/screen samples for $($case.version) $($case.pass) $($case.mode)."
    }
}
$csv = Join-Path $env:RUNNER_TEMP 'DuetDesk-display-latency.csv'
$cases | Export-Csv -LiteralPath $csv -NoTypeInformation -Encoding utf8
Write-Host "Per-pass measurements in $csv"
if ($previousVersion -ge [version]'1.3') {
    & $test $oldExe.FullName mixed_old_host $current.FullName
    if ($LASTEXITCODE) { throw 'Previous host with current viewer failed.' }
    & $test $current.FullName mixed_new_host $oldExe.FullName
    if ($LASTEXITCODE) { throw 'Current host with previous viewer failed.' }
}
