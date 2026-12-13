ワンマンカーソル Linux 版 (試作) のつかいかた
==============================================

Mac のカーソルとキーボードを、この Linux でも使えるようにする小さなプログラムです。
Windows 版と同じ合図で動くので、Mac 側は今のままで使えます。
Wayland でも X11 でも動きます (仮想のマウスとキーボードを作る方法です)。

■ 用意するもの
- Python 3 (たいていの Linux に入っています)
- onemancursor_linux.py (このファイル1つだけでOK)

■ 最初の準備 (1回だけ)
仮想のマウスとキーボードを作る許可が必要です。ターミナルで次を順に打ちます。

1) uinput を使えるようにする
   sudo modprobe uinput
   echo uinput | sudo tee /etc/modules-load.d/uinput.conf

2) 自分に使う許可を出す
   echo 'KERNEL=="uinput", GROUP="input", MODE="0660"' | sudo tee /etc/udev/rules.d/99-uinput.rules
   sudo usermod -aG input $USER
   sudo udevadm control --reload-rules && sudo udevadm trigger

3) 一度ログアウトして、入り直す (または再起動)

4) ファイアウォールを使っている場合は、UDP 45987 を通す
   例: sudo ufw allow 45987/udp

■ 起動
   python3 onemancursor_linux.py

- 画面に「相方を発見: (Macの名前)」と出れば、Mac とつながっています
- 終了は Ctrl+C です
- 画面の大きさは自動で調べます。ちがうときは、次のように指定します
   python3 onemancursor_linux.py --screen 1920x1080

■ Mac 側の設定
- Mac のメニュー「レイアウトを編集…」を開くと、この Linux (ターミナルに出る名前) が
  タイルとして出ます。実際の並びに合わせてドラッグして置いてください
- 配置は自動で配られます。画面を開いただけでは配られないので、タイルを1つ動かしてください

■ 使い方
- Mac の画面の端からカーソルを押し出すと、Linux に操作が移ります
- Linux の画面の端から、隣のマシンの方向へ押し出すと、そのマシンへ移ります

■ オプション
   --solo             単独モード (カーソルを受け取らず、Mac へ送り返す)
   --name 名前        Mac の画面に出る名前を変える
   --cmd ctrl|super   Mac の ⌘ キーの割り当て (最初は ctrl。⌘+C が Ctrl+C になります)
   --dry-run          何も動かさず、やることを表示するだけ (ためすとき用)
   --code コード      通信に署名する (Mac の「ペアリングコードを表示」の10文字。設定に保存。off でやめる)
                      全端末で同じコードにしてオンにしてください。オンにしていない端末とは、つながらなくなります
設定は ~/.config/OneManCursor/OneManCursor.ini に保存されます (手で直さなくてOK)。

■ 対応していること (Wayland: grim と ImageMagick が必要)
- レイアウト編集のサムネイル: Mac の「レイアウトを編集…」を開いている間、画面の縮小画像
  (幅 320px の JPEG) を返します。必要なもの: grim, ImageMagick (magick)
  ※ 画面の内容がそのまま Mac に送られます。通信は暗号化されません。
- 端の光る表示: カーソルを持っている間、移動できる端に近づくと、行き先のマシンの色で、画面の端が光ります
  (Mac / Windows 版と同じ見た目)。下の「画面で確認」と同じ Omarchy プラグインを使います。
- バーの状態表示: Omarchy のバー(右側)に、ワンマンカーソルのアイコン(丸い線の「ワ」)が出ます。
  薄い=相手なし / ふつう=つながっている / 青=ここで操作中・他へ渡し中。マウスを乗せると、台数や「署名」の有無が出ます。
  アプリが止まると、約1分で消えます。バーのウィジェット一覧に「OneManCursor」が出るので、見えなければ追加してください。
- 「画面で確認」: Mac のボタンで、この画面に名前入りの色付きオーバーレイを 1.6 秒出します。
  Omarchy なら omarchy-identify-plugin/ を ~/.config/omarchy/plugins/onemancursor.identify/
  にコピーして(更新するときも、上書きコピーします)、次を実行します:
     omarchy plugin enable onemancursor.identify
  (Omarchy のシェルを再起動すると有効になります。omarchy-restart-shell)
  このプラグインがない環境では、この合図は何も起こさず無視されます。

■ まだ対応していないこと
- Mission Control / タスクビューの連動、検索の連動、Finder スワイプ、リモート再起動
  (これらの合図が届いても、何もせず無視します)
- カーソルが見えない PC 用の「偽カーソル」 (ふつうのデスクトップでは本物が出ます)
- 日本語の変換中の文字は渡りません (Windows 版と同じ。英字入力がおすすめです)

■ 起動時に自動で始める (Omarchy / Hyprland の例)
  起動用スクリプトを作り、~/.config/hypr/autostart.lua に次を足します:
     o.exec_on_start(os.getenv("HOME") .. "/.local/bin/onemancursor-start")
  onemancursor-start の中身:
     #!/bin/bash
     pgrep -f "onemancursor_linux.py" >/dev/null && exit 0
     exec python3 -u -I "$HOME/.local/share/onemancursor/onemancursor_linux.py" >>"$HOME/.local/state/onemancursor.log" 2>&1

■ 注意
- 通信に認証はありません。家庭内 LAN 専用の試作です
- うまく動かないとき: 「/dev/uinput を開けませんでした」と出たら、上の「最初の準備」を
  もう一度確かめてください (とくに、ログアウトして入り直したか)
