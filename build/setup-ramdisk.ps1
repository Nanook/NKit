#Requires -RunAsAdministrator
# Sets up an 8 GB NTFS RAM drive on G: for NKDS hang testing.
# Run from an elevated PowerShell prompt.
# The drive persists until you reboot or run remove-ramdisk.ps1.

param(
    [string] $DriveLetter = "G",
    [int]    $SizeMB = 8192,       # 8 GB - adjust down if RAM is tight
    [string] $Label = "NKDSTEST"
)

$osf = "C:\Program Files\OSFMount\osfmount.com"
if (-not (Test-Path $osf)) {
    Write-Error "OSFMount not found at '$osf'. Install with: winget install PassMark.OSFMount"
    exit 1
}

$mount = "${DriveLetter}:"

# Check drive letter is not already in use
if (Test-Path "${mount}\") {
    Write-Error "Drive ${mount} is already in use. Choose a different letter with -DriveLetter."
    exit 1
}

Write-Host "Creating ${SizeMB} MB RAM drive at ${mount}..."
& $osf -a -t vm -m $mount -s "${SizeMB}M"
if ($LASTEXITCODE -ne 0) {
    Write-Error "osfmount failed (exit $LASTEXITCODE)"
    exit 1
}

Start-Sleep -Seconds 1

Write-Host "Formatting ${mount} as NTFS ($Label)..."
Format-Volume -DriveLetter $DriveLetter -FileSystem NTFS `
    -NewFileSystemLabel $Label -Confirm:$false -Force | Out-Null

# Create test directory structure
New-Item -ItemType Directory -Path "${mount}\Input"  -Force | Out-Null  # source images for add
New-Item -ItemType Directory -Path "${mount}\Store"  -Force | Out-Null  # .nkds index + shards
New-Item -ItemType Directory -Path "${mount}\Output" -Force | Out-Null  # export target

$free = (Get-PSDrive $DriveLetter).Free / 1MB
Write-Host ""
Write-Host "RAM drive ready:"
Write-Host "  ${mount}\Input   - copy source images here"
Write-Host "  ${mount}\Store   - NKDS datastore (index + shards)"
Write-Host "  ${mount}\Output  - export output"
Write-Host "  Free: $([math]::Round($free)) MB"
Write-Host ""
Write-Host "To remove: run build\remove-ramdisk.ps1 -DriveLetter $DriveLetter"
