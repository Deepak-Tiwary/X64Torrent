# Run on Windows 11 x64 with the .NET 8 SDK (x64) installed
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\publish
Write-Host "Done: .\publish\X64Torrent.exe"
