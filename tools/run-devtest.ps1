# Automated two-instance multiplayer test.
# Launches "My Summer Car - Claude1" (host) and "- Claude2" (client) on a separate, invisible Windows
# desktop ("MSCCoopTest"): their windows, focus and cursor locking never touch the developer's desktop.
# Waits for both devtest_report.txt files and exits 0 only if both report fail=0 and no [ERR] lines.
# Usage: tools\run-devtest.ps1 [-Visible] [-TimeoutSec 600] [-NoBuild]
#   -Visible  launch on the normal desktop instead (to watch the run)
param([switch]$Visible, [int]$TimeoutSec = 1000, [switch]$NoBuild)
$ErrorActionPreference = 'Stop'
$g = "C:\Program Files (x86)\Steam\steamapps\common"
$repo = Split-Path -Parent $PSScriptRoot

# only the two test copies count: a normal game (e.g. the developer playing) is left alone
function Get-TestGames { Get-Process mysummercar -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$g\My Summer Car - Claude*" } }
if (Get-TestGames) { Write-Output "FAIL: a test game instance is already running"; exit 2 }

if (-not $NoBuild) {
    & dotnet build "$repo\MSCCoop.csproj" -c Release -nologo -v q "-p:GameDir=$g\My Summer Car - Claude1" | Out-Host
    if ($LASTEXITCODE -ne 0) { Write-Output "FAIL: build"; exit 1 }
}
# both copies must run the same build (the build only deploys to Claude1)
Copy-Item "$g\My Summer Car - Claude1\Mods\MSCCoop.dll" "$g\My Summer Car - Claude2\Mods\MSCCoop.dll" -Force

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class HiddenDesktop {
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO {
        public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateDesktop(string name, IntPtr dev, IntPtr mode, int flags, uint access, IntPtr sa);
    [DllImport("user32.dll", SetLastError = true)] static extern bool CloseDesktop(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcess(string app, string cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags,
        IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    const uint GENERIC_ALL = 0x10000000;
    public static IntPtr Desktop;
    public static void Open(string name) {
        Desktop = CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, GENERIC_ALL, IntPtr.Zero);
        if (Desktop == IntPtr.Zero) throw new Exception("CreateDesktop failed: " + Marshal.GetLastWin32Error());
    }
    public static int Start(string desktop, string exe, string args, string dir) {
        var si = new STARTUPINFO(); si.cb = Marshal.SizeOf(typeof(STARTUPINFO)); si.lpDesktop = desktop;
        PROCESS_INFORMATION pi;
        if (!CreateProcess(exe, "\"" + exe + "\" " + args, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, dir, ref si, out pi))
            throw new Exception("CreateProcess failed: " + Marshal.GetLastWin32Error());
        CloseHandle(pi.hThread); CloseHandle(pi.hProcess);
        return pi.dwProcessId;
    }
    public static void Close() { if (Desktop != IntPtr.Zero) CloseDesktop(Desktop); Desktop = IntPtr.Zero; }
}
'@

$deskName = "MSCCoopTest"
if (-not $Visible) { [HiddenDesktop]::Open($deskName) }

$pids = @()
$reports = @()
try {
    foreach ($i in 1, 2) {
        $d = "$g\My Summer Car - Claude$i"
        $settings = "$d\Mods\Config\Mod Settings\MSCCoop"
        New-Item -ItemType Directory -Force $settings | Out-Null
        Remove-Item "$settings\devtest_report.txt", "$settings\coop_log.txt", "$settings\devtest_part1.txt", "$settings\devtest_expect.txt" -ErrorAction SilentlyContinue
        Set-Content -Path "$settings\devtest.txt" -Value ($(if ($i -eq 1) { 'host' } else { 'client' })) -Encoding ASCII
        $reports += "$settings\devtest_report.txt"
        $argline = "-screen-fullscreen 0 -screen-width 960 -screen-height 540 -logFile `"$d\output_log.txt`""
        if ($Visible) {
            $p = Start-Process -FilePath "$d\mysummercar.exe" -WorkingDirectory $d -ArgumentList $argline -PassThru
            $pids += $p.Id
        } else {
            $pids += [HiddenDesktop]::Start("WinSta0\$deskName", "$d\mysummercar.exe", $argline, $d)
        }
        if ($i -eq 1) { Start-Sleep -Seconds 15 }
    }

    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        if (($reports | Where-Object { Test-Path $_ }).Count -eq 2) { break }
        $alive = @($pids | Where-Object { Get-Process -Id $_ -ErrorAction SilentlyContinue })
        if ($alive.Count -eq 0) { break }
        Start-Sleep -Seconds 3
    }
    Start-Sleep -Seconds 5
}
finally {
    foreach ($id in $pids) { Stop-Process -Id $id -Force -ErrorAction SilentlyContinue }
    # MSCLoader restarts the game when a session returns to the menu: those processes are ours too
    Get-TestGames | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
    [HiddenDesktop]::Close()
}

$ok = $true
foreach ($i in 0, 1) {
    $role = if ($i -eq 0) { 'host' } else { 'client' }
    if (-not (Test-Path $reports[$i])) { Write-Output "FAIL: no $role report (timeout or crash)"; $ok = $false; continue }
    $lines = Get-Content $reports[$i]
    $lines | Where-Object { $_ -match '^(PASS|FAIL|RESULT)' } | ForEach-Object { Write-Output "[$role] $_" }
    $res = $lines | Where-Object { $_ -match '^RESULT' } | Select-Object -Last 1
    if (-not $res -or $res -notmatch 'fail=0') { $ok = $false }
    $log = Join-Path (Split-Path $reports[$i]) 'coop_log.txt'
    if (Test-Path $log) {
        $errs = @(Select-String -Path $log -Pattern '\[ERR\]')
        if ($errs.Count -gt 0) { Write-Output "FAIL: [$role] $($errs.Count) errors in coop_log"; $errs | Select-Object -First 3 | ForEach-Object { Write-Output ("  " + $_.Line) }; $ok = $false }
    }
}
if ($ok) { Write-Output "DEVTEST OK"; exit 0 } else { Write-Output "DEVTEST FAILED"; exit 1 }
