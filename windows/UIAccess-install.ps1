# ワンマンカーソル: スタートメニューの上にも偽カーソルを出すための導入スクリプト
# 同じフォルダの OneManCursor-UIAccess.exe に、このPC用の自己署名で署名し、
# C:\Program Files\OneManCursor へ置きます。管理者権限が必要です(自動で確認が出ます)。
$ErrorActionPreference = 'Stop'
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) {
    Start-Process powershell -Verb RunAs -ArgumentList '-NoExit', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`""
    exit
}
$log = Join-Path $env:TEMP 'OneManCursor-install.log'
try { Start-Transcript -Path $log -Force | Out-Null } catch { }
try {
    $src = Join-Path $PSScriptRoot 'OneManCursor-UIAccess.exe'
    if (-not (Test-Path $src)) { throw "OneManCursor-UIAccess.exe が見つかりません: $src" }

    Get-Process -Name 'OneManCursor' -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Seconds 1

    $dir = Join-Path $env:ProgramFiles 'OneManCursor'
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    $dst = Join-Path $dir 'OneManCursor.exe'
    Copy-Item $src $dst -Force

    # 今までの設定(マシン ID・隣の記憶)を引き継ぐ。ID が変わると Mac 側で別の端末に見える
    $oldIni = Join-Path $PSScriptRoot 'OneManCursor.ini'
    $newDir = Join-Path $env:APPDATA 'OneManCursor'
    $newIni = Join-Path $newDir 'OneManCursor.ini'
    if ((Test-Path $oldIni) -and -not (Test-Path $newIni)) {
        New-Item -ItemType Directory -Path $newDir -Force | Out-Null
        Copy-Item $oldIni $newIni
        Write-Host "設定を引き継ぎました: $newIni"
    }
    elseif (-not (Test-Path $oldIni) -and -not (Test-Path $newIni)) {
        Write-Host '注意: 以前の設定(OneManCursor.ini)が見つからないため、新しい端末として認識されます。以前使っていたフォルダの OneManCursor.ini を、このスクリプトと同じフォルダに置いて、もう一度実行してください。' -ForegroundColor Yellow
    }

    # このPC用の署名用証明書(なければ作る)
    $subject = 'CN=OneManCursor Local'
    $cert = Get-ChildItem Cert:\LocalMachine\My | Where-Object { $_.Subject -eq $subject -and $_.HasPrivateKey } | Select-Object -First 1
    if (-not $cert) {
        $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject $subject -CertStoreLocation Cert:\LocalMachine\My -NotAfter (Get-Date).AddYears(10)
    }
    $cer = Join-Path $env:TEMP 'OneManCursorLocal.cer'
    Export-Certificate -Cert $cert -FilePath $cer | Out-Null
    Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
    Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\TrustedPublisher | Out-Null
    Remove-Item $cer -Force

    $sig = Set-AuthenticodeSignature -FilePath $dst -Certificate $cert
    if ($sig.Status -ne 'Valid') { throw "署名の確認に失敗しました: $($sig.Status) $($sig.StatusMessage)" }

    Write-Host ''
    Write-Host "導入できました: $dst"
    Write-Host 'スタートメニューの上にも偽カーソルが出ます。'
    Write-Host '起動時に自動で起動するには、トレイのメニューで「Windows 起動時に自動で起動」にチェックを入れてください。'
    # 管理者権限を引き継がないよう、エクスプローラー経由で起動する
    Start-Process explorer.exe -ArgumentList "`"$dst`""
}
catch {
    Write-Host ''
    Write-Host "失敗しました: $_" -ForegroundColor Red
}
Write-Host "ログ: $log"
try { Stop-Transcript | Out-Null } catch { }
Read-Host 'Enter キーで閉じます'
