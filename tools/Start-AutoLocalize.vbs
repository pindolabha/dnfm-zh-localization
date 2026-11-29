Option Explicit

' Windowless launcher for the session watcher.
' Double-click this instead of the .cmd if you do not want a console window.
Dim fso, shell, baseFolder, scriptPath, pwshPath
Set fso = CreateObject("Scripting.FileSystemObject")
Set shell = CreateObject("WScript.Shell")

baseFolder = fso.GetParentFolderName(WScript.ScriptFullName)
scriptPath = fso.BuildPath(baseFolder, "Start-AutoLocalize.ps1")

pwshPath = shell.ExpandEnvironmentStrings("%ProgramFiles%\PowerShell\7\pwsh.exe")
If Not fso.FileExists(pwshPath) Then pwshPath = "pwsh.exe"

shell.Run """" & pwshPath & """ -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File """ & scriptPath & """", 0, False
