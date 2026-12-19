# X64Torrent
Native x64 BitTorrent client (WPF + MonoTorrent, .NET 8).

Build: install the .NET 8 SDK (x64) from https://dotnet.microsoft.com/download, then run `./build.ps1`.
Output: publish\X64Torrent.exe (self-contained, no runtime needed).
Features: .torrent files, magnet links, drag & drop, DHT, PEX, UPnP/NAT-PMP port forwarding,
fast resume, session restore, per-torrent start/pause/remove.
Allow it through Windows Firewall on first run for best peer connectivity.

## New in this version
ETA column, speed limits (⚡), remembered download folder, per-torrent save path, duplicate detection,
right-click menu, Delete key to remove, double-click to open folder, clean shutdown (saves fast-resume).

## Getting the .exe without installing anything
Push this folder to a GitHub repo -> Actions tab -> "Build X64Torrent (win-x64)" -> download the
`X64Torrent-win-x64` artifact (contains X64Torrent.exe). Or run `./build.ps1` on your machine.
