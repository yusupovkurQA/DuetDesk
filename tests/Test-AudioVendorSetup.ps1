# Exercise the exact steps in the DuetDesk microphone guide on a fresh interactive VM.
# Run with Windows PowerShell 5.1, which provides the built-in WinRT OCR projection.
param([switch]$ProbeOnly)
$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows' -or $env:GITHUB_ACTIONS -ne 'true') {
    throw 'The vendor GUI fixture only runs on a disposable GitHub-hosted Windows VM.'
}
if ($PSVersionTable.PSEdition -ne 'Desktop') { throw 'Set the workflow shell to powershell for the Windows OCR API.' }
if ((Get-Process -Id $PID).SessionId -eq 0) { throw 'An interactive console session is required.' }
if (!(New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'The vendor setup requires an administrator.' }
if (Get-PnpDevice -PresentOnly -Class Media -ErrorAction SilentlyContinue | Where-Object FriendlyName -like '*VB-Audio Virtual Cable*') {
    throw 'The GUI installation test requires a clean machine without VB-CABLE.'
}
foreach ($service in 'AudioEndpointBuilder','Audiosrv') { Set-Service $service -StartupType Manual; Start-Service $service }
$work = Join-Path $env:RUNNER_TEMP ('duet-vendor-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
$zip = Join-Path $work 'VBCABLE_Driver_Pack46.zip'
Invoke-WebRequest -UseBasicParsing 'https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip' -OutFile $zip
if ((Get-FileHash -LiteralPath $zip).Hash -ne 'BC44E8974191A5A2427D6C979E2DAB08DBB09925F3F435DFA2F0BA3E45B6EB90') {
    throw 'Unexpected vendor package.'
}
$extract = Join-Path $work 'pack46'
Expand-Archive -LiteralPath $zip -DestinationPath $extract
$setup = Get-ChildItem -LiteralPath $extract -Filter 'VBCABLE_Setup_x64.exe' -Recurse | Select-Object -First 1
if (!$setup -or (Get-FileHash -LiteralPath $setup.FullName).Hash -ne '734C35DFA6D98F48782A451633CEB471166EC70D60482FD89A1123D0EE3C4F41') {
    throw 'Unexpected x64 setup executable.'
}
$signature = Get-AuthenticodeSignature -LiteralPath $setup.FullName
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne 'A77952D93229D0EC36E2543081EEA7D125732B9C') {
    throw "Invalid x64 vendor setup signature: $($signature.Status)"
}

Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
public static class DuetVendorWindow {
    [StructLayout(LayoutKind.Sequential)] struct Rect { public int Left,Top,Right,Bottom; }
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr window,out Rect bounds);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr window,ref Point point);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr window,IntPtr dc,int flags);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window,out uint process);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr window,uint flag);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags,uint x,uint y,uint data,UIntPtr extra);
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    static Rect Check(IntPtr window,int expected) {
        uint id; Rect r;
        if(window==IntPtr.Zero || GetWindowThreadProcessId(window,out id)==0 || id!=expected ||
           !GetClientRect(window,out r) || r.Right<=8 || r.Bottom<=8 || r.Right>3000 || r.Bottom>2000)
            throw new InvalidOperationException("Vendor window is not available.");
        return r;
    }
    public static void Capture(IntPtr window,int pid,string path) {
        Rect r=Check(window,pid);
        using(var image=new Bitmap(r.Right,r.Bottom,PixelFormat.Format32bppRgb))
        using(var graphics=Graphics.FromImage(image)) {
            var dc=graphics.GetHdc(); bool ok;
            try { ok=PrintWindow(window,dc,3); } finally { graphics.ReleaseHdc(dc); }
            if (!ok) throw new InvalidOperationException("Could not capture the signed setup window.");
            image.Save(path,ImageFormat.Png);
        }
    }
    public static void Click(IntPtr window,int pid,int x,int y) {
        Rect r=Check(window,pid);
        if(x<0 || y<0 || x>=r.Right || y>=r.Bottom) throw new InvalidOperationException("OCR target outside the client area.");
        SetForegroundWindow(window); Thread.Sleep(150);
        var target=new Point(x,y);
        if(!ClientToScreen(window,ref target) || GetAncestor(WindowFromPoint(target),2)!=window)
            throw new InvalidOperationException("The selected control does not belong to the signed setup window.");
        if(!SetCursorPos(target.X,target.Y)) throw new InvalidOperationException("Cannot focus the setup control.");
        Thread.Sleep(70);
        mouse_event(2,0,0,0,UIntPtr.Zero); Thread.Sleep(60); mouse_event(4,0,0,0,UIntPtr.Zero);
    }
}
'@

function Find-InstallButton([string]$path) {
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
        $_.Name -eq 'AsTask' -and $_.IsGenericMethodDefinition -and $_.GetParameters().Length -eq 1 -and
        $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
    } | Select-Object -First 1
    function Wait-Operation($operation,[type]$type) {
        $task = $asTask.MakeGenericMethod($type).Invoke($null,@($operation))
        if (!$task.Wait(15000)) { throw 'Windows OCR timed out.' }
        return $task.Result
    }
    $fileType = [Windows.Storage.StorageFile,Windows.Storage,ContentType=WindowsRuntime]
    $streamType = [Windows.Storage.Streams.IRandomAccessStream,Windows.Storage.Streams,ContentType=WindowsRuntime]
    $decoderType = [Windows.Graphics.Imaging.BitmapDecoder,Windows.Graphics.Imaging,ContentType=WindowsRuntime]
    $bitmapType = [Windows.Graphics.Imaging.SoftwareBitmap,Windows.Graphics.Imaging,ContentType=WindowsRuntime]
    $engineType = [Windows.Media.Ocr.OcrEngine,Windows.Foundation,ContentType=WindowsRuntime]
    $resultType = [Windows.Media.Ocr.OcrResult,Windows.Foundation,ContentType=WindowsRuntime]
    $file = Wait-Operation ($fileType::GetFileFromPathAsync($path)) $fileType
    $stream = Wait-Operation ($file.OpenAsync([Windows.Storage.FileAccessMode,Windows.Storage,ContentType=WindowsRuntime]::Read)) $streamType
    $decoder = Wait-Operation ($decoderType::CreateAsync($stream)) $decoderType
    $image = Wait-Operation ($decoder.GetSoftwareBitmapAsync()) $bitmapType
    $engine = $engineType::TryCreateFromUserProfileLanguages()
    if (!$engine) { throw 'This Windows image has no installed OCR language.' }
    $result = Wait-Operation ($engine.RecognizeAsync($image)) $resultType
    $labels = @($result.Lines | ForEach-Object {$_.Text.Trim()})
    Write-Host ('SETUP OCR: '+($labels -join ' | '))
    # The Windows OCR engine can read the leading uppercase I as a lowercase L.
    $matches = @($result.Lines | Where-Object { $_.Text.Trim() -match '^[Il]nstall\s+Driver$' })
    if ($matches.Count -ne 1) { throw "Expected one visible Install Driver button, found $($matches.Count)." }
    $words = @($matches[0].Words)
    $first = $words[0].BoundingRect
    $last = $words[-1].BoundingRect
    # Text bounds are relative to the captured client-area bitmap.
    return @([int](($first.X+$last.X+$last.Width)/2),[int]($first.Y+$first.Height/2))
}

$shot = Join-Path $env:RUNNER_TEMP 'duet-vendor-window.png'
# The GUI is intentionally visible only in this throwaway VM's console session.
$process = Start-Process -FilePath $setup.FullName -WorkingDirectory $setup.DirectoryName -PassThru
$oldContext = [DuetVendorWindow]::SetThreadDpiAwarenessContext([IntPtr](-4))
try {
    $limit = [datetime]::UtcNow.AddSeconds(25)
    do { Start-Sleep -Milliseconds 250; $process.Refresh() }
    until ($process.MainWindowHandle -ne [IntPtr]::Zero -or $process.HasExited -or [datetime]::UtcNow -gt $limit)
    if ($process.HasExited -or $process.MainWindowHandle -eq [IntPtr]::Zero) { throw 'Original GUI did not open.' }
    $handle = $process.MainWindowHandle
    Start-Sleep -Milliseconds 800
    [DuetVendorWindow]::Capture($handle,$process.Id,$shot)
    Write-Host "VENDOR WINDOW: $($process.MainWindowTitle), saved to $shot"
    if ($ProbeOnly) { return }
    $point = Find-InstallButton $shot
    [DuetVendorWindow]::Click($handle,$process.Id,$point[0],$point[1])
    $limit = [datetime]::UtcNow.AddSeconds(75)
    do {
        $media = @(Get-PnpDevice -Class Media -PresentOnly -Status OK -ErrorAction SilentlyContinue |
            Where-Object FriendlyName -like '*VB-Audio Virtual Cable*')
        $endpoints = @(Get-PnpDevice -Class AudioEndpoint -PresentOnly -Status OK -ErrorAction SilentlyContinue |
            Where-Object FriendlyName -like '*VB-Audio Virtual Cable*')
        if ($media.Count -gt 0 -and $endpoints.Count -ge 2) {
            # WinServer can use its localized default pin names (e.g. Speakers)
            # before a restart. Establish both roles on the actual new vendor PnP
            # adapter; downstream tests play and record tones through these pins.
            $owned = @($endpoints | Where-Object {
                $parent = (Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName 'DEVPKEY_Device_Parent').Data
                $media.InstanceId -contains $parent
            })
            if (($owned | Where-Object InstanceId -like 'SWD\MMDEVAPI\{0.0.0.*') -and
                ($owned | Where-Object InstanceId -like 'SWD\MMDEVAPI\{0.0.1.*')) {
                foreach ($device in $owned) { Write-Host ("CABLE ENDPOINT: {0} [{1}]" -f $device.FriendlyName,$device.InstanceId) }
                Write-Host ('VENDOR GUI INSTALL PASS: active capture and playback on ' + ($media.FriendlyName -join ' / '))
                return
            }
        }
        Start-Sleep -Milliseconds 1000
    } until ([datetime]::UtcNow -gt $limit)
    $process.Refresh()
    if (!$process.HasExited -and $process.MainWindowHandle -ne [IntPtr]::Zero) {
        [DuetVendorWindow]::Capture($process.MainWindowHandle,$process.Id,(Join-Path $env:RUNNER_TEMP 'duet-vendor-result.png'))
        Write-Host "Setup window after installation: $($process.MainWindowTitle)"
    }
    foreach ($device in $endpoints) { Write-Host ("Audio endpoint after setup: {0} [{1}]" -f $device.FriendlyName,$device.InstanceId) }
    throw "Vendor GUI did not activate both audio endpoints before timeout. Media=$($media.Count), endpoints=$($endpoints.Count)."
} finally {
    [void][DuetVendorWindow]::SetThreadDpiAwarenessContext($oldContext)
    if (!$process.HasExited) {
        [void]$process.CloseMainWindow()
        if (!$process.WaitForExit(3000)) { $process.Kill(); [void]$process.WaitForExit(3000) }
    }
    $process.Dispose()
}
