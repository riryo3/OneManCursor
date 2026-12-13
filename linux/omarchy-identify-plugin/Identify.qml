import QtQuick
import Quickshell
import Quickshell.Io
import Quickshell.Wayland
import qs.Commons
import qs.Ui

// Called by onemancursor_linux.py:
//   omarchy-shell onemancursor identify "<name>" "<#rrggbb>"
//   omarchy-shell onemancursor glow "<dir,start,end,#rrggbb;...>"   ("none" で消す)
//   omarchy-shell onemancursor status "<none|ok|here|away>,<台数>,<署名 0/1>"
Item {
  id: root

  property bool shown: false
  property string label: ""
  property color tint: "#0078D7"

  // 端の光る区間: {dir, s, e, c}。s/e は辺の中の割合 (0..1)
  property var segs: []

  // 状態表示: none=相手が見つからない / ok=つながっている / here=ここで操作中 / away=他へ渡している
  property string stState: ""
  property int stPeers: 0
  property bool stSigned: false
  // 状態はバー(トレイ)のウィジェットが読む。ファイル経由なので、Identify.qml と BarWidget.qml は別々に読み込まれても動く
  Process { id: writer }
  function publish(spec) {
    writer.command = ["sh", "-c", "printf '%s' \"$1\" > \"${XDG_RUNTIME_DIR:-/tmp}/onemancursor.status.tmp\" && mv -f \"${XDG_RUNTIME_DIR:-/tmp}/onemancursor.status.tmp\" \"${XDG_RUNTIME_DIR:-/tmp}/onemancursor.status\"", "sh", spec]
    writer.running = true
  }
  Timer { id: staleTimer; interval: 60000; onTriggered: { root.stState = ""; root.publish("") } }  // アプリが止まったら消す

  Timer { id: hideTimer; interval: 1600; onTriggered: root.shown = false }

  ShellIpc {
    target: "onemancursor"
    function identify(name: string, color: string): string {
      root.label = name
      root.tint = color
      root.shown = true
      hideTimer.restart()
      return "ok"
    }
    function status(spec: string): string {
      var p = spec.split(",")
      if (p.length !== 3) return "bad"
      root.stState = p[0]
      root.stPeers = parseInt(p[1])
      root.stSigned = p[2] === "1"
      root.publish(spec)
      staleTimer.restart()
      return "ok"
    }
    function glow(spec: string): string {
      var out = []
      if (spec !== "none") {
        spec.split(";").forEach(function (t) {
          var p = t.split(",")
          if (p.length === 4) out.push({ dir: p[0], s: parseFloat(p[1]), e: parseFloat(p[2]), c: p[3] })
        })
      }
      root.segs = out
      return "ok"
    }
  }

  // 移動できる端を、行き先のマシンの色で光らせる (Mac / Windows 版と同じ見た目)
  PanelWindow {
    visible: root.segs.length > 0
    WlrLayershell.namespace: "onemancursor-glow"
    WlrLayershell.layer: WlrLayer.Overlay
    WlrLayershell.keyboardFocus: WlrKeyboardFocus.None
    exclusionMode: ExclusionMode.Ignore
    anchors { left: true; right: true; top: true; bottom: true }
    color: "transparent"
    mask: Region {}

    Item {
      id: area
      anchors.fill: parent
      Repeater {
        model: root.segs
        delegate: Rectangle {
          required property var modelData
          readonly property bool horiz: modelData.dir === "up" || modelData.dir === "down"
          readonly property real full: horiz ? area.width : area.height
          // 区間の両端に余白を空け、隣同士の色が混ざらないようにする
          readonly property real rawLen: (modelData.e - modelData.s) * full
          readonly property real trim: rawLen > 24 ? 10 : 0
          readonly property real start: modelData.s * full + trim
          readonly property real len: Math.max(2, rawLen - 2 * trim)
          x: horiz ? start : (modelData.dir === "left" ? 0 : area.width - 7)
          y: horiz ? (modelData.dir === "up" ? 0 : area.height - 7) : start
          width: horiz ? len : 7
          height: horiz ? 7 : len
          color: modelData.c
          opacity: 0.95
        }
      }
    }
  }

  PanelWindow {
    visible: root.shown
    WlrLayershell.namespace: "onemancursor-identify"
    WlrLayershell.layer: WlrLayer.Overlay
    WlrLayershell.keyboardFocus: WlrKeyboardFocus.None
    exclusionMode: ExclusionMode.Ignore
    anchors { left: true; right: true; top: true; bottom: true }
    color: "transparent"
    // Visual only: never block touches or clicks.
    mask: Region {}

    Rectangle {
      anchors.fill: parent
      color: root.tint
      opacity: 0.35
    }
    Text {
      anchors.centerIn: parent
      width: parent.width * 0.9
      textFormat: Text.PlainText
      text: root.label
      color: "white"
      font.family: Style.font.family
      font.pixelSize: Style.space(72)
      font.bold: true
      horizontalAlignment: Text.AlignHCenter
      wrapMode: Text.WordWrap
    }
  }
}
