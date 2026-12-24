@echo off
rem The risk desk's double-click: unless this folder's Remote Mirror already runs (a Mirror run from elsewhere does not count), first
rem takes the build the box runs when this desk's is older (Mirror.exe --update, see Spec.md "Self-update"), then starts the Mirror;
rem then the Workspace, which waits for the Mirror's copy of the server and opens the windows WorkspaceConfig.json lists (see Spec.md
rem "Risk desk package"). The Mirror reads MirrorConfig.json from this folder, its working directory.
cd /d "%~dp0"
powershell -NoProfile -Command "if (-not (Get-Process Mirror -ErrorAction SilentlyContinue | Where-Object Path -eq '%~dp0Mirror.exe')) { & '%~dp0Mirror.exe' --update; Start-Process '%~dp0Mirror.exe' -WorkingDirectory '%~dp0' }"
start "Workspace" "%~dp0Workspace.exe"
