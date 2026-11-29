@echo off
rem Copyright (C) 2026 The CAT S22 Flip AOSP Go project
rem SPDX-License-Identifier: Apache-2.0
rem Starts restore-stock-v30.ps1. Windows does not run downloaded PowerShell
rem scripts on double-click; this allows only this one script to run.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0restore-stock-v30.ps1" %*
echo.
pause
