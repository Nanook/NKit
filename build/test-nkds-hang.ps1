# NKDS hang reproduction loop.
# Repeatedly adds a Wii NKit ISO to a fresh store on the RAM drive (G:).
# Flags any run that takes over 60 seconds as a potential hang.
#
# Prerequisites:
#   G: RAM drive mounted (run build\setup-ramdisk.ps1 as Admin first)
#   Debug build: dotnet build NKDSApp/NKDSApp.csproj -r win-x64 -c Debug
#
# Usage:  .\build\test-nkds-hang.ps1

param(
    [string] $NkdsExe    = "D:\GitHub\NKit\NKDSApp\bin\Debug\net10.0\win-x64\nkds.exe",
    [string] $InputImage = "D:\NKitFiles\PS1_Iso\THPS.iso",
    [string] $StorePath  = "G:\Store\test.nkds",
    [string] $DumpDir    = "G:\Dumps",
    [int]    $HangSeconds = 600,  # 10 min - runs take ~3-4 min each with simulated I/O latency
    [int]    $Iterations  = 20
)

if (-not (Test-Path $NkdsExe))    { Write-Error "nkds.exe not found: $NkdsExe"; exit 1 }
if (-not (Test-Path $InputImage)) { Write-Error "Input image not found: $InputImage"; exit 1 }
if (-not (Test-Path "G:\"))       { Write-Error "G: not mounted - run setup-ramdisk.ps1 as Admin"; exit 1 }

Write-Host "Building NKDSApp (Debug)..."
$buildResult = & dotnet build "D:\GitHub\NKit\NKDSApp\NKDSApp.csproj" -r win-x64 -c Debug --nologo 2>&1
if ($LASTEXITCODE -ne 0) {
    $buildResult | Where-Object { $_ -match "error" } | ForEach-Object { Write-Host $_ }
    Write-Error "Build failed"
    exit 1
}
Write-Host "Building HangTest (Debug)..."
$buildResult = & dotnet build "D:\GitHub\NKit\HangTest\HangTest.csproj" -c Debug --nologo 2>&1
if ($LASTEXITCODE -ne 0) {
    $buildResult | Where-Object { $_ -match "error" } | ForEach-Object { Write-Host $_ }
    Write-Error "HangTest build failed"
    exit 1
}
Write-Host "Build OK"

New-Item -ItemType Directory $DumpDir -Force | Out-Null
$storeDir = Split-Path $StorePath

Write-Host "NKDS hang test --- $Iterations iterations, hang threshold ${HangSeconds}s"
Write-Host "  Image: $(Split-Path $InputImage -Leaf)  ($([math]::Round((Get-Item $InputImage).Length/1MB,1)) MB)"
Write-Host ""

$hangCount = 0

for ($i = 1; $i -le $Iterations; $i++) {

    # Fresh store each run
    Remove-Item -Recurse -Force $storeDir -ErrorAction SilentlyContinue
    New-Item -ItemType Directory $storeDir -Force | Out-Null

    $start = Get-Date
    Write-Host -NoNewline "Run $i/$Iterations  $($start.ToString('HH:mm:ss'))  ... "

    $logFile = "$DumpDir\run_${i}.log"

    $proc = Start-Process $NkdsExe `
        -ArgumentList "add --datastore `"$StorePath`" `"$InputImage`"" `
        -Environment @{ NKDS_DEBUG_LATENCY = "1" } `
        -RedirectStandardOutput $logFile `
        -RedirectStandardError  "$logFile.err" `
        -NoNewWindow -PassThru

    # Poll until the process exits or the hang threshold is hit,
    # printing elapsed time + last log line so we can see it is still running.
    $deadline = $start.AddSeconds($HangSeconds)
    while (-not $proc.HasExited -and ((Get-Date) -lt $deadline)) {
        Start-Sleep -Seconds 3
        $secs    = [math]::Round(((Get-Date) - $start).TotalSeconds)
        $lastLine = Get-Content $logFile -Tail 1 -ErrorAction SilentlyContinue
        $lastLine = if ($lastLine) { $lastLine.Trim() } else { "..." }
        # Truncate to 60 chars so the line does not wrap
        if ($lastLine.Length -gt 60) { $lastLine = $lastLine.Substring(0, 60) }
        Write-Host -NoNewline "`r  ${secs}s  $lastLine                    "
    }
    # Give it a brief moment to exit cleanly if it just finished
    if (-not $proc.HasExited) { $proc.WaitForExit(5000) | Out-Null }
    Write-Host ""  # end the status line

    $elapsed = [math]::Round(((Get-Date) - $start).TotalSeconds, 1)

    if (-not $proc.HasExited) {
        # Hung - capture dump then kill
        $hangCount++
        $ts       = Get-Date -Format "yyyyMMdd_HHmmss"
        $dumpFile = "$DumpDir\nkds_hang_${i}_${ts}.dmp"

        Write-Host "HUNG after ${elapsed}s  -> capturing dump"

        try {
            $id  = $proc.Id
            $cmd = "C:\Windows\System32\comsvcs.dll, MiniDump $id `"$dumpFile`" full"
            Start-Process -Wait -NoNewWindow rundll32.exe -ArgumentList $cmd
            Write-Host "    dump: $dumpFile"
        } catch {
            Write-Host "    dump failed: $_"
        }

        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        $proc.WaitForExit(5000) | Out-Null

    } elseif ($proc.ExitCode -ne 0) {
        Write-Host "FAILED in ${elapsed}s (exit $($proc.ExitCode))"
    } else {
        Write-Host "OK  ${elapsed}s"
    }
}

Write-Host ""
Write-Host "Done.  Runs: $Iterations   Hung: $hangCount"
if ($hangCount -gt 0) {
    Write-Host "Dumps saved to: $DumpDir"
    Write-Host "Open in WinDbg: File -> Open crash dump, then:  ~* k"
}

# --- Phase 2: UI-path hang test via HangTest harness ---
# This replicates AddCommandHandler exactly: PreScanAsync + AddPreScannedAsync
# with a CancellationToken that fires mid-operation (simulating UI cancel / set close).
Write-Host ""
Write-Host "=== UI-path CT cancellation test ==="
$hangTestExe = "D:\GitHub\NKit\HangTest\bin\Debug\net10.0\win-x64\hangtest.exe"
if (-not (Test-Path $hangTestExe)) {
    # Try without RID subfolder
    $hangTestExe = "D:\GitHub\NKit\HangTest\bin\Debug\net10.0\hangtest.exe"
}

if (Test-Path $hangTestExe) {
    # Clean store first
    Remove-Item -Recurse -Force $storeDir -ErrorAction SilentlyContinue
    New-Item -ItemType Directory $storeDir -Force | Out-Null

    $env:NKDS_DEBUG_LATENCY = "1"
    $env:NKDS_BLOCK_ON_FLUSH = "1"   # simulate unresponsive network storage at flush/commit
    $start = Get-Date
    $proc2 = Start-Process $hangTestExe `
        -ArgumentList "--store `"$StorePath`" --folder `"D:\NKitFiles\PS1_Iso`" --cancel-after 999 --hang-threshold 30" `
        -NoNewWindow -PassThru

    # Sections process normally then hang in BinaryTransaction.Commit() -> FlushWrite/AtomicCommit.
    # Progress freezes at ~49% (last reported before Dispose/Commit starts).
    $proc2.WaitForExit(120000) | Out-Null
    $env:NKDS_DEBUG_LATENCY = ""
    $env:NKDS_BLOCK_ON_FLUSH = ""
    $elapsed2 = [math]::Round(((Get-Date) - $start).TotalSeconds, 1)

    if (-not $proc2.HasExited) {
        Write-Host "UI-path: HARNESS ITSELF HUNG after ${elapsed2}s - capturing dump"
        $ts = Get-Date -Format "yyyyMMdd_HHmmss"
        $dumpFile = "$DumpDir\ui_hang_${ts}.dmp"
        $id = $proc2.Id
        $cmd = "C:\Windows\System32\comsvcs.dll, MiniDump $id `"$dumpFile`" full"
        try { Start-Process -Wait -NoNewWindow rundll32.exe -ArgumentList $cmd } catch {}
        Stop-Process -Id $proc2.Id -Force -ErrorAction SilentlyContinue
    } elseif ($proc2.ExitCode -eq 0) {
        Write-Host "UI-path: CANCELLED CLEANLY in ${elapsed2}s  (exit 0)"
    } elseif ($proc2.ExitCode -eq 1) {
        Write-Host "UI-path: HANG DETECTED in ${elapsed2}s  (exit 1) - check $DumpDir"
    } else {
        Write-Host "UI-path: exited with code $($proc2.ExitCode) in ${elapsed2}s"
    }
} else {
    Write-Host "UI-path: hangtest.exe not found at $hangTestExe - skipping"
}
