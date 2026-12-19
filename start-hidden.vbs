' Starts pc-presence without a window; it writes pc-presence.log next to this file.
' On the first start it also adds itself to the Windows autostart (remove with autostart.ps1 -Remove).
Set fso = CreateObject("Scripting.FileSystemObject")
Set shell = CreateObject("WScript.Shell")
dir = fso.GetParentFolderName(WScript.ScriptFullName)

link = shell.SpecialFolders("Startup") & "\pc-presence.lnk"
If Not fso.FileExists(link) Then
  Set shortcut = shell.CreateShortcut(link)
  shortcut.TargetPath = "wscript.exe"
  shortcut.Arguments = """" & WScript.ScriptFullName & """"
  shortcut.WorkingDirectory = dir
  shortcut.Save
End If

' Windows PowerShell 5.1 (not PowerShell 7): only it can read Windows' media controls.
shell.Run "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File """ & dir & "\pc-presence.ps1""", 0, False
