#Requires -RunAsAdministrator
# Cleanly removes the NKDS test RAM drive.

param(
    [string] $DriveLetter = "G"
)

$osf = "C:\Program Files\OSFMount\osfmount.com"
if (-not (Test-Path $osf)) {
    Write-Error "OSFMount not found at '$osf'."
    exit 1
}

$mount = "${DriveLetter}:"
Write-Host "Unmounting RAM drive ${mount}..."
& $osf -d -m $mount
if ($LASTEXITCODE -eq 0) {
    Write-Host "RAM drive ${mount} removed."
} else {
    Write-Error "Failed to remove ${mount} (exit $LASTEXITCODE). It may already be gone."
}
