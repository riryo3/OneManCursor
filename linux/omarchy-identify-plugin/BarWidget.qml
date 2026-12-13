import QtQuick
import QtQuick.Shapes
import Quickshell
import Quickshell.Io
import qs.Ui
import qs.Commons

// バー(トレイ)に出すワンマンカーソルの状態表示。状態は Identify.qml が書くファイルを読む。
//   none=相手なし / ok=つながっている / here=ここで操作中 / away=他へ渡している
BarWidget {
  id: root
  moduleName: "onemancursor.identify"

  property string st: ""
  property int peers: 0
  property bool signed: false

  visible: st !== ""
  implicitWidth: button.implicitWidth
  implicitHeight: button.implicitHeight

  function parse(t) {
    var p = String(t).trim().split(",")
    if (p.length !== 3) { st = ""; return }
    st = p[0]
    peers = parseInt(p[1])
    signed = p[2] === "1"
  }

  FileView {
    id: file
    path: (Quickshell.env("XDG_RUNTIME_DIR") || "/tmp") + "/onemancursor.status"
    watchChanges: true
    onFileChanged: reload()
    onLoaded: root.parse(file.text())
    onLoadFailed: root.parse("")
  }

  BarIconButton {
    id: button
    anchors.fill: parent
    bar: root.bar
    // 丸ゴシックの「ワ」。フォントに頼らず、丸い線の端で描く (どの環境でも同じ形になる)
    iconComponent: Component {
      Item {
        Shape {
          id: shape
          readonly property real u: Math.min(parent.width, parent.height)
          anchors.centerIn: parent
          width: u; height: u
          preferredRendererType: Shape.CurveRenderer
          ShapePath {
            strokeColor: root.st === "here" || root.st === "away" ? "#3b82f6" : button.foreground
            strokeWidth: shape.u * 0.14
            fillColor: "transparent"
            capStyle: ShapePath.RoundCap
            joinStyle: ShapePath.RoundJoin
            startX: shape.u * 0.20; startY: shape.u * 0.46
            PathLine { x: shape.u * 0.20; y: shape.u * 0.16 }
            PathLine { x: shape.u * 0.80; y: shape.u * 0.16 }
            PathQuad { x: shape.u * 0.34; y: shape.u * 0.88; controlX: shape.u * 0.78; controlY: shape.u * 0.58 }
          }
        }
      }
    }
    // 操作中や渡している間は強調、相手がいないときは薄く
    active: root.st === "here" || root.st === "away"
    useActiveColor: false   // 強調は青 (バーの緊急色=赤は使わない)
    opacity: root.st === "none" ? 0.4 : 1
    tooltipText: "ワンマンカーソル " + (root.st === "here" ? "操作中"
        : root.st === "away" ? "渡し中"
        : root.st === "ok" ? root.peers + "台" : "相手なし")
        + (root.signed ? " 署名" : "")
  }
}
