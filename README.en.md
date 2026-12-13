# OneManCursor (ワンマンカーソル)

[日本語](README.md) | English

A Mac menu bar app that lets **your Mac's keyboard and mouse drive Windows and Linux machines too**. The Mac is the driver; Windows and Linux are the ones being driven. It combines three tools into one.

- **Finder swipes**: When Finder is frontmost, navigate with trackpad swipes — back / forward / up to the parent folder / open.
- **Cursor sharing**: Push the cursor past a screen edge and control passes to the neighboring machine. Works between Macs, and with Windows (the companion app in `windows/`) and Linux (`linux/`, a prototype for Omarchy / Hyprland). Machines learn their neighbors automatically, so the only setup is the layout on the Mac side.
- **Always-visible cursor**: Draws a large cursor over the real one (handy when the real cursor disappears during remote control, such as in text fields). It hides itself automatically while the cursor is shared, so you never see two cursors.

It also syncs work across machines: Mission Control / Task View sync opens the window overview on every machine at once, and Search sync (beta) opens ⌘+Space search on all machines at the same time. See the [manual](en/Manual.md) for details.

## Layout editor

![Layout editor with four machines: Mac mini, Windows, MacBook Air and Linux](docs/layout-editor-4machines.png)

![Layout editor](docs/layout-editor.png)

![Layout editor with screen thumbnails](docs/layout-thumbnails.png)

While the editor is open, each tile shows a thumbnail of that machine's screen, a few seconds behind. In the image above you can even see Mission Control open on the MacBook Air at the bottom right — all machines opened it together via the sync feature. Screen contents are blurred in these screenshots for posting.

Arrange machines on a canvas like the Displays settings pane. Just drag the tiles into place and the neighbor relationships are distributed to every machine automatically. Offset layouts (edges that only partly overlap), triangles and rings are all supported. Each machine gets its own color (the circle at the top right of a tile), and when the cursor approaches a screen edge, the frame glows in the color of the machine on that side.

*Note: merely opening the editor does not distribute anything. Move a tile (or change a color) and the current arrangement is sent to all machines. If you reinstall the app on one machine, nudge a tile once to redistribute.*

For a quick start, see [en/HowToUse.md](en/HowToUse.md), and for the full manual, [en/Manual.md](en/Manual.md).

## Highlights (v1.1.11)

- **Signed signals (optional)**: Every signal can carry an HMAC-SHA256 signature. Unsigned signals, signals with a different code, and signals with a skewed timestamp are dropped, which keeps other devices on your LAN from injecting fake keystrokes or cursor moves. It is authentication, not encryption. Enter the same pairing code on every machine and turn it on everywhere (off by default).
- **In-app updates**: Notifies you of a new release, then downloads it (verifying SHA-256) and restarts the app from the menu.
- **Remote restart**: A parent Mac can restart the app on paired Macs and Windows machines.
- **Automatic cleanup of stuck input**: Prevents keys and modifier keys from staying pressed on the receiving side.
- **Automatic return when the target stops responding** (after 15 seconds).
- **Less stutter from Wi-Fi power saving on laptop Macs.**
- **Windows**: a fake cursor for PCs without a mouse (drawn above the taskbar and context menus), start with Windows, and a UIAccess build that can show above the Start menu.
- **Linux**: glowing screen edges and a status indicator in the bar (Omarchy).

## Download

Get the finished builds from [Releases](https://github.com/riryo3/OneManCursor/releases).

- **Mac**: Unzip `OneManCursor.zip` and put `OneManCursor.app` in your Applications folder. On first launch, right-click → Open, then grant the Accessibility and Input Monitoring permissions.
- **Windows** (as a cursor-sharing partner): Run `OneManCursor.exe` from `OneManCursor-Windows.zip`; it lives in the task tray.
- **Linux** (as a cursor-sharing partner, prototype): Use [`linux/`](linux/) from the repository (needs Python 3 and permission for `/dev/uinput`). See [linux/README-Linux.txt](linux/README-Linux.txt) (Japanese).

## Building it yourself

On a Mac with Xcode:

```
sh build.sh
```

This produces `OneManCursor.app`.

For Windows, run `build.bat` in the `windows/` folder to build `OneManCursor.exe` (a task tray app). The Linux version needs no build (`python3 linux/onemancursor_linux.py`).

## Notes

- **Only a Mac can be the origin (the driver).** The Windows and Linux versions are participants that receive and hand back control, so you can't start a session from them or connect only Windows/Linux machines. With at least one Mac, the rest can be Windows or Linux.
- This is a personal prototype. Traffic is not encrypted, and unless you turn on the optional signing, signals are not authenticated; it is designed for use on a home LAN.
- The Linux version is a prototype verified on Omarchy / Hyprland (it is built to work on Wayland and X11, but other setups are untested).
- Trackpad finger data uses a private macOS framework (MultitouchSupport).
- Text being composed with an IME does not transfer to other machines.

## License

MIT
