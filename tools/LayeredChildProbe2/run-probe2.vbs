' 第二代原型启动器：无命令行窗口，避免 cmd 盖住桌面子窗。
' 双击 → 主屏中央出现离屏 WPF 渲染的围栏（可拖动/缩放/点条目/右键），20 秒后自动退出，Esc 提前退出。
' 用 dotnet 宿主启动 dll（第一代实测 exe 直启建窗失败）。
Option Explicit
Dim fso, ws, dir, dll, secs, extra
secs = "20"
extra = ""
If WScript.Arguments.Count > 0 Then secs = WScript.Arguments(0)
If WScript.Arguments.Count > 1 Then extra = " " & WScript.Arguments(1)
Set fso = CreateObject("Scripting.FileSystemObject")
Set ws = CreateObject("WScript.Shell")
dir = fso.GetParentFolderName(WScript.ScriptFullName) & "\bin\Release\net10.0-windows"
dll = """" & dir & "\LayeredChildProbe2.dll"""
ws.CurrentDirectory = dir
ws.Run "dotnet " & dll & " " & secs & extra, 0, True
