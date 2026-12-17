# Serves .\repo so Jellyfin can install the plugin from http://<this-pc>:8765/manifest.json
param([int]$Port = 8765)
python -m http.server $Port --bind 0.0.0.0 --directory (Join-Path $PSScriptRoot "repo")
