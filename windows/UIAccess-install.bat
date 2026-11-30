@echo off
rem UIAccess-install.ps1 を実行します(管理者権限の確認が出ます)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0UIAccess-install.ps1"
pause
