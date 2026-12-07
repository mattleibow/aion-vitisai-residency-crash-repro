[CmdletBinding()]
param(
    [ValidateSet('Bug', 'Fix', 'Inspect')]
    [string]$Mode = 'Bug'
)

$ErrorActionPreference = 'Stop'
$nupkgPath = Join-Path $PSScriptRoot 'nuget-local\AionInstructPreview.Text.Framework.1.1.1.nupkg'
if (-not (Test-Path -LiteralPath $nupkgPath)) {
    New-Item -ItemType Directory -Force -Path (Split-Path $nupkgPath -Parent) | Out-Null
    $url = 'https://github.com/microsoft/Aion-Instruct-Preview-Sample/releases/download/v1.1.0.2/AionInstructPreview.Text.Framework.1.1.1.nupkg'
    Write-Host "[setup] Downloading signed AionInstructPreview.Text.Framework.1.1.1.nupkg from v1.1.0.2 release..." -ForegroundColor Cyan
    Invoke-WebRequest -Uri $url -OutFile $nupkgPath
    & dotnet nuget verify $nupkgPath --all --certificate-fingerprint '9A1B131BEE0605433056A4EA3815478A8E177961A968C6C0027C1093D1FEB630'
    if ($LASTEXITCODE -ne 0) { throw "NuGet signature verification failed for $nupkgPath" }
}

dotnet build (Join-Path $PSScriptRoot 'AionVitisAiResidencyRepro.csproj') -c Release -p:Platform=x64
if ($LASTEXITCODE -ne 0) { throw 'dotnet build failed' }

$exe = Join-Path $PSScriptRoot 'bin\x64\Release\net9.0-windows10.0.26100.0\win-x64\AionVitisAiResidencyRepro.exe'

if ($Mode -eq 'Inspect') {
    & $exe --mode inspect
    exit $LASTEXITCODE
}

Add-Type -TypeDefinition @'
using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
public class OdsListener {
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateEventW(IntPtr a, bool m, bool i, string n);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetEvent(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateFileMappingW(IntPtr f, IntPtr a, uint p, uint hi, uint lo, string n);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr MapViewOfFile(IntPtr m, uint a, uint hi, uint lo, IntPtr cb);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool UnmapViewOfFile(IntPtr p);
    public ConcurrentQueue<Tuple<int, string>> Messages = new ConcurrentQueue<Tuple<int, string>>();
    private volatile bool _stop;
    private Thread _t;
    private IntPtr _br, _dr, _fm, _buf;
    public void Start() {
        _br = CreateEventW(IntPtr.Zero, false, true, "DBWIN_BUFFER_READY");
        _dr = CreateEventW(IntPtr.Zero, false, false, "DBWIN_DATA_READY");
        _fm = CreateFileMappingW((IntPtr)(-1), IntPtr.Zero, 0x04, 0, 4096, "DBWIN_BUFFER");
        _buf = MapViewOfFile(_fm, 0x04, 0, 0, (IntPtr)4096);
        _t = new Thread(() => {
            while (!_stop) {
                SetEvent(_br);
                if (WaitForSingleObject(_dr, 200) == 0) {
                    int pid = Marshal.ReadInt32(_buf);
                    string msg = Marshal.PtrToStringAnsi(IntPtr.Add(_buf, 4)) ?? "";
                    Messages.Enqueue(Tuple.Create(pid, msg.TrimEnd('\r', '\n')));
                }
            }
        }) { IsBackground = true };
        _t.Start();
    }
    public void Stop() {
        _stop = true; _t?.Join(1000);
        if (_buf != IntPtr.Zero) UnmapViewOfFile(_buf);
        if (_fm != IntPtr.Zero) CloseHandle(_fm);
        if (_dr != IntPtr.Zero) CloseHandle(_dr);
        if (_br != IntPtr.Zero) CloseHandle(_br);
    }
}
'@ -ErrorAction SilentlyContinue

$ods = [OdsListener]::new()
$ods.Start()
try {
    Write-Host "[run] Launching $exe --mode $($Mode.ToLowerInvariant()) ..." -ForegroundColor Cyan
    $proc = Start-Process -FilePath $exe -ArgumentList @('--mode', $Mode.ToLowerInvariant()) -NoNewWindow -PassThru
    $proc.WaitForExit()
    Start-Sleep -Milliseconds 400
    $exitHex = '0x{0:X8}' -f $proc.ExitCode
    Write-Host "[run] Process PID=$($proc.Id) exited with $($proc.ExitCode) ($exitHex)" -ForegroundColor $(if ($proc.ExitCode -eq 0) { 'Green' } else { 'Yellow' })
} finally {
    $ods.Stop()
}

Write-Host "=== Captured OutputDebugString lines for PID $($proc.Id) ===" -ForegroundColor Cyan
$item = $null
while ($ods.Messages.TryDequeue([ref]$item)) {
    if ($item.Item1 -eq $proc.Id) {
        Write-Host "  $($item.Item2)"
    }
}
exit $proc.ExitCode
