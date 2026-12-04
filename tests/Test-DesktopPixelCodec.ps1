param([Parameter(Mandatory=$true)][string]$CurrentExe)
$ErrorActionPreference = 'Stop'
$file = (Get-Item -LiteralPath $CurrentExe).FullName
$temp = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ('DuetDesk-PixelCodec-' + [guid]::NewGuid().ToString('N'))))
try {
    $probe = Join-Path $temp.FullName 'CodecChecks.exe'
    $compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    & $compiler /nologo /target:exe /platform:x64 /optimize+ /r:System.Drawing.dll "/out:$probe" "$PSScriptRoot\DesktopPixelCodecChecks.cs"
    if ($LASTEXITCODE) {throw 'Could not compile pixel codec checks.'}
    & $probe $file
    if ($LASTEXITCODE) {throw 'Packaged codec checks failed.'}
    $stripped = [IO.Directory]::CreateDirectory((Join-Path $temp.FullName 'missing'))
    $copy = Join-Path $stripped.FullName 'DuetDesk.exe'
    Copy-Item -LiteralPath $file -Destination $copy
    & $probe $copy 'no-dll'
    if ($LASTEXITCODE) {throw 'JPEG compatibility fallback failed.'}
    Copy-Item -LiteralPath (Join-Path (Split-Path -Parent $file) 'DuetCapture.dll') -Destination $stripped.FullName
    & $probe $copy 'no-jpeg-dll'
    if ($LASTEXITCODE) {throw 'JPEG tile fallback failed.'}
} finally {
    foreach ($path in @('missing\DuetCapture.dll','missing\DuetDesk.exe','CodecChecks.exe')) {
        $item = Join-Path $temp.FullName $path
        if (Test-Path -LiteralPath $item) {Remove-Item -LiteralPath $item}
    }
    if ($stripped) {$stripped.Delete()}
    $temp.Delete()
}
