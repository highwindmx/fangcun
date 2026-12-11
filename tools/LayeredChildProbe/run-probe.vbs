' 无命令行窗口启动原型：避免 cmd 窗口（顶层）盖住桌面子窗（最底层）导致看不到玻璃。
' 双击本文件 → 主屏中央出现圆角半透明玻璃，默认停留 30 秒，按 Esc 可提前退出。
' 用 dotnet 宿主启动 dll（实测 exe 直启建窗失败，dotnet dll 稳定成功）。
' 也可命令行指定秒数：cscript run-probe.vbs 5
Option Explicit
Dim fso, ws, dir, dll, secs
secs = "30"
If WScript.Arguments.Count > 0 Then secs = WScript.Arguments(0)
Set fso = CreateObject("Scripting.FileSystemObject")
Set ws = CreateObject("WScript.Shell")
dir = fso.GetParentFolderName(WScript.ScriptFullName) & "\bin\Release\net10.0-windows"
dll = """" & dir & "\LayeredChildProbe.dll"""
ws.CurrentDirectory = dir
ws.Run "dotnet " & dll & " " & secs, 0, True   ' 0=隐藏控制台, True=等待结束
