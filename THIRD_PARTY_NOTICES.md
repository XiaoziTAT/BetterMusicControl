# Third-party notices

The native QQ Music / KuGou adapters contain patterns and format details
adapted from the following MIT-licensed open-source projects. The original
projects are not affiliated with BetterMusicControl.

## TaskbarLyrics

- Project: <https://github.com/ANYNC/TaskbarLyrics>
- Copyright (c) 2026 anync
- Used for: QQ Music `QQMusic.dll` instruction-pattern discovery and id-global
  validation; KuGou x64 `kugou.dll` singleton/vtable layout discovery; the
  paged XXTEA format of QQ Music's `qmlist64.db`; the paged AES format of
  KuGou's `KGMusicV3.db` / `playlistV3.db`; and the KuGou kugou.ini playback
  order hint.

## Kugou-Music-TimeLine

- Project: <https://github.com/Baka-Sky/Kugou-Music-TimeLine>
- Copyright (c) 2026 Baka-Sky
- Used for: the one-shot KuGou `kgplayer` seek call (`method + 0x50`, with the
  audio-engine object reached from `kugou.dll + 0x2457BF0`) and the verified
  20.1.71.28046 / 20.1.75.28047 build data behind it.

## KuGou Native MCP

- Project: <https://github.com/yuan-yannick/kugou-native-mcp>
- Copyright (c) 2026 yuan-yannick
- Used as a reference for controlling KuGou's native playback-mode popup with
  window messages (Home / Down / Return) instead of foreground keyboard input.

## References

- AF Media Bar <https://github.com/af-desktop/AF-Media-Bar> (KuGou layout
  research and build-profile methodology).
- QQMusic-mcp <https://github.com/Yotohime777/QQMusic-mcp> (reference for the
  exact `/playbysongid` parameter grammar; only the independently implemented
  command dispatch helper in the QQ adapter uses this knowledge).

## MIT License

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
