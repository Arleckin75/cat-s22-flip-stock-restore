# Copyright (C) 2026 The CAT S22 Flip AOSP Go project
# SPDX-License-Identifier: Apache-2.0
#
# Puts the official stock CAT S22 Flip V30 firmware back on the phone.
#
# Everything is downloaded by this script from the official sources and
# checked before use:
#   - Android platform-tools (adb, fastboot) from Google (dl.google.com),
#     accepted only with Google's code signature;
#   - CAT's official V29 (full) and V30 (update) packages from Google's OTA
#     server, accepted only with the expected SHA-256.
# The V30 images are rebuilt on this computer exactly as the phone would
# install the update, then compared with the known V30 image hashes. Only
# then is the phone flashed. Flashing ERASES ALL DATA on the phone.
#
# Firmware partitions are written in the bootloader (Windows' own WinUSB driver
# is assigned to it if it has none); system, vendor and product in fastbootd.
#
# Usage: double-click restore-stock-v30.cmd and choose
#   1 - flash stock V30 to the phone, or
#   2 - only download the firmware (build and check the V30 images).
# Without the menu:
#   powershell -ExecutionPolicy Bypass -File restore-stock-v30.ps1 [-Flash | -ImagesOnly] [-WorkDir <folder>]

param(
    [switch]$Flash,
    [switch]$ImagesOnly,
    [string]$WorkDir = (Join-Path $PSScriptRoot 'cat-s22-stock')
)

if (-not $Flash -and -not $ImagesOnly) {
    Write-Host 'CAT S22 Flip: stock V30 firmware' -ForegroundColor Cyan
    Write-Host '  1 - Flash stock V30 to the phone (erases all data on it)'
    Write-Host '  2 - Only download the firmware (build and check the V30 images; the phone is not touched)'
    switch ((Read-Host 'Choose 1 or 2').Trim()) {
        '1' { $Flash = $true }
        '2' { $ImagesOnly = $true }
        default { Write-Host 'Nothing chosen; nothing was done.'; exit 1 }
    }
}

# Native tools (adb, fastboot, curl) write to stderr; exit codes are checked instead.
$ErrorActionPreference = 'Continue'
$ProgressPreference = 'SilentlyContinue'

$PlatformToolsUrl = 'https://dl.google.com/android/repository/platform-tools-latest-windows.zip'
$Packages = @(
    @{ Name = 'v29.zip'; Url = 'https://ota.googlezip.net/packages/ota-api/package/8e554ecf6fdc8c1963d45068e956c7b2a82a6d96.zip';
       Sha256 = 'c22aff2c972e04c757c934cd6689182b398f91e96da4f3a2ec4ef7b83ff0b18d' },
    @{ Name = 'v30.zip'; Url = 'https://ota.googlezip.net/packages/ota-api/package/9a3aee53e9065364e1ddd01d373c0ba9229c27ed.zip';
       Sha256 = '2d40753316e9def49d4aca70ec289480be396a28032703097efdf64e127743fb' }
)
# Stock V30 images (SHA-256), as the phone has them after the official update.
$V30Images = [ordered]@{
    'boot.img'          = '6581701c97d688f9b9e1b808a61ea0d64fd541af873b318f05b7cbdaa1d3c5d7'
    'dtbo.img'          = '59c4c70c21fd10fea1e767fc8f2d986ec931abd9124b7e9846e9f01d3b58bf05'
    'vbmeta.img'        = '63270ac7b94926db43fd0872fa2a316785f1da09d0cce588f894090d90545675'
    'vbmeta_system.img' = 'df258bbd4515e9f29143dc23680892729ce2dd143e2028e25c9a75fc63ccd2e1'
    'modem.img'         = '25b79220c70187b780afe8cf125cba17e687a8467d03451f345d2b958cf92c59'
    'adspso.img'        = 'f37412ebc2e81247411159998ef9895f80441bcba078393a1d5e085333b39e31'
    'system.img'        = '0652b1771c0becce9d5be579a148fcb3f2612c17c6818a77f26997a7fa0a630b'
    'vendor.img'        = '5302fa88dcc222b4d1ae105e243b3f01090852ef6c1b3f80a27a8f91e6cc3b23'
    'product.img'       = 'd3a2f3659708191a3f12f647a1a1ba6c133549436981d752504b19ced483b4c8'
}
# Firmware partitions (the official update writes the same images; *bak are
# the backup copies it also updates).
$FirmwareFlash = @(
    @('boot', 'boot.img'), @('dtbo', 'dtbo.img'), @('dtbobak', 'dtbo.img'),
    @('vbmeta', 'vbmeta.img'), @('vbmetabak', 'vbmeta.img'), @('vbmeta_system', 'vbmeta_system.img'),
    @('modem', 'modem.img'), @('dsp', 'adspso.img')
)
$LogicalPartitions = @('system', 'vendor', 'product')

function Say([string]$text) { Write-Host $text }
function Step([string]$text) { Write-Host ''; Write-Host "== $text" -ForegroundColor Cyan }
function Fail([string]$text) { Write-Host ''; Write-Host "ERROR: $text" -ForegroundColor Red; exit 1 }

function Get-Sha256([string]$path) {
    (Get-FileHash -Algorithm SHA256 -LiteralPath $path -ErrorAction Stop).Hash.ToLowerInvariant()
}

function Get-File([string]$url, [string]$path) {
    # curl.exe ships with Windows 10 (1803) and later; resumes partial files.
    & curl.exe --fail --location --retry 5 --retry-delay 3 --continue-at - --output $path $url
    if ($LASTEXITCODE -ne 0) { Fail "Download failed: $url" }
}

# ---------------------------------------------------------------- setup
Step 'Preparing'
New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null
$drive = Get-PSDrive -Name ((Resolve-Path $WorkDir).Path.Substring(0, 1))
$freeGb = [math]::Round($drive.Free / 1GB, 1)
Say "Work folder: $WorkDir ($freeGb GB free; about 7 GB are needed)"
if ($drive.Free -lt 7GB) { Fail 'Not enough free disk space (need about 7 GB).' }

# ---------------------------------------------------------------- platform-tools
Step 'Android platform-tools (adb, fastboot) from Google'
$tools = Join-Path $WorkDir 'platform-tools'
$fastboot = Join-Path $tools 'fastboot.exe'
$adb = Join-Path $tools 'adb.exe'
if (-not (Test-Path $fastboot)) {
    $zip = Join-Path $WorkDir 'platform-tools.zip'
    Get-File $PlatformToolsUrl $zip
    Expand-Archive -LiteralPath $zip -DestinationPath $WorkDir -Force -ErrorAction Stop
    Remove-Item -LiteralPath $zip
}
foreach ($exe in $fastboot, $adb) {
    $sig = Get-AuthenticodeSignature -LiteralPath $exe
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'O=Google LLC') {
        Fail "$exe is not validly signed by Google ($($sig.Status)). Delete $tools and run again."
    }
}
Say 'adb and fastboot: signed by Google LLC'

# ---------------------------------------------------------------- official packages
Step 'Official CAT packages V29 and V30 (Google OTA server)'
foreach ($p in $Packages) {
    $path = Join-Path $WorkDir $p.Name
    if (-not (Test-Path $path) -or (Get-Sha256 $path) -ne $p.Sha256) {
        Get-File $p.Url $path
        $hash = Get-Sha256 $path
        if ($hash -ne $p.Sha256) {
            Remove-Item -LiteralPath $path
            Fail "$($p.Name) has an unexpected checksum ($hash). It was deleted; run again."
        }
    }
    Say "$($p.Name): checksum OK"
}

# ---------------------------------------------------------------- rebuild V30
Step 'Rebuilding the stock V30 images'
$v29 = Join-Path $WorkDir 'v29'
$v30 = Join-Path $WorkDir 'v30'
$verified = Join-Path $v30 'VERIFIED'
if (-not (Test-Path $verified)) {
    $sources = @(Join-Path $PSScriptRoot 'StockOta.cs') +
        (Get-ChildItem (Join-Path $PSScriptRoot 'third_party\brotli') -Filter *.cs | ForEach-Object { $_.FullName })
    try {
        Add-Type -Path $sources -ReferencedAssemblies 'System.IO.Compression', 'System.IO.Compression.FileSystem' -ErrorAction Stop
        Remove-Item -Recurse -Force -LiteralPath $v29, $v30 -ErrorAction SilentlyContinue
        Say 'Extracting V29:'
        [CatS22.Ota]::ExtractFull((Join-Path $WorkDir 'v29.zip'), $v29)
        Say 'Applying the V30 update:'
        [CatS22.Ota]::ApplyIncremental((Join-Path $WorkDir 'v30.zip'), $v29, $v30)
    } catch {
        Fail ("Rebuilding V30 failed: " + $_.Exception.GetBaseException().Message)
    }
    Say 'Checking the V30 images:'
    foreach ($name in $V30Images.Keys) {
        $hash = Get-Sha256 (Join-Path $v30 $name)
        if ($hash -ne $V30Images[$name]) { Fail "$name does not match stock V30 ($hash)." }
        Say "  $name OK"
    }
    Set-Content -LiteralPath $verified -Value (Get-Date -Format s)
    Remove-Item -Recurse -Force -LiteralPath $v29
} else {
    foreach ($name in $V30Images.Keys) {
        if ((Get-Sha256 (Join-Path $v30 $name)) -ne $V30Images[$name]) {
            Remove-Item -LiteralPath $verified
            Fail "$name changed since it was checked. Run again to rebuild."
        }
    }
}
Say 'All stock V30 images match.'
if ($ImagesOnly) { Say "Images are in $v30 (not flashed)."; exit 0 }

# ---------------------------------------------------------------- phone
# Other Android devices may be connected too (tablets, TVs over the network),
# so every adb and fastboot command names the phone by its serial number. The
# phone reports a different serial in its bootloader than in Android and
# fastbootd, so in fastboot it is recognised by what it reports about itself.
$script:Serial = ''

function Invoke-Fastboot {
    # Output is shown as it comes, so progress of long writes is visible.
    & $fastboot -s $script:Serial @args 2>&1 | ForEach-Object { Say "  $_" }
    if ($LASTEXITCODE -ne 0) { Fail ("fastboot " + ($args -join ' ') + " failed.") }
}

# "fastboot reboot <mode>" waits for a device with the same serial number to
# come back; the phone changes its serial between the bootloader and
# fastbootd, so the command is sent without waiting for it.
function Send-FastbootReboot([string]$target) {
    Say "  Restarting the phone into $target."
    $p = Start-Process -FilePath $fastboot -ArgumentList @('-s', $script:Serial, 'reboot', $target) `
        -NoNewWindow -PassThru
    if (-not $p.WaitForExit(15000)) { $p.Kill() }
    Start-Sleep -Seconds 5
}

function Get-FastbootVar([string]$name, [string]$serial = $script:Serial) {
    $text = (& $fastboot -s $serial getvar $name 2>&1 | ForEach-Object { "$_" }) -join "`n"
    if ($text -match ("(?m)^(\(bootloader\) )?" + [regex]::Escape($name) + ":\s*(\S+)")) { return $Matches[2] }
    return ''
}

# fastbootd reports "product: S22FLIP"; the bootloader reports the generic
# "product: msm8937" but "os-version: LTE_S02113.11_N_S22Flip_...".
function Get-FastbootS22 {
    @(& $fastboot devices 2>$null | ForEach-Object { "$_" } | Where-Object { $_ -match '\S+\s+fastboot' } |
        ForEach-Object { ($_ -split '\s+')[0] } |
        Where-Object { (Get-FastbootVar 'product' $_) -eq 'S22FLIP' -or (Get-FastbootVar 'os-version' $_) -match '_S22Flip_' })
}

function Select-One([string[]]$serials, [string]$what) {
    if ($serials.Count -eq 1) { return $serials[0] }
    Say "Several $what found:"
    $serials | ForEach-Object { Say "  $_" }
    $choice = (Read-Host 'Type the serial number of the CAT S22 Flip').Trim()
    if ($serials -notcontains $choice) { Fail 'Unknown serial number.' }
    return $choice
}

# The bootloader's fastboot device (USB 18D1:D00D) gets no driver from
# Windows. Windows' own WinUSB driver (winusb.inf, signed by Microsoft) works
# for it; it is assigned the way Device Manager would ("Let me pick > WinUsb
# Device"). Nothing is downloaded. Windows asks for administrator permission.
# fastboot finds devices by the Android USB interface GUID; fastbootd announces
# it itself, the bootloader does not, so it is added to the device's settings
# and the device is restarted.
$AndroidUsbInterface = '{F72FE0D4-CBCB-407d-8814-9ED673D0DD6B}'
$script:DriverTried = $false
function Install-BootloaderDriverIfNeeded {
    $devices = @(Get-PnpDevice -PresentOnly -ErrorAction SilentlyContinue |
        Where-Object { $_.InstanceId -like 'USB\VID_18D1&PID_D00D*' })
    $todo = @()
    foreach ($d in $devices) {
        $key = "HKLM:\SYSTEM\CurrentControlSet\Enum\$($d.InstanceId)\Device Parameters"
        $guids = (Get-ItemProperty -LiteralPath $key -Name DeviceInterfaceGUIDs -ErrorAction SilentlyContinue).DeviceInterfaceGUIDs
        if ($d.Status -ne 'OK' -or -not ($guids -contains $AndroidUsbInterface)) { $todo += $d }
    }
    if ($todo.Count -eq 0) { return }
    if ($script:DriverTried) { Fail 'The phone in bootloader mode is still not usable by fastboot after setting up its driver.' }
    $script:DriverTried = $true
    Say 'Setting up Windows'' own WinUSB driver for the phone in bootloader mode.'
    Say 'Windows will ask for administrator permission: allow it.'
    $log = Join-Path $WorkDir 'winusb-install.log'
    Remove-Item -LiteralPath $log -ErrorAction SilentlyContinue
    $helper = Join-Path $PSScriptRoot 'WinUsbDriver.cs'
    $lines = @('$ErrorActionPreference = ''Stop''', 'try {', '$out = @()')
    foreach ($d in $todo) {
        $id = $d.InstanceId
        if ($d.Status -ne 'OK') {
            $lines += "Add-Type -Path '$helper'"
            $lines += "`$out += [CatS22.WinUsbDriver]::Install('$id')"
        }
        $lines += "New-ItemProperty -Force -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Enum\$id\Device Parameters' -Name DeviceInterfaceGUIDs -PropertyType MultiString -Value @('$AndroidUsbInterface') | Out-Null"
        $lines += "`$out += 'Android USB interface set for $id'"
        $lines += "& pnputil.exe /restart-device '$id' | Out-Null"
    }
    $lines += "`$out | Set-Content -LiteralPath '$log'; exit 0"
    $lines += "} catch { `$_.Exception.GetBaseException().Message | Set-Content -LiteralPath '$log'; exit 1 }"
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($lines -join "`n"))
    $p = Start-Process -FilePath 'powershell.exe' -Verb RunAs -Wait -PassThru -WindowStyle Hidden `
        -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', $encoded)
    $message = if (Test-Path $log) { (Get-Content -LiteralPath $log -Raw).Trim() } else { 'no result' }
    if ($p.ExitCode -ne 0) { Fail "Driver setup failed: $message" }
    Say $message
    Start-Sleep -Seconds 3
}

# Waits until the S22 shows up in fastboot (bootloader or fastbootd).
function Wait-S22Fastboot([int]$seconds, [bool]$userspace) {
    for ($i = 0; $i -lt $seconds; $i++) {
        $found = Get-FastbootS22
        foreach ($s in $found) {
            if (((Get-FastbootVar 'is-userspace' $s) -eq 'yes') -eq $userspace) { return $s }
        }
        if (-not $userspace -and $i -ge 3) { Install-BootloaderDriverIfNeeded }
        Start-Sleep -Seconds 1
    }
    return ''
}

# S22 Flip running Android with USB debugging: stock reports model S22_FLIP,
# this project's build S22_Flip (-match ignores case).
function Get-AdbS22 {
    @(& $adb devices -l 2>$null | ForEach-Object { "$_" } |
        Where-Object { $_ -match '^\S+\s+device\s' -and $_ -match 'model:S22_Flip' } |
        ForEach-Object { ($_ -split '\s+')[0] })
}

Step 'Phone'
Say 'Connect the phone with a USB cable. It should be running Android with USB debugging on,'
Say 'or be in fastboot mode (switch off, then Volume Down + Power).'
& $adb start-server *> $null
$androidPhones = Get-AdbS22
if ($androidPhones.Count -gt 0) {
    $serial = Select-One $androidPhones 'CAT S22 Flip phones running Android'
    Say "CAT S22 Flip $serial is running Android: restarting it into the bootloader."
    & $adb -s $serial reboot bootloader
} else {
    if ((& $adb devices 2>$null | Out-String) -match 'unauthorized') {
        Say 'A device asks to allow USB debugging: if it is the S22 Flip, allow it on its screen.'
    }
    $fastbootd = @(Get-FastbootS22 | Where-Object { (Get-FastbootVar 'is-userspace' $_) -eq 'yes' })
    if ($fastbootd.Count -gt 0) {
        $script:Serial = Select-One $fastbootd 'CAT S22 Flip phones in fastbootd'
        Say 'Phone is in fastbootd: restarting it into the bootloader.'
        Send-FastbootReboot bootloader
    }
}
Say 'Waiting for the phone in the bootloader (up to 3 minutes)...'
$script:Serial = Wait-S22Fastboot 180 $false
if (-not $script:Serial) {
    Fail 'Phone not found in the bootloader. Check the cable and the mode, then run again.'
}
Say "Phone found in the bootloader (serial $script:Serial)."
if ((Get-FastbootVar 'unlocked') -ne 'yes') {
    Fail 'The bootloader is locked. Stock firmware can only be written with an unlocked bootloader.'
}
Say 'Bootloader is unlocked.'

Write-Host ''
Write-Host 'The phone will be flashed with stock CAT V30 and ALL DATA ON IT WILL BE ERASED.' -ForegroundColor Yellow
$answer = Read-Host 'Type YES to continue'
if ($answer -cne 'YES') { Fail 'Cancelled, nothing was written to the phone.' }

Step 'Flashing firmware partitions (bootloader)'
foreach ($entry in $FirmwareFlash) {
    Invoke-Fastboot flash $entry[0] (Join-Path $v30 $entry[1]) | Out-Null
}
# /metadata keeps the previous system's encryption and update state; only the
# bootloader can reach it. Stock V30 formats it on first start ("formattable").
if (Get-FastbootVar 'partition-size:metadata') {
    Invoke-Fastboot erase metadata | Out-Null
} else {
    Say '  The bootloader does not list a metadata partition: not erased.'
}

Step 'Flashing system, vendor and product (fastbootd)'
Send-FastbootReboot fastboot
$script:Serial = Wait-S22Fastboot 180 $true
if (-not $script:Serial) { Fail 'Phone did not come up in fastbootd.' }
foreach ($name in $LogicalPartitions) {
    # Recreate each partition so its size follows the stock image.
    & $fastboot -s $script:Serial delete-logical-partition $name 2>&1 | Out-Null
}
foreach ($name in $LogicalPartitions) {
    Invoke-Fastboot create-logical-partition $name 0 | Out-Null
    Invoke-Fastboot flash $name (Join-Path $v30 "$name.img") | Out-Null
}

Step 'Erasing user data'
# Not "fastboot -w": it also erases "cache", which this phone does not have.
# Stock V30 formats the erased /data on first start ("formattable").
Invoke-Fastboot erase userdata | Out-Null

# Optional: lock the bootloader. Offered only here, right after this run wrote
# and checked every verified partition, because a locked phone starts only
# with images signed by CAT and cannot be reflashed while locked.
Step 'Bootloader lock (optional)'
Say 'All verified partitions now hold the stock V30 images, so the bootloader can be locked.'
Say 'A locked phone accepts only firmware signed by CAT. To install another ROM later you must'
Say 'turn on "OEM unlocking" in Developer options and unlock again (which erases all data).'
$lock = Read-Host 'Type LOCK to lock the bootloader now, or press Enter to leave it unlocked'
if ($lock -ceq 'LOCK') {
    Send-FastbootReboot bootloader
    $script:Serial = Wait-S22Fastboot 180 $false
    if (-not $script:Serial) { Fail 'Phone did not come up in the bootloader. It is stock V30 and unlocked; run again to lock.' }
    & $fastboot -s $script:Serial flashing lock 2>&1 | ForEach-Object { Say "  $_" }
    if ($LASTEXITCODE -ne 0) {
        Say '  "flashing lock" was refused; trying "oem lock".'
        & $fastboot -s $script:Serial oem lock 2>&1 | ForEach-Object { Say "  $_" }
    }
    # The bootloader answers at once and then asks on the phone screen; the
    # lock happens only after that choice. Do not touch the phone before it.
    Write-Host ''
    Write-Host 'The phone now asks whether to lock the bootloader.' -ForegroundColor Yellow
    Write-Host 'Choose "Yes" with the volume keys and press Power, then press Enter here.' -ForegroundColor Yellow
    [void](Read-Host 'Press Enter after confirming on the phone')
    $found = Wait-S22Fastboot 20 $false
    if ($found) {
        $script:Serial = $found
        $state = Get-FastbootVar 'unlocked'
        if ($state -eq 'no') { Say 'Bootloader locked.' }
        elseif ($state -eq 'yes') { Say 'The bootloader is still unlocked (the lock was not confirmed or not accepted).' }
        else { Say 'Could not read the lock state.' }
        Invoke-Fastboot reboot | Out-Null
    } else {
        Say 'The phone left fastboot mode (it erases data and restarts after locking).'
        Say 'When it starts, an unlocked phone shows a warning about an unlocked bootloader;'
        Say 'a locked one starts without that warning.'
    }
} else {
    Say 'Bootloader left unlocked.'
    Invoke-Fastboot reboot | Out-Null
}

Write-Host ''
Write-Host 'Done: the phone runs stock CAT V30. The first start takes a few minutes.' -ForegroundColor Green
