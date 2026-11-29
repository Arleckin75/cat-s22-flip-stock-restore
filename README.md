# CAT S22 Flip: back to stock V30 (Windows)

[Русская версия](README.ru.md)

A script that puts the official stock firmware **V30**
(`LTE_S02113.11_N_S22Flip_0.030.03`, Android 11) back on a **CAT S22 Flip**,
for example after a custom ROM.

It does everything itself. You download only this script; it gets the rest from
official sources and checks each download before using it:

| What | From | Check |
| --- | --- | --- |
| adb and fastboot (Android platform-tools) | Google, `dl.google.com` | Google's code signature |
| CAT's V29 (full) and V30 (update) packages | Google's OTA server, `ota.googlezip.net` | SHA-256 |

No CAT files are stored in this repository.

> **Flashing erases all data on the phone.** The script asks you to type `YES`
> before it writes anything.

## Requirements

- Windows 10 (1803 or later) or Windows 11. Nothing to install: the script
  uses PowerShell, `curl.exe` and the C# compiler that come with Windows.
- About 7 GB of free disk space next to the script.
- A CAT S22 Flip with an **unlocked bootloader**, and a USB cable.
- Internet access (about 1.3 GB to download once).

## Use

1. Download this repository (Code > Download ZIP) and unpack it into a folder.
2. On the phone, if it runs Android, turn on USB debugging (Settings >
   System > Developer options). Otherwise switch it off and start it with
   Volume Down + Power (fastboot mode).
3. Connect the phone and double-click `restore-stock-v30.cmd`. Choose
   `1` to flash stock V30 to the phone, or `2` to only download the firmware
   (the V30 images are built and checked in `cat-s22-stock\v30\`; the phone is
   not touched).
4. Follow the messages. Windows asks once for administrator permission if the
   phone needs a USB driver (see below). Type `YES` when asked.
5. At the end the script asks whether to lock the bootloader. Press Enter to
   keep it unlocked. To lock it, type `LOCK`; **the phone then shows its own
   question: choose "Yes" with the volume keys and press Power**, then press
   Enter in the script window. Without the confirmation on the phone the
   bootloader stays unlocked.

The first start of the stock firmware takes a few minutes.

## What it does

1. Downloads platform-tools and the V29 and V30 packages into
   `cat-s22-stock\` next to the script, and checks them. Files already there are
   reused.
2. Rebuilds the V30 images on the computer the way the phone installs the
   official update: it unpacks V29 and applies the V30 update block by block.
   Every source and target hash in the packages is checked, and the nine
   resulting images (boot, dtbo, vbmeta, vbmeta_system, modem, dsp, system,
   vendor, product) are compared with the known stock V30 hashes. Any mismatch
   stops the script before the phone is touched.
3. Finds the S22 Flip among the connected devices (other phones, tablets or TVs
   are left alone) and restarts it into the bootloader.
4. In the bootloader: writes boot, dtbo (and its backup), vbmeta (and its
   backup), vbmeta_system, modem and dsp, and erases metadata.
5. In fastbootd: writes system, vendor and product and erases user data.
6. Optionally locks the bootloader: type `LOCK` when asked, then confirm on the
   phone ("Yes" with the volume keys, Power to select) and press Enter in the
   script window; press Enter instead of `LOCK` to leave it unlocked. The lock
   happens only after the confirmation on the phone. This is offered only at the end of a
   run, after every verified partition was written with checked stock images,
   because a locked phone starts only with firmware signed by CAT and cannot be
   reflashed while locked. To install another ROM later, turn on "OEM
   unlocking" in Developer options and unlock again (this erases all data).
7. Restarts the phone.

### USB driver

In bootloader mode the phone is the USB device `18D1:D00D`, for which Windows
has no driver (Device Manager shows "Android" with a warning). The script
assigns Windows' own WinUSB driver to it, the same as choosing "WinUsb Device"
by hand in Device Manager, and adds the Android USB interface so fastboot can
find it. Nothing is downloaded for this; Windows asks for administrator
permission once.

## Options

```
powershell -ExecutionPolicy Bypass -File restore-stock-v30.ps1 -Flash
powershell -ExecutionPolicy Bypass -File restore-stock-v30.ps1 -ImagesOnly
```

The same as menu items 1 and 2, without the menu. `-WorkDir <folder>` puts the
downloads and images elsewhere.

## Status

Tested on one CAT S22 Flip (Windows 11), starting from a custom ROM: image
rebuild (all nine images match stock V30), USB driver setup, writing in the
bootloader and in fastbootd, erasing data. After the run the phone started
into stock V30 (2026-11-29).

Locking the bootloader (step 6) was confirmed on the same phone: it locked and
started into stock V30.

Linux: not available yet.

## Files

| File | Purpose |
| --- | --- |
| `restore-stock-v30.cmd` | Starts the script with a double-click |
| `restore-stock-v30.ps1` | The script |
| `StockOta.cs` | Rebuilds the images: full and incremental block OTA, bsdiff, imgdiff, bzip2 |
| `WinUsbDriver.cs` | Assigns Windows' WinUSB driver to the bootloader device |
| `third_party/brotli/` | Google's Brotli decoder for C# (MIT), unmodified |

## License

This project's files: Apache License 2.0 (see [LICENSE](LICENSE)).
`third_party/brotli`: MIT, see [third_party/brotli/LICENSE](third_party/brotli/LICENSE).

CAT, S22 Flip and the stock firmware belong to their owners. This project is
not affiliated with CAT, Bullitt Group or Google.
