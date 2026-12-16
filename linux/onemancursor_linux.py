#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
ワンマンカーソル Linux 版 (試作) - Mac から操作を受け取る「参加者」役

Windows 版 (windows/OneManCursor.cs) と同じ合図 (UDP 45987 / "FSWIPE1 ...") をやり取りし、
Mac から届いたカーソルとキーボードの操作を、この Linux の画面で再現します。
Wayland でも X11 でも動くよう、/dev/uinput の仮想マウス・仮想キーボードを使います。

役割:
  - カーソル共有の参加者 (受け取る / 隣へ中継する / 端を越えたら返す)
  - Mac が配るレイアウト (assign) を覚える
  - 切り替え連動・検索連動・スワイプ・再起動の合図は、まだ対応していません (無視します)

設定ファイル: ~/.config/OneManCursor/OneManCursor.ini
  name=表示名 / id=自分のID(自動生成) / links=隣の割り当て(自動) / push=端の押し込み量(px、0=即時)
  screen=1920x1080 (画面の大きさ。空なら xrandr で調べる) / cmd=ctrl か super (Mac の⌘の割り当て)
"""

import argparse
import colorsys
import fcntl
import hashlib
import hmac
import os
import random
import re
import socket
import string
import struct
import subprocess
import sys
import threading
import time

PORT = 45987
MAGIC = "FSWIPE1 "
BUILD_TAG = "Linux Build 20261217-3"
HELD_TIMEOUT_SEC = 6.0
LINK_TOLERANCE = 45          # 署名の時刻の許容差(秒)
CODE_ALPHABET = "23456789ABCDEFGHJKMNPQRSTVWXYZ"

# ---- Linux の入力イベント番号 (linux/input-event-codes.h) ----
EV_SYN, EV_KEY, EV_REL, EV_ABS = 0, 1, 2, 3
REL_HWHEEL, REL_WHEEL, REL_WHEEL_HI_RES = 6, 8, 11
ABS_X, ABS_Y = 0, 1
BTN_LEFT, BTN_RIGHT, BTN_MIDDLE = 0x110, 0x111, 0x112
ABS_RANGE = 32767

KEY_ESC, KEY_LEFTCTRL, KEY_LEFTSHIFT, KEY_RIGHTSHIFT = 1, 29, 42, 54
KEY_LEFTALT, KEY_RIGHTCTRL, KEY_RIGHTALT = 56, 97, 100
KEY_LEFTMETA, KEY_RIGHTMETA = 125, 126

# uinput の ioctl 番号
UI_DEV_CREATE = 0x5501
UI_DEV_DESTROY = 0x5502
UI_SET_EVBIT = 0x40045564
UI_SET_KEYBIT = 0x40045565
UI_SET_RELBIT = 0x40045566
UI_SET_ABSBIT = 0x40045567

# Mac のキーコード → Linux のキーコード (Windows 版と同じ範囲の主なキー)
MAC_TO_LINUX = {
    # 英字
    0: 30, 1: 31, 2: 32, 3: 33, 4: 35, 5: 34, 6: 44, 7: 45, 8: 46, 9: 47,
    11: 48, 12: 16, 13: 17, 14: 18, 15: 19, 16: 21, 17: 20, 31: 24, 32: 22,
    34: 23, 35: 25, 37: 38, 38: 36, 40: 37, 45: 49, 46: 50,
    # 数字
    18: 2, 19: 3, 20: 4, 21: 5, 23: 6, 22: 7, 26: 8, 28: 9, 25: 10, 29: 11,
    # 操作キー
    49: 57, 36: 28, 53: 1, 48: 15, 51: 14, 117: 111, 115: 102, 119: 107,
    116: 104, 121: 109, 123: 105, 124: 106, 125: 108, 126: 103,
    # 記号
    33: 26, 30: 27, 41: 39, 39: 40, 43: 51, 47: 52, 44: 53, 42: 43, 27: 12,
    24: 13, 50: 41,
    # ファンクション
    122: 59, 120: 60, 99: 61, 118: 62, 96: 63, 97: 64, 98: 65, 100: 66,
    101: 67, 109: 68, 103: 87, 111: 88,
    # 修飾キー (⌘ は起動時の設定で差し替える)
    57: 58, 56: KEY_LEFTSHIFT, 60: KEY_RIGHTSHIFT, 58: KEY_LEFTALT, 61: KEY_RIGHTALT,
    59: KEY_LEFTCTRL, 62: KEY_RIGHTCTRL,
}
# 修飾キーの状態ビット (Mac の flags)
MOD_BIT = {56: 0x20000, 60: 0x20000, 59: 0x40000, 62: 0x40000,
           58: 0x80000, 61: 0x80000, 55: 0x100000, 54: 0x100000}
ALL_MOD_KEYS = [KEY_LEFTSHIFT, KEY_RIGHTSHIFT, KEY_LEFTCTRL, KEY_RIGHTCTRL,
                KEY_LEFTALT, KEY_RIGHTALT, KEY_LEFTMETA, KEY_RIGHTMETA]


def normalize_code(text):
    """ペアリングコード(10文字)を正規化する。形が正しくなければ None"""
    c = "".join(ch for ch in text.upper() if ch not in "- \t")
    return c if len(c) == 10 and all(ch in CODE_ALPHABET for ch in c) else None


def log(msg):
    print(time.strftime("%H:%M:%S ") + msg, flush=True)


# ===================================================================
# 出力側: 仮想マウス・仮想キーボード
# ===================================================================
class DryOutput:
    """試験用。実際には何も動かさず、やることを画面に出す。"""

    def __init__(self, width, height):
        self.w, self.h = width, height

    def move(self, x, y):
        log("[出力] カーソル移動 (%d, %d)" % (x, y))

    def button(self, b, down):
        log("[出力] ボタン %s %s" % (b, "押す" if down else "離す"))

    def wheel(self, dy):
        log("[出力] スクロール %s" % dy)

    def key(self, code, down):
        log("[出力] キー %d %s" % (code, "押す" if down else "離す"))

    def close(self):
        pass


class UInputOutput:
    """/dev/uinput に仮想の絶対座標マウスと仮想キーボードを作る。"""

    def __init__(self, width, height):
        self.w, self.h = width, height
        self.wheel_rest = 0.0
        self.kb = self._create(b"OneManCursor Keyboard", keys=range(1, 249), rels=(), abss=())
        self.mouse = self._create(b"OneManCursor Pointer",
                                  keys=(BTN_LEFT, BTN_RIGHT, BTN_MIDDLE),
                                  rels=(REL_WHEEL, REL_HWHEEL, REL_WHEEL_HI_RES),
                                  abss=(ABS_X, ABS_Y))
        time.sleep(0.3)  # 端末がデバイスを認識するまで少し待つ

    @staticmethod
    def _create(name, keys, rels, abss):
        fd = os.open("/dev/uinput", os.O_WRONLY | os.O_NONBLOCK)
        fcntl.ioctl(fd, UI_SET_EVBIT, EV_KEY)
        for k in keys:
            fcntl.ioctl(fd, UI_SET_KEYBIT, k)
        if rels:
            fcntl.ioctl(fd, UI_SET_EVBIT, EV_REL)
            for r in rels:
                fcntl.ioctl(fd, UI_SET_RELBIT, r)
        absmax = [0] * 64
        if abss:
            fcntl.ioctl(fd, UI_SET_EVBIT, EV_ABS)
            for a in abss:
                fcntl.ioctl(fd, UI_SET_ABSBIT, a)
                absmax[a] = ABS_RANGE
        zeros = [0] * 64
        # struct uinput_user_dev: name[80], input_id(4 x u16), ff_effects_max, absmax/min/fuzz/flat[64]
        dev = struct.pack("80sHHHHI", name, 0x03, 0x1209, 0x0001, 1, 0)
        dev += struct.pack("64i", *absmax) + struct.pack("64i", *zeros)
        dev += struct.pack("64i", *zeros) + struct.pack("64i", *zeros)
        os.write(fd, dev)
        fcntl.ioctl(fd, UI_DEV_CREATE)
        return fd

    @staticmethod
    def _emit(fd, events):
        buf = b"".join(struct.pack("llHHi", 0, 0, t, c, v) for (t, c, v) in events)
        buf += struct.pack("llHHi", 0, 0, EV_SYN, 0, 0)
        os.write(fd, buf)

    def move(self, x, y):
        ax = int(max(0, min(1, x / max(1, self.w - 1))) * ABS_RANGE)
        ay = int(max(0, min(1, y / max(1, self.h - 1))) * ABS_RANGE)
        self._emit(self.mouse, [(EV_ABS, ABS_X, ax), (EV_ABS, ABS_Y, ay)])

    def button(self, b, down):
        code = {0: BTN_LEFT, 1: BTN_RIGHT, 2: BTN_MIDDLE}.get(b, BTN_LEFT)
        self._emit(self.mouse, [(EV_KEY, code, 1 if down else 0)])

    def wheel(self, dy):
        # Windows 版と同じ感触 (dy * 6 が 120 = 1 ノッチ)
        hi = int(dy * 6)
        self.wheel_rest += hi / 120.0
        notches = int(self.wheel_rest)
        self.wheel_rest -= notches
        ev = [(EV_REL, REL_WHEEL_HI_RES, hi)]
        if notches:
            ev.append((EV_REL, REL_WHEEL, notches))
        self._emit(self.mouse, ev)

    def key(self, code, down):
        self._emit(self.kb, [(EV_KEY, code, 1 if down else 0)])

    def close(self):
        for fd in (self.kb, self.mouse):
            try:
                fcntl.ioctl(fd, UI_DEV_DESTROY)
                os.close(fd)
            except OSError:
                pass


# ===================================================================
# 画面の大きさ
# ===================================================================
def detect_screen():
    try:
        out = subprocess.check_output(["xrandr", "--current"], text=True,
                                      stderr=subprocess.DEVNULL, timeout=3)
        m = re.search(r"current (\d+) x (\d+)", out)
        if m:
            return int(m.group(1)), int(m.group(2))
    except Exception:
        pass
    return None


# ===================================================================
# 本体
# ===================================================================
class Link:
    def __init__(self, direction, spec):
        self.dir = direction
        self.spec = spec

    @property
    def id(self):
        return self.spec.split("@")[0]

    def span(self):
        p = self.spec.split("@")
        if len(p) == 3:
            try:
                a, b = float(p[1]), float(p[2])
                return min(a, b), max(a, b)
            except ValueError:
                pass
        return 0.0, 1.0


def opposite(d):
    return {"right": "left", "left": "right", "up": "down", "down": "up"}.get(d)


class App:
    def __init__(self, out, width, height, cfg_path, args):
        self.out = out
        self.W, self.H = width, height
        self.cfg_path = cfg_path
        self.kv = {}
        self.links = []
        self.color_map = {}
        self.peers = {}        # id -> 名前
        self.peer_ips = {}     # id -> IP
        self.seen = {}         # 重複の判定 (出来事系は3回届く)
        self.lock = threading.RLock()
        self.seq = 0
        self.holding = False
        self.came_from = None
        self.forward_to = None
        self.cursor_at = None
        self.vx = self.vy = 0.0
        self.push_px = 0
        self.acc = {"right": 0.0, "left": 0.0, "down": 0.0, "up": 0.0}
        self.solo = bool(args.solo)
        self.held_keys = set()
        self.held_buttons = set()
        self.held_mods = set()   # Mac の修飾キーコード
        self.last_remote = time.time()
        self.keymap = dict(MAC_TO_LINUX)
        self.code = None         # 署名に使うコード (設定にあるときだけ署名する)
        self.last_reject = 0.0
        self.glow_key = "none"
        self.peer_seen = {}      # id -> 最後に合図を受けた時刻
        self.status_key = ""
        self.status_at = 0.0

        self.load_config()
        if args.name:
            self.name = args.name
        cmd_mode = (args.cmd or self.kv.get("cmd") or "ctrl").lower()
        cmd_key = KEY_LEFTMETA if cmd_mode == "super" else KEY_LEFTCTRL
        self.keymap[55] = cmd_key
        self.keymap[54] = KEY_RIGHTMETA if cmd_mode == "super" else KEY_RIGHTCTRL
        log("⌘ キーの割り当て: " + ("Super (Windows キー)" if cmd_mode == "super" else "Ctrl"))

        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self.sock.setsockopt(socket.SOL_SOCKET, socket.SO_BROADCAST, 1)
        self.sock.bind(("", PORT))

    # ---- 設定 ----
    def load_config(self):
        os.makedirs(os.path.dirname(self.cfg_path), exist_ok=True)
        if os.path.exists(self.cfg_path):
            with open(self.cfg_path, encoding="utf-8") as f:
                for line in f:
                    t = line.strip()
                    if not t or t[0] in ";#":
                        continue
                    if "=" in t:
                        k, v = t.split("=", 1)
                        self.kv[k.strip().lower()] = v.strip()
        new_id = False
        if not self.kv.get("id"):
            self.kv["id"] = "".join(random.choice("0123456789abcdef") for _ in range(8))
            new_id = True
        self.id = self.kv["id"]
        self.name = self.kv.get("name") or socket.gethostname()
        for tok in self.kv.get("links", "").split(";"):
            if "=" in tok:
                d, spec = tok.split("=", 1)
                if spec:
                    self.links.append(Link(d, spec))
        for tok in self.kv.get("colors", "").split(";"):
            if "=" in tok:
                k, v = tok.split("=", 1)
                self.color_map[k] = v
        try:
            self.push_px = int(self.kv.get("push", "") or 0)
        except ValueError:
            self.push_px = 0
        if self.kv.get("solo") == "1":
            self.solo = True
        if self.kv.get("secure") == "1":
            self.code = normalize_code(self.kv.get("code", ""))
        if new_id:
            self.save_config()

    def save_config(self):
        try:
            self.kv["links"] = ";".join(l.dir + "=" + l.spec for l in self.links)
            lines = ["; ワンマンカーソル Linux 設定 (隣は自動でも覚えます)",
                     "name=" + self.name,
                     "id=" + self.id,
                     "links=" + self.kv.get("links", ""),
                     "colors=" + self.kv.get("colors", ""),
                     "push=" + self.kv.get("push", ""),
                     "solo=" + ("1" if self.solo else ""),
                     "screen=" + self.kv.get("screen", ""),
                     "code=" + self.kv.get("code", ""),
                     "secure=" + self.kv.get("secure", ""),
                     "cmd=" + self.kv.get("cmd", "")]
            with open(self.cfg_path, "w", encoding="utf-8") as f:
                f.write("\n".join(lines) + "\n")
        except OSError as e:
            log("設定を書けませんでした: %s" % e)

    # ---- 通信の署名 ----
    # 合図の末尾に " ~<時刻>.<署名>" を付ける。署名は HMAC-SHA256(コード, 本文|時刻) の先頭12バイト(24桁)。
    # コードがあるとき、署名の無い・合わない・時刻が±45秒以上ずれた合図は捨てる。
    # shortcut: 有効な時間内(45秒)の使い回しは防げない、必要なら連番の記録を足す
    def _mac(self, core, ts):
        return hmac.new(self.code.encode(), ("%s|%d" % (core, ts)).encode("utf-8"),
                        hashlib.sha256).hexdigest()[:24]

    def sign(self, text):
        if not self.code:
            return text
        ts = int(time.time())
        return "%s ~%d.%s" % (text, ts, self._mac(text, ts))

    def open_packet(self, s):
        """署名を外した本文を返す。None なら捨てる"""
        core, ts, sig = s, 0, None
        i = s.rfind(" ~")
        if i >= 0:
            m = re.fullmatch(r"(\d+)\.([0-9a-f]{24})", s[i + 2:])
            if m:
                core, ts, sig = s[:i], int(m.group(1)), m.group(2)
        if not self.code:
            return core
        if sig is None or abs(time.time() - ts) > LINK_TOLERANCE:
            return None
        return core if hmac.compare_digest(self._mac(core, ts), sig) else None

    # ---- 送信 ----
    def _send_bytes(self, data, body):
        ip = "255.255.255.255"
        parts = body.split(" ")
        if len(parts) >= 2 and parts[1] in self.peer_ips:
            ip = self.peer_ips[parts[1]]
        try:
            self.sock.sendto(data, (ip, PORT))
        except OSError:
            pass

    def send_fast(self, body):
        with self.lock:
            self.seq += 1
            seq = self.seq
        data = self.sign(MAGIC + self.id + " " + str(seq) + " " + body).encode("utf-8")
        if body.startswith("mv "):
            self._send_bytes(data, body)
            return

        # 出来事系は落とすと致命的なので3回送る (受け側で重複を捨てる)
        def burst():
            for i in range(3):
                self._send_bytes(data, body)
                if i < 2:
                    time.sleep(0.01)
        threading.Thread(target=burst, daemon=True).start()

    # ---- 画面で確認 (identify) と サムネイル (threq / thimg) ----
    def show_identify(self):
        """Mac の「画面で確認」: この画面に名前入りの色付きオーバーレイを 1.6 秒出す。"""
        color = self.color_map.get(self.id) or "#0078D7"
        if not re.fullmatch(r"#[0-9A-Fa-f]{6}", color):
            color = "#0078D7"
        name = (self.name or "Linux")[:60]
        try:
            subprocess.Popen(["omarchy-shell", "onemancursor", "identify", name, color],
                             stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        except OSError as e:
            log("画面で確認を出せませんでした: %s" % e)

    def send_thumb(self, to):
        """Mac のレイアウト編集からの threq に、320px 幅の JPEG を thimg で返す (2秒に1回まで)。"""
        now = time.time()
        if now - getattr(self, "last_thumb", 0) < 2:
            return
        self.last_thumb = now
        threading.Thread(target=self._thumb_worker, args=(to,), daemon=True).start()

    def _thumb_worker(self, to):
        import base64
        try:
            png = subprocess.check_output(["grim", "-t", "png", "-l", "0", "-"],
                                          stderr=subprocess.DEVNULL, timeout=6)
            jpg = subprocess.run(["magick", "png:-", "-resize", "320x", "-quality", "55", "jpeg:-"],
                                 input=png, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                 timeout=6, check=True).stdout
        except (OSError, subprocess.SubprocessError) as e:
            log("サムネイルを作れませんでした: %s" % e)
            return
        b64 = base64.b64encode(jpg).decode("ascii")
        tid = "".join(random.choice("0123456789abcdef") for _ in range(8))
        total = (len(b64) + 799) // 800
        for i in range(total):
            self.send_fast("thimg %s %s %d %d %s" % (to, tid, i, total, b64[i * 800:(i + 1) * 800]))
            time.sleep(0.004)

    def send_hello(self):
        data = self.sign(MAGIC + self.id + " 0 hello " + self.name + " %dx%d" % (self.W, self.H)).encode("utf-8")
        try:
            self.sock.sendto(data, ("255.255.255.255", PORT))
        except OSError:
            pass

    # ---- 端の光る表示 (Omarchy プラグイン onemancursor.identify の glow) ----
    GLOW_NEAR_PX = 56

    def peer_color(self, pid):
        hx = self.color_map.get(pid)
        if hx and re.fullmatch(r"#[0-9A-Fa-f]{6}", hx):
            return hx
        # Mac 版と同じ既定色: ID の djb2 ハッシュ → 色相、彩度 0.65・明度 0.95
        h = 5381
        for ch in pid:
            h = (h * 33 + ord(ch)) & 0xFFFFFFFFFFFFFFFF
        r, g, b = colorsys.hsv_to_rgb((h % 360) / 360.0, 0.65, 0.95)
        return "#%02x%02x%02x" % (int(r * 255), int(g * 255), int(b * 255))

    def update_glow(self):
        """持っている間、端の近くに来たら、移動先を全部、その相手の色で光らせる"""
        spec = "none"
        if self.holding and self.forward_to is None and self.links:
            x, y = self.vx, self.vy
            dist = {"left": x, "right": self.W - x, "up": y, "down": self.H - y}
            if any(dist.get(l.dir, 1e9) <= self.GLOW_NEAR_PX for l in self.links):
                spec = ";".join("%s,%.4f,%.4f,%s" % (l.dir, l.span()[0], l.span()[1], self.peer_color(l.id))
                                for l in self.links)
        if spec == self.glow_key:
            return
        self.glow_key = spec
        try:
            subprocess.Popen(["omarchy-shell", "onemancursor", "glow", spec],
                             stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        except OSError:
            pass  # プラグインの無い環境では、何も出さない

    # ---- 右上の状態表示 (プラグインの status) ----
    def push_status(self):
        """変わったときと30秒ごとに、状態をプラグインへ送る (プラグインが入れ替わっても戻るように)"""
        now = time.time()
        with self.lock:
            n = sum(1 for t in self.peer_seen.values() if now - t < 20)
            st = "here" if self.holding else ("away" if self.forward_to else ("ok" if n else "none"))
        key = "%s,%d,%d" % (st, n, 1 if self.code else 0)
        if key == self.status_key and now - self.status_at < 30:
            return
        self.status_key, self.status_at = key, now
        try:
            subprocess.Popen(["omarchy-shell", "onemancursor", "status", key],
                             stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        except OSError:
            pass

    # ---- 隣の管理 ----
    def find_link(self, d, ratio):
        for l in self.links:
            if l.dir != d:
                continue
            s, e = l.span()
            if s - 0.001 <= ratio <= e + 0.001:
                return l
        return None

    def find_link_to(self, pid):
        for l in self.links:
            if l.id == pid:
                return l
        return None

    def dir_of(self, pid):
        l = self.find_link_to(pid)
        return l.dir if l else None

    def peer_name(self, pid):
        return self.peers.get(pid, "相手")

    def learn_neighbor(self, d, pid):
        for l in self.links:
            if l.dir == d and l.id == pid:
                return
        self.links = [l for l in self.links if l.id != pid and l.dir != d]
        self.links.append(Link(d, pid))
        self.save_config()
        log("カーソル共有: 隣 (%s) に %s を覚えました" % (d, self.peer_name(pid)))

    def handle_assign(self, args):
        new_links, new_colors = [], {}
        for t in args:
            if t.startswith("c:"):
                kv = t[2:]
                if "=" in kv:
                    k, v = kv.split("=", 1)
                    new_colors[k] = v
                continue
            if "=" not in t:
                continue
            d, spec = t.split("=", 1)
            if d in ("left", "right", "up", "down") and spec:
                new_links.append(Link(d, spec))
        self.links = new_links
        if new_colors:
            self.color_map = new_colors
            self.kv["colors"] = ";".join(k + "=" + v for k, v in new_colors.items())
        self.save_config()
        log("レイアウト: 割り当てを受けました")

    # ---- カーソル ----
    def warp(self):
        self.out.move(self.vx, self.vy)

    def position_at_edge(self, d, ratio, peer_id):
        l = self.find_link_to(peer_id)
        if l:
            s, e = l.span()
            ratio = s + ratio * (e - s)
        if d == "right":
            self.vx, self.vy = self.W - 1, ratio * self.H
        elif d == "left":
            self.vx, self.vy = 0, ratio * self.H
        elif d == "down":
            self.vy, self.vx = self.H - 1, ratio * self.W
        else:
            self.vy, self.vx = 0, ratio * self.W
        self.warp()

    def clear_push(self):
        for k in self.acc:
            self.acc[k] = 0.0

    def cross(self, d, ratio):
        l = self.find_link(d, ratio)
        if l is None:
            return False
        s, e = l.span()
        seg = min(1.0, max(0.0, (ratio - s) / (e - s))) if e > s else 0.5
        nxt = l.id
        # 先へ渡すとき、相手が動いていなければ渡さない(起点へ返すときは、そのまま通す)
        if nxt != self.came_from and time.time() - self.peer_seen.get(nxt, 0) > 15:
            return False
        seg_text = repr(float(seg))
        if nxt == self.came_from:
            self.send_fast("leave %s %s" % (nxt, seg_text))
            self.release_held("カーソルを返した")
            self.holding = False
            self.came_from = None
            log("カーソル共有: 手元に返しました")
        else:
            self.send_fast("enter %s %s %s" % (nxt, seg_text, d))
            self.release_held("カーソルを先へ渡した")
            self.forward_to = nxt
            self.holding = False
            log("カーソル共有: %s へ渡しました" % self.peer_name(nxt))
        self.update_glow()
        return True

    def send_at_self(self):
        self.cursor_at = self.id
        for pid in list(self.peers):
            if pid != self.id:
                self.send_fast("at %s %s" % (pid, self.id))

    # ---- 押されたままの入力の掃除 ----
    def release_held(self, reason):
        keys, buttons = list(self.held_keys), list(self.held_buttons)
        mods = list(self.held_mods)
        self.held_keys.clear()
        self.held_buttons.clear()
        self.held_mods.clear()
        if not keys and not buttons and not mods:
            return
        for k in keys:
            self.out.key(k, False)
        for k in ALL_MOD_KEYS:
            self.out.key(k, False)
        for b in buttons:
            self.out.button(b, False)
        log("押されたままの入力を離しました(%s): キー%d 修飾%d ボタン%d" % (reason, len(keys), len(mods), len(buttons)))

    def check_held_timeout(self):
        with self.lock:
            if not (self.held_keys or self.held_mods):
                return
            if not self.holding:
                self.release_held("セッション外")
            elif time.time() - self.last_remote > HELD_TIMEOUT_SEC:
                self.release_held("起点から %d 秒以上入力が無い" % int(HELD_TIMEOUT_SEC))

    def track_held(self, kind, code, flags):
        """起点の最新の修飾状態にもう無い修飾キーは離す (「離す」の合図が落ちても直る)"""
        stale = [c for c in self.held_mods
                 if (MOD_BIT.get(c, 0) & flags) == 0 and not (kind == "fl" and c == code)]
        for c in stale:
            k = self.keymap.get(c)
            if k:
                self.out.key(k, False)
            self.held_mods.discard(c)
        if stale:
            log("押されたままの修飾キーを離しました(起点の修飾状態と食い違い)")
        if kind == "fl":
            bit = MOD_BIT.get(code, 0)
            if bit:
                if flags & bit:
                    self.held_mods.add(code)
                else:
                    self.held_mods.discard(code)

    # ---- 届いた操作の再現 ----
    def apply_cursor(self, kind, args):
        self.last_remote = time.time()
        W, H = self.W, self.H
        if kind == "mv":
            if len(args) < 2:
                return
            self.vx += float(args[0])
            self.vy += float(args[1])
            ry, rx = self.vy / H, self.vx / W
            if self.push_px <= 0:
                if self.vx >= W and self.cross("right", ry): return
                if self.vx < 0 and self.cross("left", ry): return
                if self.vy >= H and self.cross("down", rx): return
                if self.vy < 0 and self.cross("up", rx): return
            else:
                p = self.push_px
                if self.vx >= W:
                    self.acc["right"] += self.vx - (W - 1); self.vx = W - 1
                    if self.acc["right"] >= p:
                        self.clear_push()
                        if self.cross("right", ry): return
                else:
                    self.acc["right"] = 0
                if self.vx < 0:
                    self.acc["left"] += -self.vx; self.vx = 0
                    if self.acc["left"] >= p:
                        self.clear_push()
                        if self.cross("left", ry): return
                else:
                    self.acc["left"] = 0
                if self.vy >= H:
                    self.acc["down"] += self.vy - (H - 1); self.vy = H - 1
                    if self.acc["down"] >= p:
                        self.clear_push()
                        if self.cross("down", rx): return
                else:
                    self.acc["down"] = 0
                if self.vy < 0:
                    self.acc["up"] += -self.vy; self.vy = 0
                    if self.acc["up"] >= p:
                        self.clear_push()
                        if self.cross("up", rx): return
                else:
                    self.acc["up"] = 0
            self.vx = min(max(self.vx, 0), W - 1)
            self.vy = min(max(self.vy, 0), H - 1)
            self.warp()
            self.update_glow()
        elif kind in ("dn", "up"):
            if not args:
                return
            b = int(args[0])
            down = kind == "dn"
            self.out.button(b, down)
            if down:
                self.held_buttons.add(b)
            else:
                self.held_buttons.discard(b)
        elif kind == "sc":
            if not args:
                return
            self.out.wheel(float(args[0]))
        elif kind in ("kd", "ku"):
            if len(args) < 2:
                return
            code, flags = int(args[0]), int(args[1])
            self.track_held(kind, code, flags)
            k = self.keymap.get(code)
            if k:
                self.out.key(k, kind == "kd")
                if kind == "kd":
                    self.held_keys.add(k)
                else:
                    self.held_keys.discard(k)
        elif kind == "fl":
            if len(args) < 2:
                return
            code, flags = int(args[0]), int(args[1])
            bit = MOD_BIT.get(code, 0)
            self.track_held("fl", code, flags)
            k = self.keymap.get(code)
            if bit and k:
                self.out.key(k, (flags & bit) != 0)

    # ---- 受信 ----
    def receive_cursor(self, kind, rest, sender):
        if kind == "restart":
            log("リモート再起動の合図は未対応です (無視)")
            return
        if not rest or rest[0] != self.id:
            return
        args = rest[1:]

        if kind == "assign":
            self.handle_assign(args); return
        if kind == "at":
            if args: self.cursor_at = args[0]
            return
        if kind == "identify":
            self.show_identify()
            return
        if kind == "threq":
            self.send_thumb(sender)
            return
        if kind in ("swopen", "swdone", "srch", "sqry", "skey", "sdone", "thimg"):
            return  # 未対応の連動機能
        if kind == "fl" and not self.holding and self.forward_to is None and len(args) >= 2:
            # 連動中でなくても、修飾キーの「離す」だけは必ず通す
            try:
                code, flags = int(args[0]), int(args[1])
            except ValueError:
                return
            bit = MOD_BIT.get(code, 0)
            k = self.keymap.get(code)
            if bit and (flags & bit) == 0 and k:
                self.out.key(k, False)
            return
        if kind == "enter":
            if self.holding or self.forward_to is not None or not args:
                return
            try:
                ratio = float(args[0])
            except ValueError:
                ratio = 0.5
            if self.solo:
                self.send_fast("leave %s %s" % (sender, args[0]))
                log("単独モード: %s からのカーソルを返送しました" % self.peer_name(sender))
                return
            self.holding = True
            self.came_from = sender
            d = None
            if len(args) > 1:
                od = opposite(args[1])
                if od:
                    self.learn_neighbor(od, sender)
                    d = od
            if d is None:
                d = self.dir_of(sender)
            if d:
                self.position_at_edge(d, ratio, sender)
            log("カーソル共有: %s から受け取りました" % self.peer_name(sender))
            self.send_at_self()
            self.update_glow()
        elif kind == "leave":
            if self.forward_to == sender and args:
                try:
                    ratio = float(args[0])
                except ValueError:
                    ratio = 0.5
                self.forward_to = None
                self.holding = True
                d = self.dir_of(sender)
                if d:
                    self.position_at_edge(d, ratio, sender)
                log("カーソル共有: 戻ってきました")
                self.send_at_self()
                self.update_glow()
        else:
            if self.holding:
                self.apply_cursor(kind, args)
            elif self.forward_to is not None:
                self.send_fast("%s %s %s" % (kind, self.forward_to, " ".join(args)))

    def handle_packet(self, data, addr):
        try:
            s = data.decode("utf-8")
        except UnicodeDecodeError:
            return
        if not s.startswith(MAGIC):
            return
        s = self.open_packet(s)
        if s is None:
            if time.time() - self.last_reject > 10:
                self.last_reject = time.time()
                log("署名の無い/合わない合図を捨てました (%s)" % addr[0])
            return
        parts = s[len(MAGIC):].split(" ")
        if len(parts) < 3:
            return
        sender = parts[0]
        if sender == self.id:
            return
        kind = parts[2]
        rest = parts[3:]
        with self.lock:
            self.peer_ips[sender] = addr[0]
            self.peer_seen[sender] = time.time()
            if kind == "hello":
                name = " ".join(rest)
                if rest and re.fullmatch(r"\d+x\d+", rest[-1]):
                    name = " ".join(rest[:-1])
                if sender not in self.peers:
                    log("相方を発見: %s (ID: %s)" % (name, sender))
                self.peers[sender] = name or "Mac"
                return
            if kind == "reset":
                was = self.holding or self.forward_to is not None
                self.release_held("リセット")
                self.holding = False
                self.came_from = None
                self.forward_to = None
                if was:
                    self.vx, self.vy = self.W / 2, self.H / 2
                    self.warp()
                log("カーソル共有: リセットされました")
                self.update_glow()
                return
            if kind in ("back", "forward", "parent", "open"):
                return  # スワイプの合図は未対応
            # 出来事系は同じ連番で3回届くので、重複を捨てる
            try:
                seq = int(parts[1])
            except ValueError:
                seq = None
            if seq is not None:
                key = sender + "|" + str(seq)
                now = time.time()
                if key in self.seen and now - self.seen[key] < 2:
                    return
                self.seen[key] = now
                if len(self.seen) > 512:
                    self.seen = {k: v for k, v in self.seen.items() if now - v < 10}
            try:
                self.receive_cursor(kind, rest, sender)
            except (ValueError, IndexError) as e:
                log("合図を読めませんでした (%s): %s" % (kind, e))

    # ---- 実行 ----
    def run(self):
        log("ワンマンカーソル Linux 版 (%s)" % BUILD_TAG)
        log("  名前: %s / ID: %s / 画面: %dx%d" % (self.name, self.id, self.W, self.H))
        for l in self.links:
            log("  隣 (%s): %s" % (l.dir, l.spec))
        log("  UDP %d で合図を待っています (終了は Ctrl+C)" % PORT)
        log("  ※ レイアウトは Mac 側の「レイアウトを編集」で自動設定されます")

        def hello_loop():
            while True:
                self.send_hello()
                time.sleep(5)

        def watch_loop():
            while True:
                time.sleep(0.5)
                self.check_held_timeout()
                self.push_status()

        threading.Thread(target=hello_loop, daemon=True).start()
        threading.Thread(target=watch_loop, daemon=True).start()
        try:
            while True:
                data, addr = self.sock.recvfrom(65535)
                self.handle_packet(data, addr)
        except KeyboardInterrupt:
            log("終了します")
        finally:
            with self.lock:
                self.release_held("終了")
            self.out.close()


def main():
    ap = argparse.ArgumentParser(description="ワンマンカーソル Linux 版")
    ap.add_argument("--dry-run", action="store_true", help="何も動かさず、やることを表示するだけ (試験用)")
    ap.add_argument("--solo", action="store_true", help="単独モード (届いたカーソルを受け取らず送り返す)")
    ap.add_argument("--name", help="Mac の画面に出る名前")
    ap.add_argument("--screen", help="画面の大きさ 例: 1920x1080")
    ap.add_argument("--cmd", choices=["ctrl", "super"], help="Mac の⌘キーの割り当て (既定: ctrl)")
    ap.add_argument("--config", help="設定ファイルの場所")
    ap.add_argument("--code", help="通信の署名に使うコード (Mac の「ペアリングコードを表示」の10文字)。設定に保存。off で署名をやめる")
    args = ap.parse_args()

    cfg = args.config or os.path.join(os.path.expanduser("~"), ".config", "OneManCursor", "OneManCursor.ini")

    size = None
    spec = args.screen
    if not spec and os.path.exists(cfg):
        m = re.search(r"^screen=(\d+x\d+)\s*$", open(cfg, encoding="utf-8").read(), re.M)
        spec = m.group(1) if m else None
    if spec and re.fullmatch(r"\d+x\d+", spec):
        size = tuple(int(x) for x in spec.split("x"))
    if size is None:
        size = detect_screen()
    if size is None:
        size = (1920, 1080)
        log("画面の大きさが分からないため 1920x1080 にしました。違うときは --screen 幅x高さ で指定してください")

    if args.dry_run:
        out = DryOutput(*size)
    else:
        try:
            out = UInputOutput(*size)
        except OSError as e:
            log("/dev/uinput を開けませんでした: %s" % e)
            log("README-Linux.txt の「最初の準備」を行ってください")
            sys.exit(1)

    app = App(out, size[0], size[1], cfg, args)
    if args.code:
        if args.code.lower() == "off":
            app.kv["secure"] = ""
            app.code = None
        else:
            code = normalize_code(args.code)
            if not code:
                log("コードは10文字です (例: ABCDE-FGHJK)")
                sys.exit(1)
            app.kv["code"], app.kv["secure"], app.code = code, "1", code
        app.save_config()
    log("通信の署名: " + ("オン" if app.code else "オフ"))
    app.run()


if __name__ == "__main__":
    main()
